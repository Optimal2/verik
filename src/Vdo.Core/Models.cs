// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace Vdo.Core;

public sealed record KeyReference(string KeyId, string Suite, string PublicKey);

public sealed record Signature(string Suite, string KeyId, string Value);

public sealed record Digest(string Algorithm, string Value);

public sealed record PayloadReference(string MediaType, Digest Digest, long SizeBytes);

public sealed record RegisterReference(string Track, string Network, string ProtocolVersion);

public sealed record VdoObject(
    string Format,
    Guid ObjectId,
    KeyReference Issuer,
    KeyReference Owner,
    DateTimeOffset CreatedAt,
    JsonElement Claims,
    PayloadReference? Payload,
    RegisterReference Register,
    string HashAlgorithm,
    Signature IssuerSignature);

public sealed record EventReason(string Code, string? Text);

public sealed record VdoHistoryEvent(
    int EventVersion,
    long Sequence,
    string Operation,
    Guid ObjectId,
    string ObjectHash,
    string? PreviousHash,
    KeyReference Actor,
    KeyReference? Recipient,
    DateTimeOffset OccurredAt,
    EventReason? Reason,
    string EventHash,
    IReadOnlyList<Signature> Signatures);

public sealed record VdoHead(
    long Sequence,
    string EventHash,
    string State,
    KeyReference Owner);

public sealed record VdoReceipt(
    string Track,
    string Network,
    string ProtocolVersion,
    Guid ObjectId,
    string EventHash,
    long Sequence,
    string Role,
    string Status,
    DateTimeOffset ObservedAt,
    JsonElement Details,
    string ReceiptHash,
    Signature ReceiptSignature)
{
    public bool Equals(VdoReceipt? other)
    {
        return other is not null &&
            Track == other.Track &&
            Network == other.Network &&
            ProtocolVersion == other.ProtocolVersion &&
            ObjectId == other.ObjectId &&
            EventHash == other.EventHash &&
            Sequence == other.Sequence &&
            Role == other.Role &&
            Status == other.Status &&
            ObservedAt == other.ObservedAt &&
            JcsCanonicalizer.Canonicalize(Details).AsSpan().SequenceEqual(JcsCanonicalizer.Canonicalize(other.Details)) &&
            ReceiptHash == other.ReceiptHash &&
            ReceiptSignature == other.ReceiptSignature;
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Track);
        hash.Add(Network);
        hash.Add(ProtocolVersion);
        hash.Add(ObjectId);
        hash.Add(EventHash);
        hash.Add(Sequence);
        hash.Add(Role);
        hash.Add(Status);
        hash.Add(ObservedAt);
        foreach (var value in JcsCanonicalizer.Canonicalize(Details))
        {
            hash.Add(value);
        }
        hash.Add(ReceiptHash);
        hash.Add(ReceiptSignature);
        return hash.ToHashCode();
    }
}

public sealed record VdoProof(
    string Format,
    Guid ProofId,
    DateTimeOffset ExportedAt,
    [SuppressMessage("Design", "CA1720:Identifier contains type name", Justification = "Object is the protocol field name.")]
    VdoObject Object,
    IReadOnlyList<VdoHistoryEvent> History,
    VdoHead Head,
    IReadOnlyList<VdoReceipt> Receipts,
    KeyReference Exporter,
    string ProofHash,
    Signature ProofSignature);
