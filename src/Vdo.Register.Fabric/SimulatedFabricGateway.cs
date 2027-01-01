// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Formats.Asn1;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using Hyperledger.Fabric.Protos;
using Vdo.Core;
using Vdo.Register.Abstractions;

namespace Vdo.Register.Fabric;

/// <summary>Deterministic in-process simulator, not a Fabric peer and not evidence of live-network behaviour.</summary>
public sealed class SimulatedFabricGateway : IFabricGateway
{
    private readonly FabricLedgerSimulator _ledger;
    private readonly SimulatedFabricIdentity _identity;

    public SimulatedFabricGateway(FabricLedgerSimulator ledger, SimulatedFabricIdentity identity)
    {
        _ledger = ledger;
        _identity = identity;
    }

    public string ChannelId => _ledger.Options.ChannelId;

    public Func<CancellationToken, Task>? BeforeCommit { get; set; }

    public Task<FabricEvaluation> EvaluateAsync(FabricEvaluationRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        byte[] result = _ledger.Evaluate(_identity.MspId, request);
        return Task.FromResult(new FabricEvaluation(result, [_identity.MspId]));
    }

    public async Task<FabricSubmission> SubmitAsync(FabricSubmissionRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        PreparedSimulation prepared = _ledger.Prepare(_identity.MspId, request);
        if (prepared.OriginalTransactionId is not null)
        {
            return _ledger.RequireSubmission(prepared.OriginalTransactionId);
        }
        if (BeforeCommit is not null)
        {
            await BeforeCommit(cancellationToken).ConfigureAwait(false);
        }
        return _ledger.Commit(prepared);
    }

    public Task<FabricBlock?> GetBlockAsync(ulong blockNumber, CancellationToken cancellationToken = default) =>
        Task.FromResult(_ledger.GetBlock(blockNumber));

    public Task<FabricTransaction?> GetTransactionAsync(string transactionId, CancellationToken cancellationToken = default) =>
        Task.FromResult(_ledger.GetTransaction(transactionId));
}

public sealed class FabricLedgerSimulator
{
    private readonly object _gate = new();
    private readonly ISignatureVerifier _signatures;
    private readonly Dictionary<string, SimulatedFabricIdentity> _identities;
    private Dictionary<Guid, SimObject> _objects = [];
    private Dictionary<string, SimIdempotency> _idempotency = new(StringComparer.Ordinal);
    private List<SimReplay> _replay = [];
    private List<SimBlock> _blocks = [];
    private Dictionary<string, FabricTransaction> _transactions = new(StringComparer.Ordinal);

    public FabricLedgerSimulator(
        FabricRegisterOptions options,
        IReadOnlyList<SimulatedFabricIdentity> identities,
        ISignatureVerifier signatures)
    {
        Options = options;
        _identities = identities.ToDictionary(item => item.MspId, StringComparer.Ordinal);
        _signatures = signatures;
    }

    public FabricRegisterOptions Options { get; }
    public IReadOnlyList<SimulatedFabricBlock> Blocks
    {
        get
        {
            lock (_gate)
            {
                return _blocks.Select(block => new SimulatedFabricBlock(
                    block.TransactionId, block.Number, block.Hash, block.ValidationCode, block.RawBlock, block.Committers)).ToArray();
            }
        }
    }

