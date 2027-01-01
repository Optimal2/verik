// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Globalization;
using System.Text.Json;
using Vdo.Core;
using Vdo.Register.Abstractions;

namespace Vdo.Register.Memory;

public sealed class MemoryRegister : IRegister
{
    public const int MaxPageSize = 1_000;
    public const string ProtocolVersion = "vdo-memory-register-v1";

    private readonly object _gate = new();
    private readonly Dictionary<Guid, StoredObject> _objects = new();
    private readonly Dictionary<string, StoredIdempotency> _idempotency = new(StringComparer.Ordinal);
    private readonly List<ReplayEntry> _replay = [];
    private readonly ISignatureVerifier _signatureVerifier;
    private readonly IReceiptSigner _receiptSigner;
    private readonly TimeProvider _timeProvider;

    public MemoryRegister(
        string network,
        ISignatureVerifier signatureVerifier,
        IReceiptSigner receiptSigner,
        TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(network);
        ArgumentNullException.ThrowIfNull(signatureVerifier);
        ArgumentNullException.ThrowIfNull(receiptSigner);
        Network = network;
        _signatureVerifier = signatureVerifier;
        _receiptSigner = receiptSigner;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string Network { get; }

    /// <summary>Restores a selected active head in place for fork tests without changing the public register contract.</summary>
    internal void RollbackToHeadForTest(Guid objectId, string headEventHash)
    {
        try
        {
            _ = Base64Url.DecodeHash(headEventHash, RegisterErrorCodes.InvalidEvent);
            lock (_gate)
            {
                var stored = GetStoredObject(objectId);
                var headIndex = stored.Events.FindIndex(item => item.EventHash == headEventHash);
                if (headIndex < 0)
                {
                    throw Error(RegisterErrorCodes.NotFound, objectId);
                }

                var removed = stored.Events.Skip(headIndex + 1).ToArray();
                if (removed.Length == 0)
                {
                    return;
                }

                var reorgedReceipts = new Dictionary<string, VdoReceipt>(StringComparer.Ordinal);
                foreach (var historyEvent in removed)
                {
                    var receiptIndex = stored.Receipts.FindIndex(item => item.EventHash == historyEvent.EventHash);
                    if (receiptIndex < 0)
                    {
                        throw new RegisterException(RegisterErrorCodes.Internal);
                    }

                    reorgedReceipts.Add(historyEvent.EventHash, ReorgReceipt(stored.Receipts[receiptIndex]));
                }

                stored.Events.RemoveRange(headIndex + 1, removed.Length);
                foreach (var receipt in reorgedReceipts)
                {
                    var receiptIndex = stored.Receipts.FindIndex(item => item.EventHash == receipt.Key);
                    stored.Receipts[receiptIndex] = receipt.Value;
                }

                var removedHashes = reorgedReceipts.Keys.ToHashSet(StringComparer.Ordinal);
                foreach (var key in _idempotency
                    .Where(item => removedHashes.Contains(item.Value.Result.EventHash))
                    .Select(item => item.Key)
                    .ToArray())
                {
                    var idempotency = _idempotency[key];
                    _idempotency[key] = idempotency with
                    {
                        Result = idempotency.Result with
                        {
                            Status = FinalityStatus.Reorged,
                            Receipt = reorgedReceipts[idempotency.Result.EventHash],
                        },
                    };
                }

                stored.Head = VdoHistory.Replay(stored.Object, stored.Events);
                _replay.RemoveAll(item => item.Object.ObjectId == objectId && removedHashes.Contains(item.Event.EventHash));
                for (var index = 0; index < _replay.Count; index++)
                {
                    _replay[index] = _replay[index] with { Cursor = Cursor(index + 1) };
                }
            }
        }
        catch (VdoFormatException exception)
        {
            throw MapFormat(exception, objectId);
        }
    }

    public Task<CommitResult> Issue(IssueCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            RequireIdempotencyKey(command.IdempotencyKey, RegisterErrorCodes.InvalidObject);
            var requestHash = RegisterRequestHash.Compute(command);
            ValidateObjectAndEvent(command.Object, command.Event);
            RequireRegister(command.Object.Register);
            var objectHash = Base64Url.Encode(HashBindings.ComputeObjectHash(command.Object));
            _ = VdoHistory.Replay(command.Object, [command.Event]);
            VerifyObjectSignature(command.Object);
            VerifyEventSignature(command.Event);

            lock (_gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (TryGetIdempotentResult(command.IdempotencyKey, requestHash, out var repeated))
                {
                    return Task.FromResult(repeated);
                }

                if (_objects.ContainsKey(command.Object.ObjectId) ||
                    _objects.Values.Any(item => item.ObjectHash == objectHash) ||
                    _replay.Any(item => item.Event.EventHash == command.Event.EventHash))
                {
                    throw Error(RegisterErrorCodes.AlreadyExists, command.Object.ObjectId);
                }

                var stored = new StoredObject(command.Object, objectHash);
                var result = Commit(stored, command.Event);
                _objects.Add(command.Object.ObjectId, stored);
                _idempotency.Add(command.IdempotencyKey, new StoredIdempotency(requestHash, result));
                return Task.FromResult(result);
            }
        }
        catch (VdoFormatException exception)
        {
            throw MapFormat(exception, command.Object?.ObjectId);
        }
    }

