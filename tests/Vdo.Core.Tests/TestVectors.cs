// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text;
using System.Text.Json.Nodes;
using Vdo.Core;

namespace Vdo.Core.Tests;

internal static class TestVectors
{
    internal static byte[] Bytes(string format, string name) =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "test-vectors", format, name));

    internal static string Text(string format, string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "test-vectors", format, name), Encoding.UTF8);

    internal static byte[] Hex(string format, string name) =>
        Convert.FromHexString(Text(format, name).Trim());

    internal static string Mutate(string json, Action<JsonObject> mutation)
    {
        var root = JsonNode.Parse(json)!.AsObject();
        mutation(root);
        return root.ToJsonString();
    }

    internal static VdoHistoryEvent CreateEvent(
        VdoObject value,
        long sequence,
        string operation,
        KeyReference actor,
        KeyReference? recipient,
        string? previousHash,
        DateTimeOffset occurredAt,
        EventReason? reason = null)
    {
        var placeholder = new VdoHistoryEvent(
            VdoConstants.EventVersion,
            sequence,
            operation,
            value.ObjectId,
            Base64Url.Encode(HashBindings.ComputeObjectHash(value)),
            previousHash,
            actor,
            recipient,
            occurredAt,
            reason,
            Base64Url.Encode(new byte[32]),
            [new Signature(actor.Suite, actor.KeyId, Base64Url.Encode(new byte[64]))]);
        return placeholder with { EventHash = Base64Url.Encode(HashBindings.ComputeEventHash(placeholder)) };
    }

    internal static VdoReceipt WithReceiptHash(VdoReceipt value)
    {
        var placeholder = value with { ReceiptHash = Base64Url.Encode(new byte[32]) };
        return placeholder with { ReceiptHash = Base64Url.Encode(HashBindings.ComputeReceiptHash(placeholder)) };
    }

    internal static VdoProof WithProofHash(VdoProof value)
    {
        var placeholder = value with { ProofHash = Base64Url.Encode(new byte[32]) };
        return placeholder with { ProofHash = Base64Url.Encode(HashBindings.ComputeProofHash(placeholder)) };
    }

    internal static VdoFormatException Error(string code, Action action)
    {
        var exception = Assert.Throws<VdoFormatException>(action);
        Assert.Equal(code, exception.ErrorCode);
        return exception;
    }
}
