// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Globalization;
using ScooterCoinSim;
using Vdo.Core;
using Vdo.Register.Abstractions;

namespace Vdo.Register.ScooterCoin;

/// <summary>Client-validated register backed by single-use object outputs on a ScooterCoin-compatible chain.</summary>
public sealed class ScooterCoinRegister : IRegister, IDisposable
{
    public const int MaxPageSize = 1_000;
    public const string ProtocolVersion = ScooterCoinTransactions.TransferProtocol;

    private readonly IScooterCoinChain _chain;
    private readonly ISignatureVerifier _signatureVerifier;
    private readonly IReceiptSigner _receiptSigner;
    private readonly ScooterCoinChainOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<Guid, StoredObject> _objects = [];
    private readonly Dictionary<string, StoredIdempotency> _idempotency = new(StringComparer.Ordinal);
    private readonly List<StoredReplay> _replay = [];
    private ChainOutPoint _nextFundingOutPoint;

    public ScooterCoinRegister(
        IScooterCoinChain chain,
        ISignatureVerifier signatureVerifier,
        IReceiptSigner receiptSigner,
        ScooterCoinChainOptions options,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(chain);
        ArgumentNullException.ThrowIfNull(signatureVerifier);
        ArgumentNullException.ThrowIfNull(receiptSigner);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate(chain);
        _chain = chain;
        _signatureVerifier = signatureVerifier;
        _receiptSigner = receiptSigner;
        _options = options;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _nextFundingOutPoint = options.InitialFundingOutPoint;
    }

    public string Network => _chain.ChainId;