    public Task<CommitResult> Transfer(TransferCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            RequireIdempotencyKey(command.IdempotencyKey, RegisterErrorCodes.InvalidEvent);
            var requestHash = RegisterRequestHash.Compute(command);
            ValidateEvent(command.Event, command.ExpectedPreviousHash);

            lock (_gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (TryGetIdempotentResult(command.IdempotencyKey, requestHash, out var repeated))
                {
                    return Task.FromResult(repeated);
                }

                var stored = GetStoredObject(command.Event.ObjectId);
                if (stored.Head.State == ObjectState.Revoked)
                {
                    throw Error(RegisterErrorCodes.Revoked, stored.Object.ObjectId, stored.Head);
                }

                RequireExpectedTransferHead(command, stored.Head);
                if (command.Event.Sequence != stored.Head.Sequence + 1 ||
                    command.Event.PreviousHash != command.ExpectedPreviousHash ||
                    command.Event.Operation != "transfer")
                {
                    throw Error(RegisterErrorCodes.InvalidEvent, stored.Object.ObjectId, stored.Head);
                }

                VerifyEventSignature(command.Event);
                if (command.Event.Actor != stored.Head.Owner)
                {
                    throw Error(RegisterErrorCodes.WrongOwner, stored.Object.ObjectId, stored.Head);
                }

                _ = VdoHistory.Replay(stored.Object, [.. stored.Events, command.Event]);
                var result = Commit(stored, command.Event);
                _idempotency.Add(command.IdempotencyKey, new StoredIdempotency(requestHash, result));
                return Task.FromResult(result);
            }
        }
        catch (VdoFormatException exception)
        {
            throw MapFormat(exception, command.Event?.ObjectId);
        }
    }

    public Task<CommitResult> Revoke(RevokeCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            RequireIdempotencyKey(command.IdempotencyKey, RegisterErrorCodes.InvalidEvent);
            var requestHash = RegisterRequestHash.Compute(command);
            ValidateEvent(command.Event, command.ExpectedPreviousHash);

            lock (_gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (TryGetIdempotentResult(command.IdempotencyKey, requestHash, out var repeated))
                {
                    return Task.FromResult(repeated);
                }

                var stored = GetStoredObject(command.Event.ObjectId);
                if (stored.Head.State == ObjectState.Revoked)
                {
                    throw Error(RegisterErrorCodes.Revoked, stored.Object.ObjectId, stored.Head);
                }

                if (stored.Head.EventHash != command.ExpectedPreviousHash)
                {
                    throw Error(RegisterErrorCodes.StaleHead, stored.Object.ObjectId, stored.Head);
                }

                if (command.Event.Sequence != stored.Head.Sequence + 1 ||
                    command.Event.PreviousHash != command.ExpectedPreviousHash ||
                    command.Event.Operation != "revoke" ||
                    command.Event.Actor != stored.Object.Issuer ||
                    command.Event.Recipient is not null ||
                    command.Event.Reason is null)
                {
                    throw Error(RegisterErrorCodes.InvalidEvent, stored.Object.ObjectId, stored.Head);
                }

                VerifyEventSignature(command.Event);
                _ = VdoHistory.Replay(stored.Object, [.. stored.Events, command.Event]);
                var result = Commit(stored, command.Event);
                _idempotency.Add(command.IdempotencyKey, new StoredIdempotency(requestHash, result));
                return Task.FromResult(result);
            }
        }
        catch (VdoFormatException exception)
        {
            throw MapFormat(exception, command.Event?.ObjectId);
        }
    }

    public Task<ObjectRecord> GetObject(Guid objectId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var stored = GetStoredObject(objectId);
            return Task.FromResult(new ObjectRecord(stored.Object, stored.ObjectHash));
        }
    }

    public Task<HistoryPage> GetHistory(
        Guid objectId,
        long afterSequence,
        int limit,
        CancellationToken cancellationToken = default)
    {
        ValidatePage(afterSequence, limit);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var stored = GetStoredObject(objectId);
            var events = stored.Events.Where(item => item.Sequence > afterSequence).Take(limit).ToArray();
            var next = events.Length > 0 && afterSequence + events.Length < stored.Head.Sequence
                ? (long?)events[^1].Sequence
                : null;
            return Task.FromResult(new HistoryPage(events, next));
        }
    }

    public Task<HeadRecord> GetHead(Guid objectId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var stored = GetStoredObject(objectId);
            var head = stored.Head;
            var receipt = stored.Receipts.Single(item => item.EventHash == head.EventHash);
            return Task.FromResult(new HeadRecord(head.Sequence, head.EventHash, head.State, head.Owner, receipt.Status));
        }
    }

    public Task<VdoReceipt> GetReceipt(
        Guid objectId,
        string eventHash,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            _ = Base64Url.DecodeHash(eventHash, RegisterErrorCodes.InvalidEvent);
            lock (_gate)
            {
                var stored = GetStoredObject(objectId);
                var receipt = stored.Receipts.SingleOrDefault(item => item.EventHash == eventHash);
                if (receipt is null)
                {
                    throw Error(RegisterErrorCodes.NotFound, objectId);
                }

                return Task.FromResult(receipt);
            }
        }
        catch (VdoFormatException exception)
        {
            throw MapFormat(exception, objectId);
        }
    }

    public Task<ReplayPage> Replay(
        string? afterCursor,
        int limit,
        CancellationToken cancellationToken = default)
    {
        ValidatePage(-1, limit);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var start = ParseCursor(afterCursor);
            var entries = _replay.Skip(start).Take(limit).ToArray();
            var next = start + entries.Length < _replay.Count && entries.Length > 0
                ? entries[^1].Cursor
                : null;
            return Task.FromResult(new ReplayPage(entries, next));
        }
    }

    private CommitResult Commit(StoredObject stored, VdoHistoryEvent historyEvent)
    {
        var receipt = CreateReceipt(stored.Object, historyEvent);
        stored.Events.Add(historyEvent);
        var existingReceipt = stored.Receipts.FindIndex(item => item.EventHash == historyEvent.EventHash);
        if (existingReceipt >= 0)
        {
            stored.Receipts[existingReceipt] = receipt;
        }
        else
        {
            stored.Receipts.Add(receipt);
        }

        stored.Head = VdoHistory.Replay(stored.Object, stored.Events);
        _replay.Add(new ReplayEntry(Cursor(_replay.Count + 1), stored.Object, historyEvent));
        return new CommitResult(FinalityStatus.Final, historyEvent.EventHash, historyEvent.Sequence, receipt);
    }

    private VdoReceipt CreateReceipt(VdoObject value, VdoHistoryEvent historyEvent)
    {
        var placeholder = new VdoReceipt(
            "memory",
            Network,
            ProtocolVersion,
            value.ObjectId,
            historyEvent.EventHash,
            historyEvent.Sequence,
            "authoritative",
            FinalityStatus.Final,
            Now(),
            JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["register_sequence"] = _replay.Count + 1,
                ["test_only"] = true,
            }),
            Base64Url.Encode(new byte[32]),
            new Signature(_receiptSigner.Suite, _receiptSigner.KeyId, Base64Url.Encode([0])));
        return SignReceipt(placeholder);
    }

    private VdoReceipt ReorgReceipt(VdoReceipt receipt) => SignReceipt(receipt with
    {
        Status = FinalityStatus.Reorged,
        ObservedAt = Now(),
        ReceiptHash = Base64Url.Encode(new byte[32]),
        ReceiptSignature = new Signature(_receiptSigner.Suite, _receiptSigner.KeyId, Base64Url.Encode([0])),
    });

    private VdoReceipt SignReceipt(VdoReceipt placeholder)
    {
        var receiptHash = Base64Url.Encode(HashBindings.ComputeReceiptHash(placeholder));
        var signature = _receiptSigner.Sign(HashBindings.ReceiptSignaturePreimage(Base64Url.DecodeHash(receiptHash)));
        if (signature.Suite != _receiptSigner.Suite || signature.KeyId != _receiptSigner.KeyId)
        {
            throw new RegisterException(RegisterErrorCodes.InvalidSignature);
        }

        var receipt = placeholder with { ReceiptHash = receiptHash, ReceiptSignature = signature };
        HashBindings.ValidateReceiptHash(receipt);
        return receipt;
    }

    private static string Cursor(int position) => "m:" + position.ToString(CultureInfo.InvariantCulture);

    private DateTimeOffset Now()
    {
        var now = _timeProvider.GetUtcNow();
        return new DateTimeOffset(now.Ticks - now.Ticks % TimeSpan.TicksPerMillisecond, TimeSpan.Zero);
    }

    private void VerifyObjectSignature(VdoObject value)
    {
        var objectHash = HashBindings.ComputeObjectHash(value);
        Verify(value.Issuer, value.IssuerSignature, HashBindings.ObjectSignaturePreimage(objectHash));
    }

    private void VerifyEventSignature(VdoHistoryEvent value)
    {
        var signature = value.Signatures.SingleOrDefault(item =>
            item.KeyId == value.Actor.KeyId && item.Suite == value.Actor.Suite);
        if (signature is null)
        {
            throw new RegisterException(RegisterErrorCodes.InvalidSignature);
        }

        Verify(value.Actor, signature, HashBindings.EventSignaturePreimage(Base64Url.DecodeHash(value.EventHash)));
    }

    private void Verify(KeyReference key, Signature signature, ReadOnlySpan<byte> preimage)
    {
        if (signature.KeyId != key.KeyId || signature.Suite != key.Suite ||
            !_signatureVerifier.Verify(key, signature, preimage))
        {
            throw new RegisterException(RegisterErrorCodes.InvalidSignature);
        }
    }

    private bool TryGetIdempotentResult(string key, string requestHash, out CommitResult result)
    {
        if (!_idempotency.TryGetValue(key, out var stored))
        {
            result = null!;
            return false;
        }

        if (stored.RequestHash != requestHash)
        {
            throw new RegisterException(RegisterErrorCodes.IdempotencyConflict);
        }

        result = stored.Result;
        return true;
    }

    private StoredObject GetStoredObject(Guid objectId)
    {
        if (objectId == Guid.Empty || !_objects.TryGetValue(objectId, out var stored))
        {
            throw new RegisterException(RegisterErrorCodes.NotFound);
        }

        return stored;
    }

    private int ParseCursor(string? afterCursor)
    {
        if (afterCursor is null)
        {
            return 0;
        }

        if (!afterCursor.StartsWith("m:", StringComparison.Ordinal) ||
            !int.TryParse(afterCursor.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out var cursor) ||
            cursor < 1 || cursor > _replay.Count ||
            afterCursor != Cursor(cursor))
        {
            throw new RegisterException(RegisterErrorCodes.InvalidEvent);
        }

        return cursor;
    }

    private static void ValidateObjectAndEvent(VdoObject value, VdoHistoryEvent historyEvent)
    {
        VdoModelValidator.ValidateObject(value);
        VdoModelValidator.ValidateEvent(historyEvent);
        HashBindings.ValidateEventHash(historyEvent);
    }

    private static void ValidateEvent(VdoHistoryEvent value, string expectedPreviousHash)
    {
        VdoModelValidator.ValidateEvent(value);
        HashBindings.ValidateEventHash(value);
        _ = Base64Url.DecodeHash(expectedPreviousHash, RegisterErrorCodes.InvalidEvent);
    }

    private static void RequireIdempotencyKey(string value, string errorCode)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 256)
        {
            throw new RegisterException(errorCode);
        }
    }

    private static void ValidatePage(long afterSequence, int limit)
    {
        if (afterSequence < -1 || afterSequence > VdoConstants.MaxSafeInteger || limit is < 1 or > MaxPageSize)
        {
            throw new RegisterException(RegisterErrorCodes.InvalidEvent);
        }
    }

    private static void RequireExpectedTransferHead(TransferCommand command, VdoHead head)
    {
        if (head.EventHash != command.ExpectedPreviousHash)
        {
            throw Error(
                RegisterErrorCodes.ConflictingTransfer,
                command.Event.ObjectId,
                head,
                command.ExpectedPreviousHash);
        }
    }

    private void RequireRegister(RegisterReference register)
    {
        if (register.Track != "memory" || register.ProtocolVersion != ProtocolVersion || register.Network != Network)
        {
            throw new RegisterException(RegisterErrorCodes.PolicyDenied);
        }
    }

    private static RegisterException MapFormat(VdoFormatException exception, Guid? objectId) =>
        objectId.HasValue && objectId.Value != Guid.Empty
            ? Error(exception.ErrorCode, objectId.Value)
            : new RegisterException(exception.ErrorCode);

    private static RegisterException Error(string code, Guid objectId, VdoHead? head = null, string? expected = null)
    {
        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["object_id"] = objectId.ToString("D"),
        };
        if (head is not null)
        {
            details["actual_head_event_hash"] = head.EventHash;
            details["actual_head_sequence"] = head.Sequence.ToString(CultureInfo.InvariantCulture);
        }

        if (expected is not null)
        {
            details["expected_previous_hash"] = expected;
        }

        return new RegisterException(code, details);
    }

    private sealed class StoredObject
    {
        public StoredObject(VdoObject value, string objectHash)
        {
            Object = value;
            ObjectHash = objectHash;
        }

        public VdoObject Object { get; }

        public string ObjectHash { get; }

        public List<VdoHistoryEvent> Events { get; } = [];

        public List<VdoReceipt> Receipts { get; } = [];

        public VdoHead Head { get; set; } = null!;
    }

    private sealed record StoredIdempotency(string RequestHash, CommitResult Result);
}