    internal byte[] Evaluate(string mspId, FabricEvaluationRequest request)
    {
        lock (_gate)
        {
            RequirePolicy(mspId);
            switch (request.TransactionName)
            {
                case "GetObject":
                {
                    Guid id = Guid.ParseExact(request.Arguments[0], "D");
                    SimObject stored = RequireObject(id);
                    return Json(new Dictionary<string, object?>
                    {
                        ["object"] = Element(VdoJson.SerializeObject(stored.Object)),
                        ["object_hash"] = stored.ObjectHash,
                    });
                }
                case "GetHead":
                {
                    SimObject stored = RequireObject(Guid.ParseExact(request.Arguments[0], "D"));
                    return Json(new Dictionary<string, object?>
                    {
                        ["sequence"] = stored.Head.Sequence,
                        ["event_hash"] = stored.Head.EventHash,
                        ["state"] = stored.Head.State,
                        ["owner"] = JsonSerializer.SerializeToElement(new Dictionary<string, string>
                        {
                            ["key_id"] = stored.Head.Owner.KeyId,
                            ["suite"] = stored.Head.Owner.Suite,
                            ["public_key"] = stored.Head.Owner.PublicKey,
                        }),
                    });
                }
                case "GetHistory":
                {
                    Guid id = Guid.ParseExact(request.Arguments[0], "D");
                    long after = long.Parse(request.Arguments[1], CultureInfo.InvariantCulture);
                    int limit = int.Parse(request.Arguments[2], CultureInfo.InvariantCulture);
                    SimObject stored = RequireObject(id);
                    SimEvent[] events = stored.Events.Where(item => item.Event.Sequence > after).Take(limit).ToArray();
                    long? next = events.Length > 0 && after + events.Length < stored.Head.Sequence ? events[^1].Event.Sequence : null;
                    return Json(new Dictionary<string, object?>
                    {
                        ["events"] = events.Select(item => Element(VdoJson.SerializeEvent(item.Event))).ToArray(),
                        ["next_after_sequence"] = next,
                    });
                }
                case "GetIdempotentResult":
                {
                    string key = request.Arguments[0];
                    string requestHash = request.Arguments[1];
                    if (!_idempotency.TryGetValue(key, out SimIdempotency? repeated))
                    {
                        throw new FabricGatewayException(RegisterErrorCodes.NotFound);
                    }
                    if (repeated.RequestHash != requestHash)
                    {
                        throw new FabricGatewayException(RegisterErrorCodes.IdempotencyConflict);
                    }
                    return Json(CommitMap(repeated.ObjectId, repeated.EventHash, repeated.Sequence, repeated.TransactionId));
                }
                case "GetTransaction":
                {
                    Guid id = Guid.ParseExact(request.Arguments[0], "D");
                    string eventHash = request.Arguments[1];
                    SimObject stored = RequireObject(id);
                    SimEvent? storedEvent = stored.Events.SingleOrDefault(item => item.Event.EventHash == eventHash);
                    if (storedEvent is null)
                    {
                        throw new FabricGatewayException(RegisterErrorCodes.NotFound);
                    }
                    return Json(new Dictionary<string, object?>
                    {
                        ["event"] = Element(VdoJson.SerializeEvent(storedEvent.Event)),
                        ["txid"] = storedEvent.TransactionId,
                    });
                }
                case "Replay":
                {
                    string cursor = request.Arguments[0];
                    int limit = int.Parse(request.Arguments[1], CultureInfo.InvariantCulture);
                    int start = ParseCursor(cursor);
                    SimReplay[] entries = _replay.Skip(start).Take(limit).ToArray();
                    string? next = entries.Length > 0 && start + entries.Length < _replay.Count ? entries[^1].Cursor : null;
                    return Json(new Dictionary<string, object?>
                    {
                        ["entries"] = entries.Select(item => new Dictionary<string, object?>
                        {
                            ["cursor"] = item.Cursor,
                            ["object"] = Element(VdoJson.SerializeObject(_objects[item.ObjectId].Object)),
                            ["event"] = Element(VdoJson.SerializeEvent(item.Event)),
                            ["txid"] = item.TransactionId,
                        }).ToArray(),
                        ["next_cursor"] = next,
                    });
                }
                default:
                    throw new FabricGatewayException(RegisterErrorCodes.InvalidEvent);
            }
        }
    }

