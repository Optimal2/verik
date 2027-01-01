// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Globalization;
using System.Text.Json;
using Hyperledger.Fabric.Protos;
using Vdo.Core;
using Vdo.Register.Abstractions;

namespace Vdo.Register.Fabric;

/// <summary>Register adapter for validated Fabric commits; no chain or network calls are made by its model validation.</summary>
public sealed class FabricRegister : IRegister
{
    public const int MaxPageSize = 1_000;
    public const string ProtocolVersion = FabricRegisterOptions.ProtocolVersion;

    private readonly IFabricGateway _gateway;
    private readonly ISignatureVerifier _signatureVerifier;
    private readonly IReceiptSigner _receiptSigner;
    private readonly FabricRegisterOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly Dictionary<string, VdoReceipt> _receiptCache = new(StringComparer.Ordinal);

    public FabricRegister(
        IFabricGateway gateway,
        ISignatureVerifier signatureVerifier,
        IReceiptSigner receiptSigner,
        FabricRegisterOptions options,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentNullException.ThrowIfNull(signatureVerifier);
        ArgumentNullException.ThrowIfNull(receiptSigner);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate(gateway);
        _gateway = gateway;
        _signatureVerifier = signatureVerifier;
        _receiptSigner = receiptSigner;
        _options = options;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string Network => _options.Network;

    public async Task<CommitResult> Issue(IssueCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        try
        {
            FabricValidation.IdempotencyKey(command.IdempotencyKey, RegisterErrorCodes.InvalidObject);
            string requestHash = RegisterRequestHash.Compute(command);
            FabricValidation.ObjectAndEvent(command.Object, command.Event);
            RequireRegister(command.Object.Register);
            _ = VdoHistory.Replay(command.Object, [command.Event]);
            FabricValidation.VerifyObject(command.Object, _signatureVerifier);
            FabricValidation.VerifyEvent(command.Event, _signatureVerifier);
            if (await TryIdempotent(command.IdempotencyKey, requestHash, command.Event, cancellationToken).ConfigureAwait(false) is { } repeated)
            {
                return repeated;
            }

            FabricSubmission submission = await _gateway.SubmitAsync(
                new FabricSubmissionRequest("Issue",
                    [Text(VdoJson.SerializeObject(command.Object)), Text(VdoJson.SerializeEvent(command.Event)), command.IdempotencyKey, requestHash],
                    command.Event.EventHash), cancellationToken).ConfigureAwait(false);
            return await CompleteSubmission(submission, command.Event, cancellationToken).ConfigureAwait(false);
        }
        catch (VdoFormatException exception)
        {
            throw FabricValidation.MapFormat(exception, command.Object?.ObjectId);
        }
        catch (FabricGatewayException exception)
        {
            throw await MapGatewayAsync(exception, command.Event, null, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<CommitResult> Transfer(TransferCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        try
        {
            FabricValidation.IdempotencyKey(command.IdempotencyKey, RegisterErrorCodes.InvalidEvent);
            string requestHash = RegisterRequestHash.Compute(command);
            FabricValidation.Event(command.Event, command.ExpectedPreviousHash);
            FabricValidation.VerifyEvent(command.Event, _signatureVerifier);
            if (await TryIdempotent(command.IdempotencyKey, requestHash, command.Event, cancellationToken).ConfigureAwait(false) is { } repeated)
            {
                return repeated;
            }

            await RequireWriteHead(command.Event, command.ExpectedPreviousHash, "transfer", cancellationToken).ConfigureAwait(false);
            FabricSubmission submission = await _gateway.SubmitAsync(
                new FabricSubmissionRequest("Transfer",
                    [Text(VdoJson.SerializeEvent(command.Event)), command.ExpectedPreviousHash, command.IdempotencyKey, requestHash],
                    command.Event.EventHash), cancellationToken).ConfigureAwait(false);
            return await CompleteSubmission(submission, command.Event, cancellationToken).ConfigureAwait(false);
        }
        catch (VdoFormatException exception)
        {
            throw FabricValidation.MapFormat(exception, command.Event?.ObjectId);
        }
        catch (FabricGatewayException exception)
        {
            throw await MapGatewayAsync(exception, command.Event, command.ExpectedPreviousHash, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<CommitResult> Revoke(RevokeCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        try
        {
            FabricValidation.IdempotencyKey(command.IdempotencyKey, RegisterErrorCodes.InvalidEvent);
            string requestHash = RegisterRequestHash.Compute(command);
            FabricValidation.Event(command.Event, command.ExpectedPreviousHash);
            FabricValidation.VerifyEvent(command.Event, _signatureVerifier);
            if (await TryIdempotent(command.IdempotencyKey, requestHash, command.Event, cancellationToken).ConfigureAwait(false) is { } repeated)
            {
                return repeated;
            }

            await RequireWriteHead(command.Event, command.ExpectedPreviousHash, "revoke", cancellationToken).ConfigureAwait(false);
            FabricSubmission submission = await _gateway.SubmitAsync(
                new FabricSubmissionRequest("Revoke",
                    [Text(VdoJson.SerializeEvent(command.Event)), command.ExpectedPreviousHash, command.IdempotencyKey, requestHash],
                    command.Event.EventHash), cancellationToken).ConfigureAwait(false);
            return await CompleteSubmission(submission, command.Event, cancellationToken).ConfigureAwait(false);
        }
        catch (VdoFormatException exception)
        {
            throw FabricValidation.MapFormat(exception, command.Event?.ObjectId);
        }
        catch (FabricGatewayException exception)
        {
            throw await MapGatewayAsync(exception, command.Event, command.ExpectedPreviousHash, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<ObjectRecord> GetObject(Guid objectId, CancellationToken cancellationToken = default)
    {
        JsonDocument document = await EvaluateJson("GetObject", [objectId.ToString("D")], cancellationToken).ConfigureAwait(false);
        using (document)
        {
            string objectHash = Required(document.RootElement, "object_hash").GetString()!;
            VdoObject value = VdoJson.DeserializeObject(Required(document.RootElement, "object").GetRawText());
            if (value.ObjectId != objectId || objectHash != Base64Url.Encode(HashBindings.ComputeObjectHash(value)))
            {
                throw new RegisterException(RegisterErrorCodes.Internal);
            }

            return new ObjectRecord(value, objectHash);
        }
    }

    public async Task<HistoryPage> GetHistory(Guid objectId, long afterSequence, int limit, CancellationToken cancellationToken = default)
    {
        FabricValidation.Page(afterSequence, limit);
        JsonDocument document = await EvaluateJson("GetHistory",
            [objectId.ToString("D"), afterSequence.ToString(CultureInfo.InvariantCulture), limit.ToString(CultureInfo.InvariantCulture)], cancellationToken).ConfigureAwait(false);
        using (document)
        {
            VdoHistoryEvent[] events = Required(document.RootElement, "events").EnumerateArray()
                .Select(item => VdoJson.DeserializeEvent(item.GetRawText())).ToArray();
            long? next = Required(document.RootElement, "next_after_sequence").ValueKind == JsonValueKind.Null
                ? null
                : Required(document.RootElement, "next_after_sequence").GetInt64();
            if (events.Any(item => item.ObjectId != objectId || item.Sequence <= afterSequence) ||
                events.Select(item => item.Sequence).Distinct().Count() != events.Length)
            {
                throw new RegisterException(RegisterErrorCodes.InvalidEvent);
            }

            return new HistoryPage(events, next);
        }
    }

    public async Task<HeadRecord> GetHead(Guid objectId, CancellationToken cancellationToken = default)
    {
        JsonDocument document = await EvaluateJson("GetHead", [objectId.ToString("D")], cancellationToken).ConfigureAwait(false);
        using (document)
        {
            JsonElement owner = Required(document.RootElement, "owner");
            string eventHash = Required(document.RootElement, "event_hash").GetString()!;
            long sequence = Required(document.RootElement, "sequence").GetInt64();
            VdoReceipt receipt = await GetReceipt(objectId, eventHash, cancellationToken).ConfigureAwait(false);
            if (receipt.Sequence != sequence)
            {
                throw new RegisterException(RegisterErrorCodes.Internal);
            }

            return new HeadRecord(sequence, eventHash, Required(document.RootElement, "state").GetString()!, ReadKey(owner), receipt.Status);
        }
    }

    public async Task<VdoReceipt> GetReceipt(Guid objectId, string eventHash, CancellationToken cancellationToken = default)
    {
        _ = Base64Url.DecodeHash(eventHash, RegisterErrorCodes.InvalidEvent);
        string cacheKey = objectId.ToString("D") + ":" + eventHash;
        lock (_receiptCache)
        {
            if (_receiptCache.TryGetValue(cacheKey, out VdoReceipt? cached))
            {
                return cached;
            }
        }

        JsonDocument document = await EvaluateJson("GetTransaction", [objectId.ToString("D"), eventHash], cancellationToken).ConfigureAwait(false);
        using (document)
        {
            VdoHistoryEvent historyEvent = VdoJson.DeserializeEvent(Required(document.RootElement, "event").GetRawText());
            string transactionId = Required(document.RootElement, "txid").GetString()!;
            FabricTransaction transaction = await RequireTransaction(transactionId, cancellationToken).ConfigureAwait(false);
            VdoReceipt receipt = FabricReceiptFactory.Create(_options, _receiptSigner, historyEvent, transaction, Now());
            lock (_receiptCache)
            {
                return _receiptCache.TryGetValue(cacheKey, out VdoReceipt? existing) ? existing : _receiptCache[cacheKey] = receipt;
            }
        }
    }

    public async Task<ReplayPage> Replay(string? afterCursor, int limit, CancellationToken cancellationToken = default)
    {
        FabricValidation.Page(-1, limit);
        JsonDocument document = await EvaluateJson("Replay", [afterCursor ?? string.Empty, limit.ToString(CultureInfo.InvariantCulture)], cancellationToken).ConfigureAwait(false);
        using (document)
        {
            ReplayEntry[] entries = Required(document.RootElement, "entries").EnumerateArray().Select(item =>
            {
                var value = VdoJson.DeserializeObject(Required(item, "object").GetRawText());
                var historyEvent = VdoJson.DeserializeEvent(Required(item, "event").GetRawText());
                return new ReplayEntry(Required(item, "cursor").GetString()!, value, historyEvent);
            }).ToArray();
            string? next = Required(document.RootElement, "next_cursor").ValueKind == JsonValueKind.Null
                ? null
                : Required(document.RootElement, "next_cursor").GetString();
            return new ReplayPage(entries, next);
        }
    }

    private async Task RequireWriteHead(VdoHistoryEvent historyEvent, string expectedPreviousHash, string operation, CancellationToken cancellationToken)
    {
        HeadRecord head = await GetHead(historyEvent.ObjectId, cancellationToken).ConfigureAwait(false);
        if (head.State == ObjectState.Revoked)
        {
            throw FabricValidation.Error(RegisterErrorCodes.Revoked, historyEvent.ObjectId, head);
        }
        if (head.EventHash != expectedPreviousHash)
        {
            string code = operation == "transfer" ? RegisterErrorCodes.ConflictingTransfer : RegisterErrorCodes.StaleHead;
            throw FabricValidation.Error(code, historyEvent.ObjectId, head, expectedPreviousHash);
        }
        if (historyEvent.Sequence != head.Sequence + 1 || historyEvent.PreviousHash != expectedPreviousHash || historyEvent.Operation != operation)
        {
            throw FabricValidation.Error(RegisterErrorCodes.InvalidEvent, historyEvent.ObjectId, head);
        }
        if (operation == "transfer" && historyEvent.Actor != head.Owner)
        {
            throw FabricValidation.Error(RegisterErrorCodes.WrongOwner, historyEvent.ObjectId, head);
        }
    }

    private async Task<CommitResult?> TryIdempotent(string key, string requestHash, VdoHistoryEvent historyEvent, CancellationToken cancellationToken)
    {
        try
        {
            JsonDocument document = await EvaluateJson("GetIdempotentResult", [key, requestHash], cancellationToken).ConfigureAwait(false);
            using (document)
            {
                string transactionId = Required(document.RootElement, "txid").GetString()!;
                return await CommittedResult(transactionId, historyEvent, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (RegisterException exception) when (exception.ErrorCode == RegisterErrorCodes.NotFound)
        {
            return null;
        }
    }

    private async Task<CommitResult> CompleteSubmission(FabricSubmission submission, VdoHistoryEvent historyEvent, CancellationToken cancellationToken)
    {
        if (submission.ValidationCode == TxValidationCode.MvccReadConflict || submission.ValidationCode == TxValidationCode.PhantomReadConflict)
        {
            throw await MapGatewayAsync(new FabricGatewayException(RegisterErrorCodes.ConflictingTransfer), historyEvent, historyEvent.PreviousHash, cancellationToken).ConfigureAwait(false);
        }
        if (submission.ValidationCode == TxValidationCode.EndorsementPolicyFailure)
        {
            throw new RegisterException(RegisterErrorCodes.PolicyDenied);
        }
        if (submission.ValidationCode != TxValidationCode.Valid)
        {
            throw new RegisterException(RegisterErrorCodes.NotFinal);
        }

        return await CommittedResult(submission.TransactionId, historyEvent, cancellationToken).ConfigureAwait(false);
    }

    private async Task<CommitResult> CommittedResult(string transactionId, VdoHistoryEvent historyEvent, CancellationToken cancellationToken)
    {
        FabricTransaction transaction = await RequireTransaction(transactionId, cancellationToken).ConfigureAwait(false);
        string cacheKey = historyEvent.ObjectId.ToString("D") + ":" + historyEvent.EventHash;
        lock (_receiptCache)
        {
            if (_receiptCache.TryGetValue(cacheKey, out VdoReceipt? cached))
            {
                return new CommitResult(cached.Status, historyEvent.EventHash, historyEvent.Sequence, cached);
            }
        }

        VdoReceipt receipt = FabricReceiptFactory.Create(_options, _receiptSigner, historyEvent, transaction, Now());
        lock (_receiptCache)
        {
            _receiptCache[cacheKey] = receipt;
        }
        return new CommitResult(FinalityStatus.Final, historyEvent.EventHash, historyEvent.Sequence, receipt);
    }

    private async Task<FabricTransaction> RequireTransaction(string transactionId, CancellationToken cancellationToken) =>
        await _gateway.GetTransactionAsync(transactionId, cancellationToken).ConfigureAwait(false)
        ?? throw new FabricGatewayException(RegisterErrorCodes.NotFinal);

    private async Task<JsonDocument> EvaluateJson(string transactionName, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        try
        {
            FabricEvaluation evaluation = await _gateway.EvaluateAsync(new FabricEvaluationRequest(transactionName, arguments), cancellationToken).ConfigureAwait(false);
            return JsonDocument.Parse(evaluation.Payload);
        }
        catch (FabricGatewayException exception)
        {
            string code = exception.ErrorCode is RegisterErrorCodes.NotFound or RegisterErrorCodes.PolicyDenied or
                RegisterErrorCodes.InvalidObject or RegisterErrorCodes.InvalidEvent or RegisterErrorCodes.InvalidSignature or
                RegisterErrorCodes.IdempotencyConflict or RegisterErrorCodes.AlreadyExists or RegisterErrorCodes.Revoked or
                RegisterErrorCodes.WrongOwner or RegisterErrorCodes.ConflictingTransfer or RegisterErrorCodes.StaleHead
                ? exception.ErrorCode
                : RegisterErrorCodes.RegisterUnavailable;
            throw new RegisterException(code);
        }
    }

    private async Task<RegisterException> MapGatewayAsync(FabricGatewayException exception, VdoHistoryEvent historyEvent, string? expected, CancellationToken cancellationToken)
    {
        string code = exception.ErrorCode switch
        {
            RegisterErrorCodes.ConflictingTransfer when historyEvent.Operation != "transfer" => RegisterErrorCodes.StaleHead,
            RegisterErrorCodes.RegisterUnavailable or RegisterErrorCodes.NotFound => RegisterErrorCodes.RegisterUnavailable,
            RegisterErrorCodes.PolicyDenied or RegisterErrorCodes.InvalidObject or RegisterErrorCodes.InvalidEvent or
            RegisterErrorCodes.InvalidSignature or RegisterErrorCodes.WrongOwner or RegisterErrorCodes.Revoked or
            RegisterErrorCodes.StaleHead or RegisterErrorCodes.ConflictingTransfer or RegisterErrorCodes.IdempotencyConflict or
            RegisterErrorCodes.AlreadyExists or RegisterErrorCodes.UnsupportedVersion or RegisterErrorCodes.UnsupportedAlgorithm => exception.ErrorCode,
            _ => RegisterErrorCodes.Internal,
        };
        if (code is RegisterErrorCodes.ConflictingTransfer or RegisterErrorCodes.StaleHead)
        {
            try
            {
                HeadRecord head = await GetHead(historyEvent.ObjectId, cancellationToken).ConfigureAwait(false);
                return FabricValidation.Error(code, historyEvent.ObjectId, head, expected);
            }
            catch (RegisterException)
            {
                // Keep the stable original code when a safe current-head observation is unavailable.
            }
        }
        return FabricValidation.Error(code, historyEvent.ObjectId, expected: expected);
    }

    private void RequireRegister(RegisterReference register)
    {
        if (register.Track != FabricRegisterOptions.Track || register.ProtocolVersion != ProtocolVersion || register.Network != Network)
        {
            throw new RegisterException(RegisterErrorCodes.PolicyDenied);
        }
    }

    private DateTimeOffset Now()
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        return new DateTimeOffset(now.Ticks - now.Ticks % TimeSpan.TicksPerMillisecond, TimeSpan.Zero);
    }

    private static KeyReference ReadKey(JsonElement value) => new(
        Required(value, "key_id").GetString()!, Required(value, "suite").GetString()!, Required(value, "public_key").GetString()!);

    private static JsonElement Required(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out JsonElement field)
            ? field
            : throw new RegisterException(RegisterErrorCodes.Internal);

    private static string Text(byte[] value) => System.Text.Encoding.UTF8.GetString(value);
}
