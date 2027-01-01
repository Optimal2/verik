// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text.Json;

namespace Vdo.Core;

/// <summary>Validates format fields without performing cryptographic signature verification.</summary>
public static class VdoModelValidator
{
    public static void ValidateObject(VdoObject value)
    {
        ArgumentNullException.ThrowIfNull(value);
        Require(value.Format == VdoConstants.ObjectFormat, VdoErrorCodes.UnsupportedVersion, "Unsupported object format.");
        Require(value.ObjectId != Guid.Empty, VdoErrorCodes.InvalidObject, "object_id must not be the nil UUID.");
        ValidateKeyReference(value.Issuer, VdoErrorCodes.InvalidObject);
        ValidateKeyReference(value.Owner, VdoErrorCodes.InvalidObject);
        ValidateTimestamp(value.CreatedAt, VdoErrorCodes.InvalidObject);
        Require(value.Claims.ValueKind == JsonValueKind.Object, VdoErrorCodes.InvalidObject, "claims must be a JSON object.");
        _ = JcsCanonicalizer.Canonicalize(value.Claims);
        if (value.Payload is not null)
        {
            Require(!string.IsNullOrWhiteSpace(value.Payload.MediaType), VdoErrorCodes.InvalidObject, "payload.media_type must not be empty.");
            ValidateHashAlgorithm(value.Payload.Digest.Algorithm);
            _ = Base64Url.DecodeHash(value.Payload.Digest.Value);
            Require(value.Payload.SizeBytes >= 0 && value.Payload.SizeBytes <= VdoConstants.MaxSafeInteger,
                VdoErrorCodes.InvalidObject, "payload.size_bytes must be a non-negative safe integer.");
        }

        ValidateRegister(value.Register);
        ValidateHashAlgorithm(value.HashAlgorithm);
        ValidateSignature(value.IssuerSignature, VdoErrorCodes.InvalidObject);
        Require(value.IssuerSignature.KeyId == value.Issuer.KeyId && value.IssuerSignature.Suite == value.Issuer.Suite,
            VdoErrorCodes.InvalidObject, "issuer_signature must be bound to issuer.");
    }

    public static void ValidateEvent(VdoHistoryEvent value)
    {
        ArgumentNullException.ThrowIfNull(value);
        Require(value.EventVersion == VdoConstants.EventVersion, VdoErrorCodes.UnsupportedVersion, "Unsupported event_version.");
        Require(value.Sequence >= 0 && value.Sequence <= VdoConstants.MaxSafeInteger, VdoErrorCodes.InvalidEvent, "sequence must be a safe integer.");
        Require(value.Operation is "issue" or "transfer" or "revoke", VdoErrorCodes.InvalidEvent, "operation has a non-canonical value.");
        Require(value.ObjectId != Guid.Empty, VdoErrorCodes.InvalidEvent, "object_id must not be the nil UUID.");
        _ = Base64Url.DecodeHash(value.ObjectHash, VdoErrorCodes.InvalidEvent);
        if (value.PreviousHash is not null)
        {
            _ = Base64Url.DecodeHash(value.PreviousHash, VdoErrorCodes.InvalidEvent);
        }

        ValidateKeyReference(value.Actor, VdoErrorCodes.InvalidEvent);
        if (value.Recipient is not null)
        {
            ValidateKeyReference(value.Recipient, VdoErrorCodes.InvalidEvent);
        }

        ValidateTimestamp(value.OccurredAt, VdoErrorCodes.InvalidEvent);
        if (value.Reason is not null)
        {
            Require(!string.IsNullOrWhiteSpace(value.Reason.Code), VdoErrorCodes.InvalidEvent, "reason.code must not be empty.");
            Require(value.Reason.Text is null || value.Reason.Text.Length <= VdoConstants.MaxReasonTextLength,
                VdoErrorCodes.InvalidEvent, "reason.text exceeds the format limit.");
        }

        _ = Base64Url.DecodeHash(value.EventHash, VdoErrorCodes.InvalidEvent);
        ArgumentNullException.ThrowIfNull(value.Signatures);
        Require(value.Signatures.Count is >= 1 and <= VdoConstants.MaxSignaturesPerEvent,
            VdoErrorCodes.InvalidEvent, "An event must have between one and the maximum number of signatures.");
        foreach (var signature in value.Signatures)
        {
            ValidateSignature(signature, VdoErrorCodes.InvalidEvent);
        }

        Require(value.Signatures.Any(signature => signature.KeyId == value.Actor.KeyId && signature.Suite == value.Actor.Suite),
            VdoErrorCodes.InvalidEvent, "The mandatory actor signature is missing.");
    }