    internal PreparedSimulation Prepare(string mspId, FabricSubmissionRequest request)
    {
        lock (_gate)
        {
            RequirePolicy(mspId);
            string operation = request.TransactionName;
            string idempotencyKey = operation == "Issue" ? request.Arguments[2] : request.Arguments[2];
            string requestHash = operation == "Issue" ? request.Arguments[3] : request.Arguments[3];
            if (_idempotency.TryGetValue(idempotencyKey, out SimIdempotency? repeated))
            {
                if (repeated.RequestHash != requestHash)
                {
                    throw new FabricGatewayException(RegisterErrorCodes.IdempotencyConflict);
                }
                return new PreparedSimulation(null, null, request, mspId, repeated.TransactionId);
            }

            VdoObject value;
            VdoHistoryEvent historyEvent;
            string? expected;
            if (operation == "Issue")
            {
                value = VdoJson.DeserializeObject(request.Arguments[0]);
                historyEvent = VdoJson.DeserializeEvent(request.Arguments[1]);
                expected = null;
                ValidateIssue(value, historyEvent);
            }
            else
            {
                historyEvent = VdoJson.DeserializeEvent(request.Arguments[0]);
                expected = request.Arguments[1];
                value = RequireObject(historyEvent.ObjectId).Object;
                ValidateAppend(value, historyEvent, expected, operation);
            }
            string transactionId = Convert.ToHexString(SHA256.HashData(
                Encoding.UTF8.GetBytes("vdo-fabric-sim-tx\x00" + string.Join('\x00', request.Arguments)))).ToLowerInvariant();
            string? observedHead = operation == "Issue" ? null : RequireObject(historyEvent.ObjectId).Head.EventHash;
            var simOperation = new SimOperation(operation, value, historyEvent, idempotencyKey, requestHash, transactionId);
            return new PreparedSimulation(simOperation, observedHead, request, mspId, null);
        }
    }

    internal FabricSubmission Commit(PreparedSimulation prepared)
    {
        lock (_gate)
        {
            SimOperation operation = prepared.Operation!;
            if (operation.Operation != "Issue")
            {
                string current = RequireObject(operation.Event.ObjectId).Head.EventHash;
                if (current != prepared.ObservedHead)
                {
                    return AddBlock(operation, prepared.Submitter, TxValidationCode.MvccReadConflict);
                }
            }
            Apply(operation);
            return AddBlock(operation, prepared.Submitter, TxValidationCode.Valid);
        }
    }

    internal FabricSubmission RequireSubmission(string transactionId)
    {
        lock (_gate)
        {
            FabricTransaction transaction = _transactions[transactionId];
            return new FabricSubmission(transaction.TransactionId, transaction.BlockNumber, transaction.BlockHash,
                transaction.ValidationCode, transaction.EndorsingOrganizations, transaction.CommittingOrganizations,
                transaction.PreparedTransaction, transaction.Block);
        }
    }

    internal FabricTransaction? GetTransaction(string transactionId)
    {
        lock (_gate)
        {
            return _transactions.TryGetValue(transactionId, out FabricTransaction? transaction) ? transaction : null;
        }
    }

    internal FabricBlock? GetBlock(ulong number)
    {
        lock (_gate)
        {
            SimBlock? block = _blocks.SingleOrDefault(item => item.Number == number);
            return block is null ? null : new FabricBlock(block.Number, block.Hash, block.RawBlock, block.Committers);
        }
    }

    public FabricLedgerSimulator CreateReplayedPeer(string expectedGenesisHash)
    {
        lock (_gate)
        {
            if (expectedGenesisHash != Options.GenesisHash)
            {
                throw new FabricGatewayException(RegisterErrorCodes.PolicyDenied);
            }
            var replayed = new FabricLedgerSimulator(Options, _identities.Values.ToArray(), _signatures);
            foreach (SimBlock block in _blocks)
            {
                Block raw = Block.Parser.ParseFrom(block.RawBlock);
                if (raw.Header.Number != block.Number || BlockHash(raw.Header) != block.Hash ||
                    block.ValidationCode == TxValidationCode.Valid && block.Operation is null)
                {
                    throw new FabricGatewayException(RegisterErrorCodes.InvalidEvent);
                }
                replayed._blocks.Add(block);
                replayed._transactions[block.TransactionId] = replayed.ToTransaction(block);
                if (block.ValidationCode == TxValidationCode.Valid)
                {
                    replayed.Apply(block.Operation!);
                }
            }
            return replayed;
        }
    }

