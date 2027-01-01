// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ScooterCoinSim;
using Vdo.Cli;
using Vdo.Core;
using Vdo.Crypto;
using Vdo.Register.Abstractions;
using Vdo.Register.PostgreSql;
using Vdo.Register.ScooterCoin;

namespace Vdo.Demo;

/// <summary>
/// An explicitly simulated, in-memory SQL event log connected to the production batch-anchor and offline verifier.
/// It never opens a database or network connection.
/// </summary>
internal sealed class SqlAnchoringDemo
{
    private readonly string _trustPath;
    private readonly DemoSigning _signing;
    private readonly VdoTrustArchive _archive;
    private readonly VdoTrustedVerifier _trustedVerifier = new();
    private readonly DemoIdentity _register;
    private readonly DemoIdentity _exporter;
    private readonly DemoIdentity _anchor;
    private readonly ScooterCoinBatchAnchor _batchAnchor;
    private readonly ChainOutPoint _initialFunding;
    private readonly string _network = Guid.NewGuid().ToString("D");
    private readonly List<StoredEvent> _events = [];
    private VdoObject? _object;
    private AnchoredBatch? _batch;
    private byte[]? _originalProof;
    private byte[]? _tamperedProof;
    private bool _tampered;

    internal SqlAnchoringDemo(string sessionDirectory, DemoSigning signing)
    {
        _signing = signing;
        _register = signing.Identities["register"];
        _exporter = signing.Identities["exporter"];
        _anchor = GenerateIdentity("SQL batch anchor", "register");
        _archive = CreateArchive();
        _trustPath = Path.Combine(sessionDirectory, "sql-anchor-trust-archive.json");
        File.WriteAllBytes(_trustPath, VdoTrustArchiveJson.Serialize(_archive, indented: true));

        var simulated = new SimulatedChain(ScooterCoinChainOptions.SimnetChainId);
        var chain = new SimulatedScooterCoinChain(simulated, produceBlockOnSubmit: true, initialBlockTime: 1000);
        var funding = simulated.GetUnspentOutputs().Single().OutPoint;
        _initialFunding = new ChainOutPoint(funding.TransactionId, funding.OutputIndex);
        _batchAnchor = new ScooterCoinBatchAnchor(
            chain,
            new DemoReceiptSigner(_anchor),
            new ScooterCoinChainOptions
            {
                InitialFundingOutPoint = _initialFunding,
                RequiredConfirmationDepth = 1,
                FundingScript = "simkey:vdo-sql-demo-synthetic-funding",
            });
    }

    internal JsonElement State()
    {
        return DemoJson.Element(new
        {
            storage = "in-memory-postgresql-simulation",
            chain = "in-process-scootercoin-simulator",
            protocol_version = ScooterCoinBatchAnchor.PostgreSqlReceiptProtocol,
            object_id = _object?.ObjectId,
            events = _events.Select(item => new
            {
                register_sequence = item.RegisterSequence,
                sequence = item.Event.Sequence,
                operation = item.Event.Operation,
                event_hash = item.Event.EventHash,
                actor = item.Event.Actor.KeyId,
                recipient = item.Event.Recipient?.KeyId,
                hash_valid = EventHashIsValid(item.Event),
            }).ToArray(),
            batch = _batch is null ? null : new
            {
                batch_id = _batch.BatchId,
                first_register_sequence = _batch.FirstRegisterSequence,
                last_register_sequence = _batch.LastRegisterSequence,
                event_count = _batch.Receipts.Count,
                merkle_root = _batch.Root,
                transaction_id = _batch.Prepared.TransactionId,
                output_index = _batch.Prepared.OutputIndex,
                block_hash = _batch.Observation.BlockHash,
                block_height = _batch.Observation.BlockHeight,
                confirmation_depth = _batch.Observation.ConfirmationDepth,
                status = FinalityStatus.Final,
                receipts = _batch.Receipts.Select(receipt => new
                {
                    sequence = receipt.Sequence,
                    event_hash = receipt.EventHash,
                    protocol_version = receipt.ProtocolVersion,
                    batch_merkle_index = receipt.Details.GetProperty("batch_merkle_index").GetInt32(),
                    batch_merkle_branch = receipt.Details.GetProperty("batch_merkle_branch"),
                }).ToArray(),
            },
            proof_available = _originalProof is not null,
            tampered = _tampered,
        });
    }

