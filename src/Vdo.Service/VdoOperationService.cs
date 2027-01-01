// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Globalization;
using Vdo.Core;
using Vdo.Crypto;
using Vdo.Register.Abstractions;
using Vdo.Register.PostgreSql;
using Vdo.Register.ScooterCoin;

namespace Vdo.Service;

internal sealed partial class VdoOperationService(
    IRegister register,
    RegisterAdapterDescriptor adapter,
    VdoTrustArchive trustArchive,
    VdoTrustedVerifier trustedVerifier,
    VdoVerifier verifier,
    ServiceKeyMaterial keyMaterial,
    TimeProvider timeProvider,
    ILogger<VdoOperationService> logger,
    IPostgreSqlAnchorReceiptSource? anchorReceiptSource = null)
{
    internal async Task<CommitResult> IssueAsync(IssueRequest request, string idempotencyKey, CancellationToken cancellationToken)
    {
        VdoModelValidator.ValidateObject(request.Object);
        VdoModelValidator.ValidateEvent(request.Event);
        HashBindings.ValidateEventHash(request.Event);
        RequireRegisterBinding(request.Object.Register);
        _ = VdoHistory.Replay(request.Object, [request.Event]);
        VerifyObject(request.Object);
        VerifyEvent(request.Event, request.Object.Register.Network);
        var command = new IssueCommand(request.Object, request.Event, idempotencyKey);
        var result = await register.Issue(command, cancellationToken);
        LogWrite("issue", request.Object.ObjectId, result.Status);
        return result;
    }

    internal async Task<CommitResult> TransferAsync(
        Guid objectId,
        ChangeRequest request,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        await ValidateChangeAsync(objectId, request, "transfer", cancellationToken);
        var command = new TransferCommand(request.Event, request.ExpectedPreviousHash, idempotencyKey);
        var result = await register.Transfer(command, cancellationToken);
        LogWrite("transfer", objectId, result.Status);
        return result;
    }

    internal async Task<CommitResult> RevokeAsync(
        Guid objectId,
        ChangeRequest request,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        await ValidateChangeAsync(objectId, request, "revoke", cancellationToken);
        var command = new RevokeCommand(request.Event, request.ExpectedPreviousHash, idempotencyKey);
        var result = await register.Revoke(command, cancellationToken);
        LogWrite("revoke", objectId, result.Status);
        return result;
    }

    internal async Task<byte[]> ExportProofAsync(Guid objectId, CancellationToken cancellationToken)
    {
        var objectRecord = await register.GetObject(objectId, cancellationToken);
        var headRecord = await register.GetHead(objectId, cancellationToken);
        if (headRecord.ReceiptStatus != FinalityStatus.Final)
        {
            throw NotFinal(headRecord.ReceiptStatus);
        }

        var history = await ReadCompleteHistoryAsync(objectId, cancellationToken);
        var replayedHead = VdoHistory.Replay(objectRecord.Object, history);
        if (replayedHead.Sequence != headRecord.Sequence || replayedHead.EventHash != headRecord.EventHash ||
            replayedHead.State != headRecord.State || replayedHead.Owner != headRecord.Owner)
        {
            throw new VdoFormatException(VdoErrorCodes.InvalidEvent, "The register head does not match its complete history.");
        }

        var registerReference = objectRecord.Object.Register;
        IReadOnlyList<VdoHistoryEvent> receiptEvents = registerReference.Track == "scootercoin" ? history : [history[^1]];
        var receipts = new List<VdoReceipt>(receiptEvents.Count);
        foreach (var historyEvent in receiptEvents)
        {
            receipts.Add(await ReadExportReceiptAsync(objectId, historyEvent, registerReference, cancellationToken));
        }

        if (registerReference.Track == "postgresql" && anchorReceiptSource is not null)
        {
            var anchors = await anchorReceiptSource.GetFinalReceiptsAsync(objectId, cancellationToken);
            var anchorCapacity = VdoConstants.MaxReceipts - receipts.Count;
            foreach (var receipt in anchors.OrderByDescending(item => item.Sequence).Take(anchorCapacity).OrderBy(item => item.Sequence))
            {
                if (receipt.Sequence < 0 || receipt.Sequence >= history.Count ||
                    receipt.EventHash != history[checked((int)receipt.Sequence)].EventHash ||
                    receipt.ObjectId != objectId || receipt.Role != "anchor" || receipt.Status != FinalityStatus.Final ||
                    receipt.ProtocolVersion != ScooterCoinBatchAnchor.PostgreSqlReceiptProtocol)
                {
                    throw new VdoFormatException(VdoErrorCodes.InvalidObject, "An exported SQL batch anchor is not bound to the embedded history.");
                }

                HashBindings.ValidateReceiptHash(receipt);
                RequireVerification(trustedVerifier.VerifyReceipt(receipt, trustArchive));
                receipts.Add(receipt);
            }
        }

        var exportedAt = Milliseconds(timeProvider.GetUtcNow());
        var unsigned = new VdoProof(
            VdoConstants.ProofFormat,
            Guid.NewGuid(),
            exportedAt,
            objectRecord.Object,
            history,
            replayedHead,
            receipts,
            keyMaterial.Exporter.Reference,
            Base64Url.Encode(new byte[32]),
            new Signature(
                keyMaterial.Exporter.Reference.Suite,
                keyMaterial.Exporter.Reference.KeyId,
                Base64Url.Encode(new byte[64])));
        var withHash = unsigned with { ProofHash = Base64Url.Encode(HashBindings.ComputeProofHash(unsigned)) };
        var signer = new VdoSigner();
        var proof = withHash with { ProofSignature = signer.SignProof(withHash, keyMaterial.Exporter.PrivateKey) };
        _ = VdoProofValidator.ValidateStructureAndHashes(proof);
        RequireVerification(VdoProofCrypto.Verify(proof, trustArchive));
        LogExport(objectId, proof.Head.Sequence);
        return VdoJson.SerializeProof(proof, indented: true);
    }

    private async Task ValidateChangeAsync(
        Guid objectId,
        ChangeRequest request,
        string operation,
        CancellationToken cancellationToken)
    {
        VdoModelValidator.ValidateEvent(request.Event);
        HashBindings.ValidateEventHash(request.Event);
        _ = Base64Url.DecodeHash(request.ExpectedPreviousHash, VdoErrorCodes.InvalidEvent);
        if (request.Event.ObjectId != objectId || request.Event.Operation != operation ||
            request.Event.PreviousHash != request.ExpectedPreviousHash)
        {
            throw new VdoFormatException(VdoErrorCodes.InvalidEvent, "The route, operation, event and expected head do not match.");
        }

        var objectRecord = await register.GetObject(objectId, cancellationToken);
        var objectHash = Base64Url.Encode(HashBindings.ComputeObjectHash(objectRecord.Object));
        if (request.Event.ObjectHash != objectHash)
        {
            throw new VdoFormatException(VdoErrorCodes.InvalidEvent, "The event is not bound to the stored object hash.");
        }

        VerifyEvent(request.Event, objectRecord.Object.Register.Network);
    }

    private async Task<VdoReceipt> ReadExportReceiptAsync(
        Guid objectId,
        VdoHistoryEvent historyEvent,
        RegisterReference registerReference,
        CancellationToken cancellationToken)
    {
        var receipt = await register.GetReceipt(objectId, historyEvent.EventHash, cancellationToken);
        if (receipt.Status != FinalityStatus.Final || receipt.Role != "authoritative")
        {
            throw NotFinal(receipt.Status);
        }

        if (receipt.Track != registerReference.Track || receipt.Network != registerReference.Network ||
            receipt.ProtocolVersion != registerReference.ProtocolVersion || receipt.ObjectId != objectId ||
            receipt.Sequence != historyEvent.Sequence || receipt.EventHash != historyEvent.EventHash)
        {
            throw new VdoFormatException(VdoErrorCodes.InvalidObject, "The final receipt is not bound to its exported event and register.");
        }

        HashBindings.ValidateReceiptHash(receipt);
        RequireVerification(trustedVerifier.VerifyReceipt(receipt, trustArchive));
        return receipt;
    }

    private async Task<IReadOnlyList<VdoHistoryEvent>> ReadCompleteHistoryAsync(Guid objectId, CancellationToken cancellationToken)
    {
        const int pageSize = 1000;
        var events = new List<VdoHistoryEvent>();
        long after = -1;
        while (true)
        {
            var page = await register.GetHistory(objectId, after, pageSize, cancellationToken);
            events.AddRange(page.Events);
            if (page.NextAfterSequence is null)
            {
                return events;
            }

            if (page.NextAfterSequence <= after || events.Count > VdoConstants.MaxHistoryLength)
            {
                throw new VdoFormatException(VdoErrorCodes.InvalidEvent, "History pagination is not strictly advancing within the format limit.");
            }

            after = page.NextAfterSequence.Value;
        }
    }

    private void RequireRegisterBinding(RegisterReference reference)
    {
        if (reference.Track != adapter.Track || reference.Network != adapter.Network || reference.ProtocolVersion != adapter.ProtocolVersion)
        {
            throw new VdoFormatException(VdoErrorCodes.InvalidObject, "The object register does not exactly match the configured active adapter.");
        }
    }

    private void VerifyObject(VdoObject value) => RequireVerification(trustedVerifier.VerifyObject(value, trustArchive));

    private void VerifyEvent(VdoHistoryEvent value, string network)
    {
        RequireVerification(trustedVerifier.VerifyEvent(value, network, trustArchive));
        foreach (var signature in value.Signatures.Where(item => item.KeyId != value.Actor.KeyId || item.Suite != value.Actor.Suite))
        {
            var trusted = trustArchive.Keys.SingleOrDefault(key => key.KeyId == signature.KeyId && key.Suite == signature.Suite);
            if (trusted is null || (trusted.Network != network && (trusted.Network != "*" || trusted.Role == VdoTrustRoles.Register)) ||
                value.OccurredAt < trusted.ValidFrom || (trusted.ValidTo is not null && value.OccurredAt >= trusted.ValidTo) ||
                (trusted.CompromisedFrom is not null && value.OccurredAt >= trusted.CompromisedFrom.Value))
            {
                throw new VdoFormatException(
                    VdoErrorCodes.InvalidSignature,
                    "An additional event signature is not trusted for the event network, time and compromise policy.");
            }

            var reference = new KeyReference(trusted.KeyId, trusted.Suite, trusted.PublicKey);
            RequireVerification(verifier.VerifyEventHash(Base64Url.DecodeHash(value.EventHash, VdoErrorCodes.InvalidEvent), reference, signature));
        }
    }

    private static void RequireVerification(VdoVerificationResult result)
    {
        if (!result.IsValid)
        {
            throw new VdoFormatException(result.ErrorCode ?? VdoErrorCodes.InvalidSignature, "The signature or trust policy check failed.");
        }
    }

    private static ApiRequestException NotFinal(string status) => new(
        StatusCodes.Status409Conflict,
        VdoErrorCodes.NotFinal,
        ApiProblem.Title(VdoErrorCodes.NotFinal),
        new Dictionary<string, object?>(StringComparer.Ordinal) { ["status"] = status });

    private static DateTimeOffset Milliseconds(DateTimeOffset value) =>
        new(value.Ticks - value.Ticks % TimeSpan.TicksPerMillisecond, TimeSpan.Zero);

    [LoggerMessage(Level = LogLevel.Information, Message = "Register write {Operation} for {ObjectId} completed with {Status}")]
    private partial void LogWrite(string operation, Guid objectId, string status);

    [LoggerMessage(Level = LogLevel.Information, Message = "Exported object {ObjectId} at head sequence {HeadSequence}")]
    private partial void LogExport(Guid objectId, long headSequence);
}