    private FabricSubmission AddBlock(SimOperation operation, string submitter, TxValidationCode validationCode)
    {
        Envelope envelope = CreateEnvelope(operation, submitter);
        ulong number = (ulong)_blocks.Count + 1;
        var data = new BlockData { Data = { envelope.ToByteString() } };
        var header = new BlockHeader
        {
            Number = number,
            PreviousHash = _blocks.Count == 0 ? ByteString.CopyFrom(Convert.FromHexString(Options.GenesisHash)) : ByteString.CopyFrom(Convert.FromHexString(_blocks[^1].Hash)),
            DataHash = ByteString.CopyFrom(SHA256.HashData(data.ToByteArray())),
        };
        var metadata = new Hyperledger.Fabric.Protos.Metadata();
        foreach (SimulatedFabricIdentity identity in _identities.Values.OrderBy(item => item.MspId, StringComparer.Ordinal))
        {
            var signatureHeader = new SignatureHeader
            {
                Creator = identity.Identity.ToByteString(),
                Nonce = ByteString.CopyFrom(SHA256.HashData(Encoding.UTF8.GetBytes(operation.TransactionId + identity.MspId))),
            };
            byte[] message = [.. signatureHeader.ToByteArray(), .. header.ToByteArray()];
            metadata.Signatures.Add(new MetadataSignature
            {
                SignatureHeader = signatureHeader.ToByteString(),
                Signature = ByteString.CopyFrom(identity.Sign(message)),
            });
        }
        var block = new Block { Header = header, Data = data, Metadata = new BlockMetadata() };
        block.Metadata.Metadata.Add(metadata.ToByteString());
        block.Metadata.Metadata.Add(ByteString.Empty);
        block.Metadata.Metadata.Add(ByteString.CopyFrom([(byte)validationCode]));
        byte[] rawBlock = block.ToByteArray();
        string hash = BlockHash(header);
        string[] endorsers = _identities.Keys.Order(StringComparer.Ordinal).ToArray();
        string[] committers = endorsers;
        var simBlock = new SimBlock(operation.TransactionId, number, hash, validationCode, rawBlock, committers,
            validationCode == TxValidationCode.Valid ? operation : null);
        _blocks.Add(simBlock);
        var transaction = new FabricTransaction(operation.TransactionId, number, hash, validationCode, endorsers, committers,
            envelope.ToByteArray(), rawBlock);
        _transactions.Add(operation.TransactionId, transaction);
        return new FabricSubmission(operation.TransactionId, number, hash, validationCode, endorsers, committers,
            envelope.ToByteArray(), rawBlock);
    }

    private FabricTransaction ToTransaction(SimBlock block)
    {
        Block raw = Block.Parser.ParseFrom(block.RawBlock);
        Envelope envelope = Envelope.Parser.ParseFrom(raw.Data.Data[0]);
        string[] organisations = _identities.Keys.Order(StringComparer.Ordinal).ToArray();
        return new FabricTransaction(block.TransactionId, block.Number, block.Hash, block.ValidationCode,
            organisations, block.Committers, envelope.ToByteArray(), block.RawBlock);
    }

    private Envelope CreateEnvelope(SimOperation operation, string submitter)
    {
        var payload = new ChaincodeProposalPayload { Input = ByteString.CopyFromUtf8(operation.Operation) };
        var proposalResponsePayload = ByteString.CopyFrom(SHA256.HashData(payload.ToByteArray()));
        var endorsedAction = new ChaincodeEndorsedAction { ProposalResponsePayload = proposalResponsePayload };
        foreach (SimulatedFabricIdentity identity in _identities.Values.OrderBy(item => item.MspId, StringComparer.Ordinal))
        {
            byte[] identityBytes = identity.Identity.ToByteArray();
            endorsedAction.Endorsements.Add(new Endorsement
            {
                Endorser = ByteString.CopyFrom(identityBytes),
                Signature = ByteString.CopyFrom(identity.Sign([.. proposalResponsePayload.ToByteArray(), .. identityBytes])),
            });
        }
        var actionPayload = new ChaincodeActionPayload { ChaincodeProposalPayload = payload.ToByteString(), Action = endorsedAction };
        var transaction = new Transaction();
        transaction.Actions.Add(new TransactionAction { Payload = actionPayload.ToByteString() });
        var signatureHeader = new SignatureHeader
        {
            Creator = _identities[submitter].Identity.ToByteString(),
            Nonce = ByteString.CopyFrom(SHA256.HashData(Encoding.UTF8.GetBytes(operation.TransactionId))),
        };
        var channelHeader = new ChannelHeader
        {
            Type = 3,
            ChannelId = Options.ChannelId,
            TxId = operation.TransactionId,
            Extension = new ChaincodeHeaderExtension { ChaincodeId = new ChaincodeID { Name = Options.ChaincodeName } }.ToByteString(),
        };
        var payloadMessage = new Payload
        {
            Header = new Header { ChannelHeader = channelHeader.ToByteString(), SignatureHeader = signatureHeader.ToByteString() },
            Data = transaction.ToByteString(),
        };
        return new Envelope
        {
            Payload = payloadMessage.ToByteString(),
            Signature = ByteString.CopyFrom(_identities[submitter].Sign(payloadMessage.ToByteArray())),
        };
    }