    internal Task<JsonElement> CreateObjectAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_object is not null || _events.Count != 0)
        {
            throw new DemoRequestException(StatusCodes.Status409Conflict, "already_exists", "The SQL anchoring demo already has an object.");
        }

        var register = new RegisterInfo(
            "postgresql",
            "postgresql",
            _network,
            PostgreSqlRegister.ProtocolVersion,
            "simulated confirmation depth 1",
            false);
        var issued = _signing.Issue(register);
        ValidateTrustedEvent(issued.Object, issued.Event);
        _object = issued.Object;
        Append(issued.Event);
        return Task.FromResult(DemoJson.Element(new
        {
            object_id = issued.Object.ObjectId,
            event_hash = issued.Event.EventHash,
            register_sequence = _events[0].RegisterSequence,
        }));
    }

    internal Task<JsonElement> AppendTransferAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var value = RequireObject();
        if (_events.Count != 1 || _batch is not null || _tampered)
        {
            throw new DemoRequestException(StatusCodes.Status409Conflict, "invalid_event", "The SQL anchoring transfer requires one newly issued, unanchored event.");
        }

        var head = CurrentHeadInfo();
        var transfer = _signing.Transfer(value, head, "alice", "bob");
        ValidateTrustedEvent(value, transfer.Event);
        Append(transfer.Event);
        return Task.FromResult(DemoJson.Element(new
        {
            event_hash = transfer.Event.EventHash,
            register_sequence = _events[^1].RegisterSequence,
            sequence = transfer.Event.Sequence,
        }));
    }

    internal async Task<JsonElement> AnchorBatchAsync(CancellationToken cancellationToken)
    {
        _ = RequireObject();
        if (_events.Count != 2 || _batch is not null || _tampered)
        {
            throw new DemoRequestException(StatusCodes.Status409Conflict, "invalid_event", "The SQL anchoring batch requires exactly two untouched events and no previous batch.");
        }

        var hashes = _events.Select(item => item.Event.EventHash).ToArray();
        var root = PostgreSqlAnchorMerkle.ComputeRoot(hashes);
        var batchId = BatchId(_events[0].RegisterSequence, _events[^1].RegisterSequence, root);
        var prepared = await _batchAnchor.PrepareAsync(root, _initialFunding, cancellationToken).ConfigureAwait(false);
        await _batchAnchor.BroadcastAsync(prepared, cancellationToken).ConfigureAwait(false);
        var observation = await _batchAnchor.ObserveAsync(prepared, cancellationToken).ConfigureAwait(false)
            ?? throw new DemoRequestException(StatusCodes.Status409Conflict, "register_unavailable", "The simulated anchor transaction is unavailable.");
        if (observation.Status != ChainTransactionStatus.Confirmed || observation.ConfirmationDepth < 1)
        {
            throw new DemoRequestException(StatusCodes.Status409Conflict, "not_final", "The simulated anchor transaction did not reach the required depth.");
        }

        var receipts = new List<VdoReceipt>(_events.Count);
        for (var index = 0; index < _events.Count; index++)
        {
            var item = _events[index];
            var receipt = await _batchAnchor.CreateReceiptAsync(
                prepared,
                item.Event.ObjectId,
                item.Event,
                batchId,
                _events[0].RegisterSequence,
                _events[^1].RegisterSequence,
                _events.Count,
                index,
                PostgreSqlAnchorMerkle.CreateBranch(hashes, index),
                observation,
                Now(),
                cancellationToken).ConfigureAwait(false);
            RequireTrusted(_trustedVerifier.VerifyReceipt(receipt, _archive));
            receipts.Add(receipt);
        }

        _batch = new AnchoredBatch(
            batchId,
            _events[0].RegisterSequence,
            _events[^1].RegisterSequence,
            root,
            prepared,
            observation,
            receipts);
        return DemoJson.Element(new
        {
            batch_id = batchId,
            merkle_root = root,
            event_count = receipts.Count,
            transaction_id = prepared.TransactionId,
            block_hash = observation.BlockHash,
            confirmation_depth = observation.ConfirmationDepth,
        });
    }

    internal async Task<JsonElement> ExportAndVerifyAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _ = RequireBatch();
        if (_tampered)
        {
            throw new DemoRequestException(StatusCodes.Status409Conflict, "invalid_event", "Reset the demo before exporting another original SQL anchor proof.");
        }

        var bytes = CreateProof();
        _originalProof = bytes;
        _tamperedProof = null;
        await File.WriteAllBytesAsync(OriginalProofPath, bytes, cancellationToken).ConfigureAwait(false);
        DeleteIfPresent(TamperedProofPath);
        var verification = Verify(OriginalProofPath);
        return DemoJson.Element(new
        {
            proof = Parse(bytes),
            verification = verification.Report,
            exit_code = verification.ExitCode,
        });
    }

    internal async Task<JsonElement> TamperStoredTransferAndVerifyAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _ = RequireBatch();
        if (_originalProof is null || _events.Count != 2 || _tampered)
        {
            throw new DemoRequestException(StatusCodes.Status409Conflict, "not_found", "Export an untouched SQL anchor proof before the stored-event tamper step.");
        }

        var stored = _events[1];
        _events[1] = stored with
        {
            Event = stored.Event with { Recipient = _signing.Identities["carol"].Reference },
        };
        _tampered = true;
        var bytes = CreateTamperedProofFromOriginal();
        _tamperedProof = bytes;
        await File.WriteAllBytesAsync(TamperedProofPath, bytes, cancellationToken).ConfigureAwait(false);
        var verification = Verify(TamperedProofPath);
        return DemoJson.Element(new
        {
            verification = verification.Report,
            exit_code = verification.ExitCode,
            changed_register_sequence = stored.RegisterSequence,
            threat_id = "T02",
            threat_url = "/docs/en/threat-model.md#t02",
        });
    }

    internal Task<JsonElement> VerifyOriginalAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_originalProof is null)
        {
            throw new DemoRequestException(StatusCodes.Status409Conflict, "not_found", "Export an original SQL anchor proof first.");
        }

        var verification = Verify(OriginalProofPath);
        return Task.FromResult(DemoJson.Element(new
        {
            verification = verification.Report,
            exit_code = verification.ExitCode,
        }));
    }

    internal byte[] ProofBytes(string kind) => kind switch
    {
        "original" => _originalProof ?? throw ProofRequired(),
        "tampered" => _tamperedProof ?? throw new DemoRequestException(StatusCodes.Status404NotFound, "not_found", "No tampered SQL anchor proof exists."),
        _ => throw new DemoRequestException(StatusCodes.Status400BadRequest, "invalid_arguments", "The SQL anchor proof kind must be original or tampered."),
    };

    internal byte[] TrustBytes() => File.ReadAllBytes(_trustPath);

    private void Append(VdoHistoryEvent historyEvent)
    {
        _ = VdoHistory.Replay(RequireObject(), [.. _events.Select(item => item.Event), historyEvent]);
        var receipt = CreateSqlReceipt(historyEvent);
        RequireTrusted(_trustedVerifier.VerifyReceipt(receipt, _archive));
        _events.Add(new StoredEvent(_events.Count + 1, historyEvent, receipt));
    }

    private VdoReceipt CreateSqlReceipt(VdoHistoryEvent historyEvent)
    {
        var unsigned = new VdoReceipt(
            "postgresql",
            _network,
            PostgreSqlRegister.ProtocolVersion,
            historyEvent.ObjectId,
            historyEvent.EventHash,
            historyEvent.Sequence,
            "authoritative",
            FinalityStatus.Final,
            Now(),
            JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["isolation"] = "serializable" }),
            Base64Url.Encode(new byte[32]),
            Placeholder(_register.Reference));
        var withHash = unsigned with { ReceiptHash = Base64Url.Encode(HashBindings.ComputeReceiptHash(unsigned)) };
        return withHash with { ReceiptSignature = new VdoSigner().SignReceipt(withHash, _register.Reference, _register.PrivateKey) };
    }

    private byte[] CreateProof()
    {
        var value = RequireObject();
        var batch = RequireBatch();
        var history = _events.Select(item => item.Event).ToArray();
        var head = VdoHistory.Replay(value, history);
        var receipts = new List<VdoReceipt> { _events[^1].AuthoritativeReceipt };
        receipts.AddRange(batch.Receipts);
        var unsigned = new VdoProof(
            VdoConstants.ProofFormat,
            Guid.NewGuid(),
            Now(),
            value,
            history,
            head,
            receipts,
            _exporter.Reference,
            Base64Url.Encode(new byte[32]),
            Placeholder(_exporter.Reference));
        var withHash = unsigned with { ProofHash = Base64Url.Encode(HashBindings.ComputeProofHash(unsigned)) };
        var proof = withHash with { ProofSignature = new VdoSigner().SignProof(withHash, _exporter.PrivateKey) };
        _ = VdoProofValidator.ValidateStructureAndHashes(proof);
        RequireTrusted(VdoProofCrypto.Verify(proof, _archive));
        return VdoJson.SerializeProof(proof, indented: true);
    }

    private byte[] CreateTamperedProofFromOriginal()
    {
        var root = JsonNode.Parse(_originalProof!) as JsonObject
            ?? throw new JsonException("The original SQL anchor proof was not an object.");
        root["history"]![1]!["recipient"] = JsonSerializer.SerializeToNode(
            _signing.Identities["carol"].Reference,
            DemoJson.Options);
        return Encoding.UTF8.GetBytes(root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    private (int ExitCode, JsonElement Report) Verify(string proofPath)
    {
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        var exitCode = VdoCliApplication.Run(["verify", proofPath, "--trust", _trustPath, "--json"], output);
        using var document = JsonDocument.Parse(DemoRuntime.VerificationJsonWithTranslationKeys(output.ToString()));
        return (exitCode, document.RootElement.Clone());
    }

    private VdoTrustArchive CreateArchive()
    {
        var validFrom = Now().AddMinutes(-5);
        var keys = new List<VdoTrustedKey>
        {
            Trusted(_signing.Identities["issuer"], VdoTrustRoles.Issuer, "*", validFrom),
            Trusted(_signing.Identities["alice"], VdoTrustRoles.Owner, "*", validFrom),
            Trusted(_signing.Identities["bob"], VdoTrustRoles.Owner, "*", validFrom),
            Trusted(_signing.Identities["carol"], VdoTrustRoles.Owner, "*", validFrom),
            Trusted(_register, VdoTrustRoles.Register, _network, validFrom),
            Trusted(_exporter, VdoTrustRoles.Exporter, "*", validFrom),
            Trusted(_anchor, VdoTrustRoles.Register, ScooterCoinChainOptions.SimnetChainId, validFrom),
        };
        return new VdoTrustArchive(1, keys);
    }

    private void ValidateTrustedEvent(VdoObject value, VdoHistoryEvent historyEvent)
    {
        VdoModelValidator.ValidateObject(value);
        VdoModelValidator.ValidateEvent(historyEvent);
        HashBindings.ValidateEventHash(historyEvent);
        _ = VdoHistory.Replay(value, [.. _events.Select(item => item.Event), historyEvent]);
        RequireTrusted(_trustedVerifier.VerifyObject(value, _archive));
        RequireTrusted(_trustedVerifier.VerifyEvent(historyEvent, value.Register.Network, _archive));
    }

    private HeadInfo CurrentHeadInfo()
    {
        var head = VdoHistory.Replay(RequireObject(), _events.Select(item => item.Event).ToArray());
        return new HeadInfo(head.Sequence, head.EventHash, head.State, head.Owner, FinalityStatus.Final);
    }

    private VdoObject RequireObject() => _object ?? throw new DemoRequestException(
        StatusCodes.Status409Conflict,
        "not_found",
        "Create a synthetic SQL object first.");

    private AnchoredBatch RequireBatch() => _batch ?? throw new DemoRequestException(
        StatusCodes.Status409Conflict,
        "not_found",
        "Anchor the two SQL events first.");

    private Guid BatchId(long first, long last, string root)
    {
        var text = string.Create(
            CultureInfo.InvariantCulture,
            $"vdo-postgresql-anchor-batch-v1\0{_network:D}:{first}:{last}:{root}");
        var bytes = SHA256.HashData(Encoding.ASCII.GetBytes(text))[..16];
        bytes[6] = (byte)(bytes[6] & 0x0f | 0x40);
        bytes[8] = (byte)(bytes[8] & 0x3f | 0x80);
        return new Guid(bytes);
    }

    private static bool EventHashIsValid(VdoHistoryEvent historyEvent)
    {
        try
        {
            HashBindings.ValidateEventHash(historyEvent);
            return true;
        }
        catch (VdoFormatException)
        {
            return false;
        }
    }

    private static DemoIdentity GenerateIdentity(string label, string role)
    {
        using var algorithm = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var parameters = algorithm.ExportParameters(includePrivateParameters: true);
        var publicKey = new byte[65];
        publicKey[0] = 4;
        parameters.Q.X!.CopyTo(publicKey, 1);
        parameters.Q.Y!.CopyTo(publicKey, 33);
        var reference = VdoSignatureSuiteRegistry.Default.Get(VdoConstants.EcdsaSecp256r1Sha256).CreateKeyReference(publicKey);
        return new DemoIdentity(label, role, reference, parameters.D!);
    }

    private static VdoTrustedKey Trusted(DemoIdentity identity, string role, string network, DateTimeOffset validFrom) =>
        new(identity.Reference.KeyId, identity.Reference.Suite, identity.Reference.PublicKey, role, network, validFrom, null, null);

    private static Signature Placeholder(KeyReference key) => new(key.Suite, key.KeyId, Base64Url.Encode(new byte[64]));

    private static DateTimeOffset Now()
    {
        var now = DateTimeOffset.UtcNow;
        return new DateTimeOffset(now.Ticks - now.Ticks % TimeSpan.TicksPerMillisecond, TimeSpan.Zero);
    }

    private static void RequireTrusted(VdoVerificationResult result)
    {
        if (!result.IsValid)
        {
            throw new InvalidOperationException("The synthetic SQL anchoring demo failed its own cryptographic validation: " + result.ErrorCode);
        }
    }

    private static JsonElement Parse(byte[] bytes)
    {
        using var document = JsonDocument.Parse(bytes);
        return document.RootElement.Clone();
    }

    private static void DeleteIfPresent(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private static DemoRequestException ProofRequired() => new(
        StatusCodes.Status409Conflict,
        "not_found",
        "Export an SQL anchor proof before downloading it.");

    private string OriginalProofPath => Path.Combine(Path.GetDirectoryName(_trustPath)!, "sql-anchor-original.vdo-proof.json");

    private string TamperedProofPath => Path.Combine(Path.GetDirectoryName(_trustPath)!, "sql-anchor-tampered.vdo-proof.json");

    private sealed record StoredEvent(long RegisterSequence, VdoHistoryEvent Event, VdoReceipt AuthoritativeReceipt);

    private sealed record AnchoredBatch(
        Guid BatchId,
        long FirstRegisterSequence,
        long LastRegisterSequence,
        string Root,
        PreparedScooterCoinAnchor Prepared,
        ChainTransactionObservation Observation,
        IReadOnlyList<VdoReceipt> Receipts);

    private sealed class DemoReceiptSigner(DemoIdentity identity) : IReceiptSigner
    {
        private readonly VdoSigner _signer = new();

        public string Suite => identity.Reference.Suite;

        public string KeyId => identity.Reference.KeyId;

        public Signature Sign(ReadOnlySpan<byte> preimage) =>
            _signer.SignPreimage(preimage.ToArray(), identity.Reference, identity.PrivateKey);
    }
}