    public static void ValidateReceipt(VdoReceipt value)
    {
        ArgumentNullException.ThrowIfNull(value);
        ValidateTrackAndProtocol(value.Track, value.ProtocolVersion);
        Require(!string.IsNullOrWhiteSpace(value.Network), VdoErrorCodes.InvalidObject, "receipt.network must not be empty.");
        Require(value.ObjectId != Guid.Empty, VdoErrorCodes.InvalidObject, "receipt.object_id must not be the nil UUID.");
        _ = Base64Url.DecodeHash(value.EventHash);
        Require(value.Sequence >= 0 && value.Sequence <= VdoConstants.MaxSafeInteger, VdoErrorCodes.InvalidObject, "receipt.sequence must be a safe integer.");
        Require(value.Role is "authoritative" or "anchor", VdoErrorCodes.InvalidObject, "receipt.role has a non-canonical value.");
        Require(value.Status is "pending" or "final" or "reorged", VdoErrorCodes.InvalidObject, "receipt.status has a non-canonical value.");
        ValidateTimestamp(value.ObservedAt, VdoErrorCodes.InvalidObject);
        Require(value.Details.ValueKind == JsonValueKind.Object, VdoErrorCodes.InvalidObject, "receipt.details must be a JSON object.");
        _ = JcsCanonicalizer.Canonicalize(value.Details);
        _ = Base64Url.DecodeHash(value.ReceiptHash);
        ValidateSignature(value.ReceiptSignature, VdoErrorCodes.InvalidObject);
    }

    public static void ValidateProofShape(VdoProof value)
    {
        ArgumentNullException.ThrowIfNull(value);
        Require(value.Format == VdoConstants.ProofFormat, VdoErrorCodes.UnsupportedVersion, "Unsupported proof format.");
        Require(value.ProofId != Guid.Empty, VdoErrorCodes.InvalidObject, "proof_id must not be the nil UUID.");
        ValidateTimestamp(value.ExportedAt, VdoErrorCodes.InvalidObject);
        ValidateObject(value.Object);
        ArgumentNullException.ThrowIfNull(value.History);
        Require(value.History.Count is >= 1 and <= VdoConstants.MaxHistoryLength,
            VdoErrorCodes.InvalidEvent, "history must contain at least one event and stay within the format limit.");
        foreach (var historyEvent in value.History)
        {
            ValidateEvent(historyEvent);
        }

        ValidateHead(value.Head);
        ArgumentNullException.ThrowIfNull(value.Receipts);
        Require(value.Receipts.Count is >= 1 and <= VdoConstants.MaxReceipts,
            VdoErrorCodes.InvalidObject, "receipts must contain at least one receipt and stay within the format limit.");
        foreach (var receipt in value.Receipts)
        {
            ValidateReceipt(receipt);
        }

        ValidateKeyReference(value.Exporter, VdoErrorCodes.InvalidObject);
        _ = Base64Url.DecodeHash(value.ProofHash);
        ValidateSignature(value.ProofSignature, VdoErrorCodes.InvalidObject);
        Require(value.ProofSignature.KeyId == value.Exporter.KeyId && value.ProofSignature.Suite == value.Exporter.Suite,
            VdoErrorCodes.InvalidObject, "proof_signature must be bound to exporter.");
    }

    internal static void ValidateKeyId(string keyId, string errorCode)
    {
        ArgumentNullException.ThrowIfNull(keyId);
        const string prefix = "vdo-key:";
        Require(keyId.StartsWith(prefix, StringComparison.Ordinal), errorCode, "key_id must start with vdo-key:.");
        _ = Base64Url.DecodeHash(keyId[prefix.Length..], errorCode);
    }