    private void ValidateIssue(VdoObject value, VdoHistoryEvent historyEvent)
    {
        if (value.Register.Track != "fabric" || value.Register.ProtocolVersion != FabricRegisterOptions.ProtocolVersion || value.Register.Network != Options.Network)
        {
            throw new FabricGatewayException(RegisterErrorCodes.PolicyDenied);
        }
        _ = VdoHistory.Replay(value, [historyEvent]);
        VerifyObject(value);
        VerifyEvent(historyEvent);
        string objectHash = Base64Url.Encode(HashBindings.ComputeObjectHash(value));
        if (_objects.ContainsKey(value.ObjectId) || _objects.Values.Any(item => item.ObjectHash == objectHash) ||
            _objects.Values.SelectMany(item => item.Events).Any(item => item.Event.EventHash == historyEvent.EventHash))
        {
            throw new FabricGatewayException(RegisterErrorCodes.AlreadyExists);
        }
    }

    private void ValidateAppend(VdoObject value, VdoHistoryEvent historyEvent, string expected, string operation)
    {
        SimObject stored = RequireObject(value.ObjectId);
        string expectedOperation = operation == "Transfer" ? "transfer" : "revoke";
        VdoHead head = stored.Head;
        if (head.State == ObjectState.Revoked)
        {
            throw new FabricGatewayException(RegisterErrorCodes.Revoked);
        }
        if (head.EventHash != expected)
        {
            throw new FabricGatewayException(expectedOperation == "transfer" ? RegisterErrorCodes.ConflictingTransfer : RegisterErrorCodes.StaleHead);
        }
        if (historyEvent.Sequence != head.Sequence + 1 || historyEvent.PreviousHash != expected || historyEvent.Operation != expectedOperation)
        {
            throw new FabricGatewayException(RegisterErrorCodes.InvalidEvent);
        }
        VerifyEvent(historyEvent);
        if (operation == "Transfer")
        {
            if (historyEvent.Actor != head.Owner)
            {
                throw new FabricGatewayException(RegisterErrorCodes.WrongOwner);
            }
        }
        else if (operation != "Revoke" || historyEvent.Actor != value.Issuer)
        {
            throw new FabricGatewayException(RegisterErrorCodes.InvalidEvent);
        }
        _ = VdoHistory.Replay(value, [.. stored.Events.Select(item => item.Event), historyEvent]);
    }

    private void Apply(SimOperation operation)
    {
        if (operation.Operation == "Issue")
        {
            _objects.Add(operation.Object.ObjectId, new SimObject(operation.Object,
                Base64Url.Encode(HashBindings.ComputeObjectHash(operation.Object))));
        }
        SimObject stored = _objects[operation.Object.ObjectId];
        stored.Events.Add(new SimEvent(operation.Event, operation.TransactionId));
        stored.Head = VdoHistory.Replay(stored.Object, stored.Events.Select(item => item.Event).ToArray());
        _idempotency.Add(operation.IdempotencyKey,
            new SimIdempotency(operation.RequestHash, operation.Object.ObjectId, operation.Event.EventHash,
                operation.Event.Sequence, operation.TransactionId));
        _replay.Add(new SimReplay("f:" + (_replay.Count + 1).ToString(CultureInfo.InvariantCulture),
            operation.Object.ObjectId, operation.Event, operation.TransactionId));
    }

