// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

namespace Vdo.Core;

internal static class JsonModelMaps
{
    internal static Dictionary<string, object?> Object(VdoObject value, bool includeSignature = true)
    {
        var result = new Dictionary<string, object?>
        {
            ["format"] = value.Format,
            ["object_id"] = value.ObjectId.ToString("D"),
            ["issuer"] = KeyReference(value.Issuer),
            ["owner"] = KeyReference(value.Owner),
            ["created_at"] = VdoTime.Format(value.CreatedAt),
            ["claims"] = value.Claims,
            ["payload"] = value.Payload is null ? null : Payload(value.Payload),
            ["register"] = Register(value.Register),
            ["hash_algorithm"] = value.HashAlgorithm,
        };
        if (includeSignature)
        {
            result["issuer_signature"] = Signature(value.IssuerSignature);
        }

        return result;
    }

    internal static Dictionary<string, object?> Event(VdoHistoryEvent value, bool includeHashAndSignatures = true)
    {
        var result = new Dictionary<string, object?>
        {
            ["event_version"] = value.EventVersion,
            ["sequence"] = value.Sequence,
            ["operation"] = value.Operation,
            ["object_id"] = value.ObjectId.ToString("D"),
            ["object_hash"] = value.ObjectHash,
            ["previous_hash"] = value.PreviousHash,
            ["actor"] = KeyReference(value.Actor),
            ["recipient"] = value.Recipient is null ? null : KeyReference(value.Recipient),
            ["occurred_at"] = VdoTime.Format(value.OccurredAt),
            ["reason"] = value.Reason is null ? null : Reason(value.Reason),
        };
        if (includeHashAndSignatures)
        {
            result["event_hash"] = value.EventHash;
            result["signatures"] = value.Signatures.Select(Signature).ToArray();
        }

        return result;
    }

    internal static Dictionary<string, object?> Receipt(VdoReceipt value, bool includeHashAndSignature = true)
    {
        var result = new Dictionary<string, object?>
        {
            ["track"] = value.Track,
            ["network"] = value.Network,
            ["protocol_version"] = value.ProtocolVersion,
            ["object_id"] = value.ObjectId.ToString("D"),
            ["event_hash"] = value.EventHash,
            ["sequence"] = value.Sequence,
            ["role"] = value.Role,
            ["status"] = value.Status,
            ["observed_at"] = VdoTime.Format(value.ObservedAt),
            ["details"] = value.Details,
        };
        if (includeHashAndSignature)
        {
            result["receipt_hash"] = value.ReceiptHash;
            result["receipt_signature"] = Signature(value.ReceiptSignature);
        }

        return result;
    }

    internal static Dictionary<string, object?> Proof(VdoProof value, bool includeHashAndSignature = true)
    {
        var result = new Dictionary<string, object?>
        {
            ["format"] = value.Format,
            ["proof_id"] = value.ProofId.ToString("D"),
            ["exported_at"] = VdoTime.Format(value.ExportedAt),
            ["object"] = Object(value.Object),
            ["history"] = value.History.Select(item => Event(item)).ToArray(),
            ["head"] = Head(value.Head),
            ["receipts"] = value.Receipts.Select(item => Receipt(item)).ToArray(),
            ["exporter"] = KeyReference(value.Exporter),
        };
        if (includeHashAndSignature)
        {
            result["proof_hash"] = value.ProofHash;
            result["proof_signature"] = Signature(value.ProofSignature);
        }

        return result;
    }

    private static Dictionary<string, object?> KeyReference(KeyReference value) => new()
    {
        ["key_id"] = value.KeyId,
        ["suite"] = value.Suite,
        ["public_key"] = value.PublicKey,
    };

    private static Dictionary<string, object?> Signature(Signature value) => new()
    {
        ["suite"] = value.Suite,
        ["key_id"] = value.KeyId,
        ["value"] = value.Value,
    };

    private static Dictionary<string, object?> Payload(PayloadReference value) => new()
    {
        ["media_type"] = value.MediaType,
        ["digest"] = new Dictionary<string, object?>
        {
            ["algorithm"] = value.Digest.Algorithm,
            ["value"] = value.Digest.Value,
        },
        ["size_bytes"] = value.SizeBytes,
    };

    private static Dictionary<string, object?> Register(RegisterReference value) => new()
    {
        ["track"] = value.Track,
        ["network"] = value.Network,
        ["protocol_version"] = value.ProtocolVersion,
    };

    private static Dictionary<string, object?> Reason(EventReason value) => new()
    {
        ["code"] = value.Code,
        ["text"] = value.Text,
    };

    private static Dictionary<string, object?> Head(VdoHead value) => new()
    {
        ["sequence"] = value.Sequence,
        ["event_hash"] = value.EventHash,
        ["state"] = value.State,
        ["owner"] = KeyReference(value.Owner),
    };
}