    public async Task<CommitResult> Issue(IssueCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        RequireIdempotencyKey(command.IdempotencyKey, RegisterErrorCodes.InvalidObject);
        try
        {
            string requestHash = RegisterRequestHash.Compute(command);
            VdoModelValidator.ValidateObject(command.Object);
            VdoModelValidator.ValidateEvent(command.Event);
            HashBindings.ValidateEventHash(command.Event);
            RequireRegister(command.Object.Register);
            string objectHash = Base64Url.Encode(HashBindings.ComputeObjectHash(command.Object));
            _ = VdoHistory.Replay(command.Object, [command.Event]);
            SignatureRules.VerifyHistory(command.Object, [command.Event], _signatureVerifier);

            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (TryGetIdempotentResult(command.IdempotencyKey, requestHash, out StoredIdempotency? repeated))
                {
                    return await CurrentResult(repeated, cancellationToken).ConfigureAwait(false);
                }

                if (_objects.ContainsKey(command.Object.ObjectId) ||
                    _objects.Values.Any(item => item.ObjectHash == objectHash) ||
                    _objects.Values.SelectMany(item => item.Events).Any(item => item.Event.EventHash == command.Event.EventHash))
                {
                    throw Error(RegisterErrorCodes.AlreadyExists, command.Object.ObjectId);
                }

                await RefreshAll(cancellationToken).ConfigureAwait(false);
                ChainUnspentOutput funding = await GetFunding(cancellationToken).ConfigureAwait(false);
                BuiltScooterCoinTransaction transaction = await ScooterCoinTransactions.CreateIssue(
                    _chain,
                    _nextFundingOutPoint,
                    funding,
                    command.Object.ObjectId,
                    command.Event.EventHash,
                    command.Event.Recipient!,
                    _options.FundingScript,
                    cancellationToken).ConfigureAwait(false);
                var stored = new StoredObject(command.Object, objectHash);
                CommitResult result = await Submit(
                    stored,
                    command.Event,
                    transaction,
                    command.IdempotencyKey,
                    requestHash,
                    RegisterErrorCodes.AlreadyExists,
                    cancellationToken).ConfigureAwait(false);
                _objects.Add(command.Object.ObjectId, stored);
                return result;
            }
            finally
            {
                _ = _gate.Release();
            }
        }
        catch (VdoFormatException exception)
        {
            throw MapFormat(exception, command.Object?.ObjectId);
        }
    }

    public async Task<CommitResult> Transfer(TransferCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        RequireIdempotencyKey(command.IdempotencyKey, RegisterErrorCodes.InvalidEvent);
        try
        {
            string requestHash = RegisterRequestHash.Compute(command);
            ValidateEvent(command.Event, command.ExpectedPreviousHash);
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (TryGetIdempotentResult(command.IdempotencyKey, requestHash, out StoredIdempotency? repeated))
                {
                    return await CurrentResult(repeated, cancellationToken).ConfigureAwait(false);
                }

                StoredObject stored = GetStoredObject(command.Event.ObjectId);
                await RefreshObject(stored, cancellationToken).ConfigureAwait(false);
                VdoHead head = RequireHead(stored);
                if (head.State == ObjectState.Revoked)
                {
                    throw Error(RegisterErrorCodes.Revoked, stored.Object.ObjectId, head);
                }

                if (head.EventHash != command.ExpectedPreviousHash)
                {
                    throw Error(
                        RegisterErrorCodes.ConflictingTransfer,
                        stored.Object.ObjectId,
                        head,
                        command.ExpectedPreviousHash);
                }

                if (command.Event.Sequence != head.Sequence + 1 ||
                    command.Event.PreviousHash != command.ExpectedPreviousHash ||
                    command.Event.Operation != "transfer")
                {
                    throw Error(RegisterErrorCodes.InvalidEvent, stored.Object.ObjectId, head);
                }

                SignatureRules.VerifyEvent(command.Event, _signatureVerifier);
                if (command.Event.Actor != head.Owner)
                {
                    throw Error(RegisterErrorCodes.WrongOwner, stored.Object.ObjectId, head);
                }

                _ = VdoHistory.Replay(stored.Object, [.. CanonicalEvents(stored), command.Event]);
                return await SubmitNext(
                    stored,
                    command.Event,
                    command.IdempotencyKey,
                    requestHash,
                    RegisterErrorCodes.ConflictingTransfer,
                    cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _ = _gate.Release();
            }
        }
        catch (VdoFormatException exception)
        {
            throw MapFormat(exception, command.Event?.ObjectId);
        }
    }

    public async Task<CommitResult> Revoke(RevokeCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        RequireIdempotencyKey(command.IdempotencyKey, RegisterErrorCodes.InvalidEvent);
        try
        {
            string requestHash = RegisterRequestHash.Compute(command);
            ValidateEvent(command.Event, command.ExpectedPreviousHash);
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (TryGetIdempotentResult(command.IdempotencyKey, requestHash, out StoredIdempotency? repeated))
                {
                    return await CurrentResult(repeated, cancellationToken).ConfigureAwait(false);
                }

                StoredObject stored = GetStoredObject(command.Event.ObjectId);
                await RefreshObject(stored, cancellationToken).ConfigureAwait(false);
                VdoHead head = RequireHead(stored);
                if (head.State == ObjectState.Revoked)
                {
                    throw Error(RegisterErrorCodes.Revoked, stored.Object.ObjectId, head);
                }

                if (head.EventHash != command.ExpectedPreviousHash)
                {
                    throw Error(RegisterErrorCodes.StaleHead, stored.Object.ObjectId, head);
                }

                if (command.Event.Sequence != head.Sequence + 1 ||
                    command.Event.PreviousHash != command.ExpectedPreviousHash ||
                    command.Event.Operation != "revoke" ||
                    command.Event.Actor != stored.Object.Issuer ||
                    command.Event.Recipient is not null ||
                    command.Event.Reason is null)
                {
                    throw Error(RegisterErrorCodes.InvalidEvent, stored.Object.ObjectId, head);
                }

                SignatureRules.VerifyEvent(command.Event, _signatureVerifier);
                _ = VdoHistory.Replay(stored.Object, [.. CanonicalEvents(stored), command.Event]);
                return await SubmitNext(
                    stored,
                    command.Event,
                    command.IdempotencyKey,
                    requestHash,
                    RegisterErrorCodes.StaleHead,
                    cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _ = _gate.Release();
            }
        }
        catch (VdoFormatException exception)
        {
            throw MapFormat(exception, command.Event?.ObjectId);
        }
    }

    public async Task<ObjectRecord> GetObject(Guid objectId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            StoredObject stored = GetStoredObject(objectId);
            return new ObjectRecord(stored.Object, stored.ObjectHash);
        }
        finally
        {
            _ = _gate.Release();
        }
    }

    public async Task<HistoryPage> GetHistory(
        Guid objectId,
        long afterSequence,
        int limit,
        CancellationToken cancellationToken = default)
    {
        ValidatePage(afterSequence, limit);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            StoredObject stored = GetStoredObject(objectId);
            await RefreshObject(stored, cancellationToken).ConfigureAwait(false);
            VdoHistoryEvent[] events = CanonicalEvents(stored)
                .Where(item => item.Sequence > afterSequence)
                .Take(limit)
                .ToArray();
            long canonicalHead = stored.CanonicalCount - 1L;
            long? next = events.Length > 0 && afterSequence + events.Length < canonicalHead
                ? events[^1].Sequence
                : null;
            return new HistoryPage(events, next);
        }
        finally
        {
            _ = _gate.Release();
        }
    }

    public async Task<HeadRecord> GetHead(Guid objectId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            StoredObject stored = GetStoredObject(objectId);
            await RefreshObject(stored, cancellationToken).ConfigureAwait(false);
            VdoHead head = RequireHead(stored);
            StoredEvent headEvent = stored.Events[stored.CanonicalCount - 1];
            if (headEvent.Receipt.Status == FinalityStatus.Final &&
                await _chain.GetUnspentOutput(headEvent.ObjectOutPoint, cancellationToken).ConfigureAwait(false) is null)
            {
                throw Error(RegisterErrorCodes.NotFinal, objectId, head);
            }

            return new HeadRecord(head.Sequence, head.EventHash, head.State, head.Owner, headEvent.Receipt.Status);
        }
        finally
        {
            _ = _gate.Release();
        }
    }

    public async Task<VdoReceipt> GetReceipt(
        Guid objectId,
        string eventHash,
        CancellationToken cancellationToken = default)
    {
        try
        {
            _ = Base64Url.DecodeHash(eventHash, RegisterErrorCodes.InvalidEvent);
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                StoredObject stored = GetStoredObject(objectId);
                await RefreshObject(stored, cancellationToken).ConfigureAwait(false);
                StoredEvent? storedEvent = stored.Events.SingleOrDefault(item => item.Event.EventHash == eventHash);
                return storedEvent?.Receipt ?? throw Error(RegisterErrorCodes.NotFound, objectId);
            }
            finally
            {
                _ = _gate.Release();
            }
        }
        catch (VdoFormatException exception)
        {
            throw MapFormat(exception, objectId);
        }
    }

    public async Task<ReplayPage> Replay(
        string? afterCursor,
        int limit,
        CancellationToken cancellationToken = default)
    {
        ValidatePage(-1, limit);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await RefreshAll(cancellationToken).ConfigureAwait(false);
            int start = ParseCursor(afterCursor);
            StoredReplay[] visible = _replay.Where(IsCanonical).ToArray();
            StoredReplay[] entries = visible.Where(item => item.Position > start).Take(limit).ToArray();
            string? next = entries.Length > 0 && entries[^1].Position < visible[^1].Position
                ? Cursor(entries[^1].Position)
                : null;
            return new ReplayPage(
                entries.Select(item => new ReplayEntry(
                    Cursor(item.Position),
                    _objects[item.ObjectId].Object,
                    _objects[item.ObjectId].Events.Single(candidate => candidate.Event.EventHash == item.EventHash).Event)).ToArray(),
                next);
        }
        finally
        {
            _ = _gate.Release();
        }
    }

    public async Task<ScooterCoinRegisterBackup> CreateBackup(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await RefreshAll(cancellationToken).ConfigureAwait(false);
            return new ScooterCoinRegisterBackup(
                ScooterCoinRegisterBackup.CurrentFormat,
                _nextFundingOutPoint,
                _objects.Values.Select(item => new ScooterCoinObjectBackup(
                    item.Object,
                    item.Events.Select(candidate => candidate.Event).ToArray(),
                    item.Events.Select(candidate => candidate.TransactionId).ToArray())).ToArray(),
                _idempotency.Select(item => new ScooterCoinIdempotencyBackup(
                    item.Key,
                    item.Value.RequestHash,
                    item.Value.ObjectId,
                    item.Value.EventHash)).ToArray(),
                _replay.Select(item => new ScooterCoinReplayBackup(item.ObjectId, item.EventHash)).ToArray());
        }
        finally
        {
            _ = _gate.Release();
        }
    }

    public static async Task<ScooterCoinRegister> Restore(
        ScooterCoinRegisterBackup backup,
        IScooterCoinChain chain,
        ISignatureVerifier signatureVerifier,
        IReceiptSigner receiptSigner,
        ScooterCoinChainOptions options,
        TimeProvider? timeProvider = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backup);
        if (backup.Format != ScooterCoinRegisterBackup.CurrentFormat)
        {
            throw new RegisterException(RegisterErrorCodes.UnsupportedVersion);
        }

        var restored = new ScooterCoinRegister(chain, signatureVerifier, receiptSigner, options, timeProvider);
        try
        {
            foreach (ScooterCoinObjectBackup objectBackup in backup.Objects)
            {
                VdoObject value = objectBackup.Object;
                restored.RequireRegister(value.Register);
                if (objectBackup.Events.Count == 0 || objectBackup.Events.Count != objectBackup.TransactionIds.Count ||
                    restored._objects.ContainsKey(value.ObjectId))
                {
                    throw new RegisterException(RegisterErrorCodes.InvalidEvent);
                }

                SignatureRules.VerifyHistory(value, objectBackup.Events, signatureVerifier);
                var stored = new StoredObject(value, Base64Url.Encode(HashBindings.ComputeObjectHash(value)));
                ChainOutPoint? previousOutput = null;
                for (int index = 0; index < objectBackup.Events.Count; index++)
                {
                    VdoHistoryEvent historyEvent = objectBackup.Events[index];
                    string transactionId = objectBackup.TransactionIds[index];
                    ChainTransactionObservation observation = await chain.GetTransaction(transactionId, cancellationToken).ConfigureAwait(false)
                        ?? throw new RegisterException(RegisterErrorCodes.InvalidEvent);
                    Transaction transaction = Transaction.FromCanonicalBytes(observation.RawTransaction.ToArray());
                    KeyReference recipient = VdoHistory.Replay(
                        value,
                        objectBackup.Events.Take(index + 1).ToArray()).Owner;
                    if (transaction.TxId != transactionId ||
                        !ScooterCoinTransactions.HasExpectedObjectScript(
                            transaction.Outputs[ScooterCoinTransactions.ObjectOutputIndex],
                            value.ObjectId,
                            historyEvent.EventHash,
                            recipient) ||
                        previousOutput is not null && !transaction.Inputs.Any(input =>
                            input.OutPoint.TransactionId == previousOutput.TransactionId &&
                            input.OutPoint.OutputIndex == previousOutput.OutputIndex))
                    {
                        throw new RegisterException(RegisterErrorCodes.InvalidEvent);
                    }

                    var storedEvent = new StoredEvent(
                        historyEvent,
                        transactionId,
                        transaction.ToCanonicalBytes(),
                        new ChainOutPoint(transactionId, ScooterCoinTransactions.ObjectOutputIndex));
                    storedEvent.Receipt = await ReceiptFactory.Create(
                        chain,
                        receiptSigner,
                        options,
                        value.ObjectId,
                        historyEvent,
                        "authoritative",
                        ProtocolVersion,
                        transactionId,
                        storedEvent.RawTransaction,
                        ScooterCoinTransactions.ObjectOutputIndex,
                        observation,
                        restored.Now(),
                        cancellationToken).ConfigureAwait(false);
                    stored.Events.Add(storedEvent);
                    previousOutput = storedEvent.ObjectOutPoint;
                }

                stored.CanonicalCount = stored.Events.Count(item => item.Receipt.Status != FinalityStatus.Reorged);
                restored._objects.Add(value.ObjectId, stored);
            }

            foreach (ScooterCoinIdempotencyBackup item in backup.Idempotency)
            {
                RequireIdempotencyKey(item.Key, RegisterErrorCodes.InvalidEvent);
                _ = Base64Url.DecodeHash(item.RequestHash);
                StoredObject stored = restored.GetStoredObject(item.ObjectId);
                if (!stored.Events.Any(candidate => candidate.Event.EventHash == item.EventHash) ||
                    !restored._idempotency.TryAdd(item.Key, new StoredIdempotency(item.RequestHash, item.ObjectId, item.EventHash)))
                {
                    throw new RegisterException(RegisterErrorCodes.InvalidEvent);
                }
            }

            var expectedReplay = restored._objects.Values
                .SelectMany(item => item.Events.Select(candidate => new ScooterCoinReplayBackup(item.Object.ObjectId, candidate.Event.EventHash)))
                .ToArray();
            if (backup.Replay.Count != expectedReplay.Length || backup.Replay.Distinct().Count() != expectedReplay.Length ||
                expectedReplay.Any(item => !backup.Replay.Contains(item)))
            {
                throw new RegisterException(RegisterErrorCodes.InvalidEvent);
            }

            foreach (ScooterCoinReplayBackup item in backup.Replay)
            {
                restored._replay.Add(new StoredReplay(restored._replay.Count + 1, item.ObjectId, item.EventHash));
            }

            restored._nextFundingOutPoint = backup.NextFundingOutPoint;
            await restored.RefreshAll(cancellationToken).ConfigureAwait(false);
            return restored;
        }
        catch (VdoFormatException exception)
        {
            throw new RegisterException(exception.ErrorCode);
        }
    }

    public void Dispose() => _gate.Dispose();

    private async Task<CommitResult> SubmitNext(
        StoredObject stored,
        VdoHistoryEvent historyEvent,
        string idempotencyKey,
        string requestHash,
        string conflictError,
        CancellationToken cancellationToken)
    {
        StoredEvent previous = stored.Events[stored.CanonicalCount - 1];
        ChainUnspentOutput objectOutput = await _chain.GetUnspentOutput(previous.ObjectOutPoint, cancellationToken).ConfigureAwait(false)
            ?? throw Error(conflictError, stored.Object.ObjectId, RequireHead(stored), historyEvent.PreviousHash);
        if (objectOutput.Value != ScooterCoinTransactions.ObjectOutputValue)
        {
            throw new RegisterException(RegisterErrorCodes.InvalidEvent);
        }

        ChainUnspentOutput funding = await GetFunding(cancellationToken).ConfigureAwait(false);
        KeyReference recipient = historyEvent.Recipient ?? RequireHead(stored).Owner;
        BuiltScooterCoinTransaction transaction = await ScooterCoinTransactions.CreateNext(
            _chain,
            previous.ObjectOutPoint,
            _nextFundingOutPoint,
            funding,
            historyEvent.ObjectId,
            historyEvent.EventHash,
            recipient,
            _options.FundingScript,
            cancellationToken).ConfigureAwait(false);
        return await Submit(
            stored,
            historyEvent,
            transaction,
            idempotencyKey,
            requestHash,
            conflictError,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<CommitResult> Submit(
        StoredObject stored,
        VdoHistoryEvent historyEvent,
        BuiltScooterCoinTransaction transaction,
        string idempotencyKey,
        string requestHash,
        string conflictError,
        CancellationToken cancellationToken)
    {
        ChainSubmissionResult submission = await _chain.SubmitTransaction(transaction.RawTransaction, cancellationToken).ConfigureAwait(false);
        if (submission.Status == ChainSubmissionStatus.Conflicting)
        {
            VdoHead? head = stored.CanonicalCount > 0 ? RequireHead(stored) : null;
            throw Error(conflictError, stored.Object.ObjectId, head, historyEvent.PreviousHash);
        }

        if (submission.Status == ChainSubmissionStatus.Invalid)
        {
            throw new RegisterException(RegisterErrorCodes.InvalidEvent);
        }

        ChainTransactionObservation observation = await _chain.GetTransaction(transaction.TransactionId, cancellationToken).ConfigureAwait(false)
            ?? throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
        var storedEvent = new StoredEvent(
            historyEvent,
            transaction.TransactionId,
            transaction.RawTransaction,
            new ChainOutPoint(transaction.TransactionId, transaction.OutputIndex));
        storedEvent.Receipt = await ReceiptFactory.Create(
            _chain,
            _receiptSigner,
            _options,
            stored.Object.ObjectId,
            historyEvent,
            "authoritative",
            ProtocolVersion,
            transaction.TransactionId,
            storedEvent.RawTransaction,
            transaction.OutputIndex,
            observation,
            Now(),
            cancellationToken).ConfigureAwait(false);
        stored.Events.Add(storedEvent);
        stored.CanonicalCount = stored.Events.Count;
        _ = VdoHistory.Replay(stored.Object, CanonicalEvents(stored));
        _idempotency.Add(idempotencyKey, new StoredIdempotency(requestHash, stored.Object.ObjectId, historyEvent.EventHash));
        _replay.Add(new StoredReplay(_replay.Count + 1, stored.Object.ObjectId, historyEvent.EventHash));
        _nextFundingOutPoint = new ChainOutPoint(transaction.TransactionId, transaction.FundingChangeIndex);
        return new CommitResult(storedEvent.Receipt.Status, historyEvent.EventHash, historyEvent.Sequence, storedEvent.Receipt);
    }

    private async Task<CommitResult> CurrentResult(StoredIdempotency idempotency, CancellationToken cancellationToken)
    {
        StoredObject stored = GetStoredObject(idempotency.ObjectId);
        await RefreshObject(stored, cancellationToken).ConfigureAwait(false);
        StoredEvent storedEvent = stored.Events.Single(item => item.Event.EventHash == idempotency.EventHash);
        return new CommitResult(
            storedEvent.Receipt.Status,
            storedEvent.Event.EventHash,
            storedEvent.Event.Sequence,
            storedEvent.Receipt);
    }

    private async Task RefreshAll(CancellationToken cancellationToken)
    {
        foreach (StoredObject stored in _objects.Values)
        {
            await RefreshObject(stored, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task RefreshObject(StoredObject stored, CancellationToken cancellationToken)
    {
        foreach (StoredEvent storedEvent in stored.Events)
        {
            ChainTransactionObservation observation = await _chain.GetTransaction(storedEvent.TransactionId, cancellationToken).ConfigureAwait(false)
                ?? new ChainTransactionObservation(
                    storedEvent.TransactionId,
                    storedEvent.RawTransaction,
                    ChainTransactionStatus.Unknown,
                    0,
                    null,
                    null);
            VdoReceipt candidate = await ReceiptFactory.Create(
                _chain,
                _receiptSigner,
                _options,
                stored.Object.ObjectId,
                storedEvent.Event,
                "authoritative",
                ProtocolVersion,
                storedEvent.TransactionId,
                storedEvent.RawTransaction,
                storedEvent.ObjectOutPoint.OutputIndex,
                observation,
                storedEvent.Receipt.ObservedAt,
                cancellationToken).ConfigureAwait(false);
            if (!ReceiptEquals(storedEvent.Receipt, candidate))
            {
                storedEvent.Receipt = await ReceiptFactory.Create(
                    _chain,
                    _receiptSigner,
                    _options,
                    stored.Object.ObjectId,
                    storedEvent.Event,
                    "authoritative",
                    ProtocolVersion,
                    storedEvent.TransactionId,
                    storedEvent.RawTransaction,
                    storedEvent.ObjectOutPoint.OutputIndex,
                    observation,
                    Now(),
                    cancellationToken).ConfigureAwait(false);
            }
        }

        int canonicalCount = 0;
        foreach (StoredEvent storedEvent in stored.Events)
        {
            if (storedEvent.Receipt.Status == FinalityStatus.Reorged)
            {
                break;
            }

            canonicalCount++;
        }

        stored.CanonicalCount = canonicalCount;
    }

    private async Task<ChainUnspentOutput> GetFunding(CancellationToken cancellationToken) =>
        await _chain.GetUnspentOutput(_nextFundingOutPoint, cancellationToken).ConfigureAwait(false)
        ?? throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);

    private bool IsCanonical(StoredReplay replay)
    {
        StoredObject stored = _objects[replay.ObjectId];
        int index = stored.Events.FindIndex(item => item.Event.EventHash == replay.EventHash);
        return index >= 0 && index < stored.CanonicalCount;
    }

    private static VdoHistoryEvent[] CanonicalEvents(StoredObject stored) =>
        stored.Events.Take(stored.CanonicalCount).Select(item => item.Event).ToArray();

    private static VdoHead RequireHead(StoredObject stored)
    {
        if (stored.CanonicalCount == 0)
        {
            throw Error(RegisterErrorCodes.NotFinal, stored.Object.ObjectId);
        }

        return VdoHistory.Replay(stored.Object, CanonicalEvents(stored));
    }

    private static bool ReceiptEquals(VdoReceipt first, VdoReceipt second) =>
        VdoJson.SerializeReceipt(first).AsSpan().SequenceEqual(VdoJson.SerializeReceipt(second));

    private static string Cursor(int position) => "sc:" + position.ToString(CultureInfo.InvariantCulture);

    private int ParseCursor(string? afterCursor)
    {
        if (afterCursor is null)
        {
            return 0;
        }

        if (!afterCursor.StartsWith("sc:", StringComparison.Ordinal) ||
            !int.TryParse(afterCursor.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out int cursor) ||
            cursor < 1 || cursor > _replay.Count || afterCursor != Cursor(cursor))
        {
            throw new RegisterException(RegisterErrorCodes.InvalidEvent);
        }

        return cursor;
    }

    private bool TryGetIdempotentResult(string key, string requestHash, out StoredIdempotency stored)
    {
        if (!_idempotency.TryGetValue(key, out stored!))
        {
            return false;
        }

        if (stored.RequestHash != requestHash)
        {
            throw new RegisterException(RegisterErrorCodes.IdempotencyConflict);
        }

        return true;
    }

    private StoredObject GetStoredObject(Guid objectId)
    {
        if (objectId == Guid.Empty || !_objects.TryGetValue(objectId, out StoredObject? stored))
        {
            throw new RegisterException(RegisterErrorCodes.NotFound);
        }

        return stored;
    }

    private void RequireRegister(RegisterReference register)
    {
        if (register.Track != ScooterCoinTransactions.Track ||
            register.ProtocolVersion != ProtocolVersion ||
            register.Network != Network)
        {
            throw new RegisterException(RegisterErrorCodes.PolicyDenied);
        }
    }

    private DateTimeOffset Now()
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        return new DateTimeOffset(now.Ticks - now.Ticks % TimeSpan.TicksPerMillisecond, TimeSpan.Zero);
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
        internal StoredObject(VdoObject value, string objectHash)
        {
            Object = value;
            ObjectHash = objectHash;
        }

        internal VdoObject Object { get; }

        internal string ObjectHash { get; }

        internal List<StoredEvent> Events { get; } = [];

        internal int CanonicalCount { get; set; }
    }

    private sealed class StoredEvent
    {
        internal StoredEvent(VdoHistoryEvent historyEvent, string transactionId, byte[] rawTransaction, ChainOutPoint objectOutPoint)
        {
            Event = historyEvent;
            TransactionId = transactionId;
            RawTransaction = rawTransaction;
            ObjectOutPoint = objectOutPoint;
            Receipt = null!;
        }

        internal VdoHistoryEvent Event { get; }

        internal string TransactionId { get; }

        internal byte[] RawTransaction { get; }

        internal ChainOutPoint ObjectOutPoint { get; }

        internal VdoReceipt Receipt { get; set; }
    }

    private sealed record StoredIdempotency(string RequestHash, Guid ObjectId, string EventHash);

    private sealed record StoredReplay(int Position, Guid ObjectId, string EventHash);
}