    private void VerifyObject(VdoObject value) => Verify(value.Issuer, value.IssuerSignature,
        HashBindings.ObjectSignaturePreimage(HashBindings.ComputeObjectHash(value)));

    private void VerifyEvent(VdoHistoryEvent value)
    {
        Signature signature = value.Signatures.Single(item => item.KeyId == value.Actor.KeyId && item.Suite == value.Actor.Suite);
        Verify(value.Actor, signature, HashBindings.EventSignaturePreimage(Base64Url.DecodeHash(value.EventHash)));
    }

    private void Verify(KeyReference key, Signature signature, byte[] preimage)
    {
        if (!_signatures.Verify(key, signature, preimage))
        {
            throw new FabricGatewayException(RegisterErrorCodes.InvalidSignature);
        }
    }

    private SimObject RequireObject(Guid id) => _objects.TryGetValue(id, out SimObject? stored)
        ? stored
        : throw new FabricGatewayException(RegisterErrorCodes.NotFound);

    private void RequirePolicy(string mspId)
    {
        if (!Options.AllowedWritingOrganizations.Contains(mspId, StringComparer.Ordinal) || !_identities.ContainsKey(mspId))
        {
            throw new FabricGatewayException(RegisterErrorCodes.PolicyDenied);
        }
    }

    private int ParseCursor(string cursor)
    {
        if (cursor.Length == 0)
        {
            return 0;
        }
        if (!cursor.StartsWith("f:", StringComparison.Ordinal) ||
            !int.TryParse(cursor.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) ||
            parsed < 1 || parsed > _replay.Count || cursor != "f:" + parsed.ToString(CultureInfo.InvariantCulture))
        {
            throw new FabricGatewayException(RegisterErrorCodes.InvalidEvent);
        }
        return parsed;
    }

    private static Dictionary<string, object?> CommitMap(Guid objectId, string eventHash, long sequence, string transactionId) => new()
    {
        ["status"] = "committed", ["object_id"] = objectId.ToString("D"), ["event_hash"] = eventHash,
        ["sequence"] = sequence, ["txid"] = transactionId,
    };

    private static byte[] Json(object value) => JcsCanonicalizer.Canonicalize(JsonSerializer.SerializeToElement(value));
    private static JsonElement Element(byte[] raw) => JsonDocument.Parse(raw).RootElement.Clone();

    internal static string BlockHash(BlockHeader header)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            writer.WriteInteger(header.Number);
            writer.WriteOctetString(header.PreviousHash.ToByteArray());
            writer.WriteOctetString(header.DataHash.ToByteArray());
        }
        return Convert.ToHexString(SHA256.HashData(writer.Encode())).ToLowerInvariant();
    }
}

internal sealed record PreparedSimulation(
    SimOperation? Operation,
    string? ObservedHead,
    FabricSubmissionRequest Request,
    string Submitter,
    string? OriginalTransactionId);

internal sealed record SimOperation(
    string Operation,
    VdoObject Object,
    VdoHistoryEvent Event,
    string IdempotencyKey,
    string RequestHash,
    string TransactionId);

internal sealed class SimObject(VdoObject value, string objectHash)
{
    internal VdoObject Object { get; } = value;
    internal string ObjectHash { get; } = objectHash;
    internal List<SimEvent> Events { get; } = [];
    internal VdoHead Head { get; set; } = null!;
}

internal sealed record SimEvent(VdoHistoryEvent Event, string TransactionId);
internal sealed record SimIdempotency(string RequestHash, Guid ObjectId, string EventHash, long Sequence, string TransactionId);
internal sealed record SimReplay(string Cursor, Guid ObjectId, VdoHistoryEvent Event, string TransactionId);
public sealed record SimulatedFabricBlock(
    string TransactionId,
    ulong Number,
    string Hash,
    TxValidationCode ValidationCode,
    byte[] RawBlock,
    IReadOnlyList<string> Committers);

internal sealed record SimBlock(
    string TransactionId,
    ulong Number,
    string Hash,
    TxValidationCode ValidationCode,
    byte[] RawBlock,
    IReadOnlyList<string> Committers,
    SimOperation? Operation);