internal sealed record HistoryResponse(
    IReadOnlyList<VdoHistoryEvent> Events,
    long? NextAfterSequence,
    bool HasMore);

internal static class ApiInput
{
    internal static Guid ObjectId(string value)
    {
        if (!Guid.TryParseExact(value, "D", out var objectId) || objectId == Guid.Empty || objectId.ToString("D") != value)
        {
            throw new ApiRequestException(StatusCodes.Status400BadRequest, VdoErrorCodes.InvalidObject, "The object id must be a lowercase canonical UUID.");
        }

        return objectId;
    }

    internal static void NoQuery(HttpRequest request)
    {
        if (request.Query.Count != 0)
        {
            throw new ApiRequestException(StatusCodes.Status400BadRequest, VdoErrorCodes.InvalidObject, "This resource does not accept query fields.");
        }
    }

    internal static (long AfterSequence, int Limit) HistoryPage(HttpRequest request)
    {
        if (request.Query.Keys.Any(key => key is not ("after_sequence" or "limit")) ||
            request.Query["after_sequence"].Count > 1 || request.Query["limit"].Count > 1)
        {
            throw new ApiRequestException(StatusCodes.Status400BadRequest, VdoErrorCodes.InvalidEvent, "History query fields are not canonical.");
        }

        var hasAfter = request.Query.ContainsKey("after_sequence");
        var hasLimit = request.Query.ContainsKey("limit");
        var afterText = request.Query["after_sequence"].ToString();
        var limitText = request.Query["limit"].ToString();
        var after = hasAfter ? ParseInteger(afterText) : -1;
        var limit = hasLimit ? ParseInteger(limitText) : 100;
        if (after < -1 || after > VdoConstants.MaxSafeInteger || limit is < 1 or > 1000)
        {
            throw new ApiRequestException(StatusCodes.Status400BadRequest, VdoErrorCodes.InvalidEvent, "History page bounds are invalid.");
        }

        return (after, checked((int)limit));
    }

    private static long ParseInteger(string value)
    {
        if (!long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var result) ||
            !string.Equals(value, result.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
        {
            throw new ApiRequestException(StatusCodes.Status400BadRequest, VdoErrorCodes.InvalidEvent, "History page values must be canonical integers.");
        }

        return result;
    }
}