    private static void ValidateKeyReference(KeyReference value, string errorCode)
    {
        ArgumentNullException.ThrowIfNull(value);
        ValidateSuite(value.Suite);
        var publicKey = Base64Url.Decode(value.PublicKey, errorCode);
        Require(publicKey.Length > 0, errorCode, "public_key must not be empty.");
        ValidateKeyId(value.KeyId, errorCode);
        Require(value.KeyId == VdoKeyIds.FromPublicKey(publicKey), errorCode, "key_id is not bound to public_key.");
    }

    private static void ValidateSignature(Signature value, string errorCode)
    {
        ArgumentNullException.ThrowIfNull(value);
        ValidateSuite(value.Suite);
        ValidateKeyId(value.KeyId, errorCode);
        var signature = Base64Url.Decode(value.Value, errorCode);
        Require(signature.Length > 0, errorCode, "Signature value must not be empty.");
    }

    private static void ValidateHead(VdoHead value)
    {
        ArgumentNullException.ThrowIfNull(value);
        Require(value.Sequence >= 0 && value.Sequence <= VdoConstants.MaxSafeInteger, VdoErrorCodes.InvalidObject, "head.sequence must be a safe integer.");
        _ = Base64Url.DecodeHash(value.EventHash);
        Require(value.State is "active" or "revoked", VdoErrorCodes.InvalidObject, "head.state has a non-canonical value.");
        ValidateKeyReference(value.Owner, VdoErrorCodes.InvalidObject);
    }

    private static void ValidateRegister(RegisterReference value)
    {
        ArgumentNullException.ThrowIfNull(value);
        ValidateTrackAndProtocol(value.Track, value.ProtocolVersion);
        Require(!string.IsNullOrWhiteSpace(value.Network), VdoErrorCodes.InvalidObject, "register.network must not be empty.");
        if (value.Track == "postgresql")
        {
            Require(Guid.TryParseExact(value.Network, "D", out var network) && network.ToString("D") == value.Network,
                VdoErrorCodes.InvalidObject, "A PostgreSQL network must be a lowercase installation UUID.");
        }
        if (value.Track == "scootercoin" && value.ProtocolVersion == "vdo-postgresql-scootercoin-anchor-v1")
        {
            throw new VdoFormatException(
                VdoErrorCodes.UnsupportedVersion,
                "The SQL batch anchor receipt protocol cannot be used as an object's authoritative register.");
        }
    }

    private static void ValidateTrackAndProtocol(string track, string protocolVersion)
    {
        var supported = track switch
        {
            "memory" => protocolVersion == "vdo-memory-register-v1",
            "postgresql" => protocolVersion == "vdo-sql-register-v1",
            "fabric" => protocolVersion == "vdo-fabric-chaincode-v1",
            "scootercoin" => protocolVersion is "vdo-scootercoin-anchor-v1" or "vdo-scootercoin-transfer-v1" or
                "vdo-postgresql-scootercoin-anchor-v1",
            _ => false,
        };
        if (track is not ("memory" or "postgresql" or "fabric" or "scootercoin"))
        {
            throw new VdoFormatException(VdoErrorCodes.InvalidObject, "register.track has a non-canonical value.");
        }

        Require(supported, VdoErrorCodes.UnsupportedVersion, "The register protocol version is not supported for this track.");
    }

    private static void ValidateHashAlgorithm(string algorithm) =>
        Require(algorithm == VdoConstants.HashAlgorithm, VdoErrorCodes.UnsupportedAlgorithm, "Only sha-256 is supported by this profile.");

    private static void ValidateSuite(string suite) =>
        Require(suite is VdoConstants.Ed25519 or VdoConstants.EcdsaSecp256r1Sha256 or VdoConstants.Ed25519MLDsa44V1,
            VdoErrorCodes.UnsupportedAlgorithm, "The signature suite is not supported by this profile.");

    private static void ValidateTimestamp(DateTimeOffset value, string errorCode) =>
        Require(value.Offset == TimeSpan.Zero, errorCode, "Timestamp must be UTC.");

    private static void Require(bool condition, string errorCode, string message)
    {
        if (!condition)
        {
            throw new VdoFormatException(errorCode, message);
        }
    }
}
