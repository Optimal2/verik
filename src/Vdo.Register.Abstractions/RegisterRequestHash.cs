// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Security.Cryptography;
using System.Text.Json;
using Vdo.Core;

namespace Vdo.Register.Abstractions;

public static class RegisterRequestHash
{
    public static string Compute(IssueCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return Compute(new Dictionary<string, object?>
        {
            ["operation"] = "issue",
            ["object"] = Read(VdoJson.SerializeObject(command.Object)),
            ["event"] = Read(VdoJson.SerializeEvent(command.Event)),
            ["idempotency_key"] = command.IdempotencyKey,
        });
    }

    public static string Compute(TransferCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return Compute(new Dictionary<string, object?>
        {
            ["operation"] = "transfer",
            ["event"] = Read(VdoJson.SerializeEvent(command.Event)),
            ["expected_previous_hash"] = command.ExpectedPreviousHash,
            ["idempotency_key"] = command.IdempotencyKey,
        });
    }

    public static string Compute(RevokeCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return Compute(new Dictionary<string, object?>
        {
            ["operation"] = "revoke",
            ["event"] = Read(VdoJson.SerializeEvent(command.Event)),
            ["expected_previous_hash"] = command.ExpectedPreviousHash,
            ["idempotency_key"] = command.IdempotencyKey,
        });
    }

    private static string Compute(IReadOnlyDictionary<string, object?> request)
    {
        var json = JsonSerializer.SerializeToElement(request);
        return Base64Url.Encode(SHA256.HashData(JcsCanonicalizer.Canonicalize(json)));
    }

    private static JsonElement Read(byte[] canonicalJson)
    {
        using var document = JsonDocument.Parse(canonicalJson);
        return document.RootElement.Clone();
    }
}
