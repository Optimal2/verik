// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vdo.Core;

namespace Vdo.Cli.Tests;

internal sealed record GoldenProof(
    string Name,
    string ProofPath,
    string TrustPath,
    string? MspPath,
    byte[] Bytes);

internal sealed record JsonMutant(string Name, byte[] Bytes, bool CanonicallyValid = false);

internal static class AdversarialJsonMutator
{
    private static readonly JsonSerializerOptions NodeOptions = new() { WriteIndented = true, MaxDepth = 256 };

    internal static IReadOnlyList<GoldenProof> LoadGoldenProofs()
    {
        return
        [
            Load("memory-active", TestPaths.Vector("active.vdo-proof.json"), TestPaths.Vector("trust-archive.json"), null),
            Load("memory-revoked", TestPaths.Vector("revoked.vdo-proof.json"), TestPaths.Vector("trust-archive.json"), null),
            Load("postgresql", TestPaths.PostgreSqlVector("postgresql.vdo-proof.json"), TestPaths.PostgreSqlVector("trust-archive.json"), null),
            Load("fabric", TestPaths.FabricVector("fabric.vdo-proof.json"), TestPaths.FabricVector("trust-archive.json"), TestPaths.FabricVector("msp-archive.json")),
            Load("scootercoin-transfer", TestPaths.ScooterCoinVector("scootercoin.vdo-proof.json"), TestPaths.ScooterCoinVector("trust-archive.json"), null),
            Load("scootercoin-legacy", TestPaths.ScooterCoinVector("legacy-head-only.vdo-proof.json"), TestPaths.ScooterCoinVector("trust-archive.json"), null),
            Load("scootercoin-anchor", TestPaths.ScooterCoinVector("anchor.vdo-proof.json"), TestPaths.ScooterCoinVector("trust-archive.json"), null),
            Load("scootercoin-without-inclusion", TestPaths.ScooterCoinVector("without-inclusion.vdo-proof.json"), TestPaths.ScooterCoinVector("trust-archive.json"), null),
        ];
    }

    internal static IReadOnlyList<JsonMutant> FastMutants(GoldenProof golden, GoldenProof alternate, GoldenProof mixed)
    {
        var mutants = new List<JsonMutant>
        {
            new("whitespace", AddWhitespace(golden.Bytes), CanonicallyValid: true),
            new("reordered-keys", ReorderKeys(golden.Bytes), CanonicallyValid: true),
            new("duplicate-root-key", DuplicateRootKey(golden.Bytes)),
            new("protocol-number-fraction", ReplaceRequired(golden.Bytes, "\"event_version\": 1", "\"event_version\": 1.0")),
            new("protocol-number-exponent", ReplaceRequired(golden.Bytes, "\"event_version\": 1", "\"event_version\": 1e0")),
            new("wrong-number-type", ReplaceRequired(golden.Bytes, "\"event_version\": 1", "\"event_version\": \"1\"")),
            new("unicode-nfc", ReplaceCourseString(golden.Bytes, "\"\\u00e9\"")),
            new("unicode-nfd", ReplaceCourseString(golden.Bytes, "\"e\\u0301\"")),
            new("unicode-compatibility", ReplaceCourseString(golden.Bytes, "\"\\u2460\"")),
            new("lone-surrogate", ReplaceCourseString(golden.Bytes, "\"\\uD800\"")),
        };

        AddByteFlips(mutants, golden, 8);
        AddStructuralTruncations(mutants, golden);

        var root = ParseNode(golden.Bytes);
        root["adversarial_unknown"] = true;
        mutants.Add(new("unknown-root-field", NodeBytes(root)));

        root = ParseNode(golden.Bytes);
        FirstEvent(root)["adversarial_unknown"] = true;
        mutants.Add(new("unknown-event-field", NodeBytes(root)));

        root = ParseNode(golden.Bytes);
        root["history"] = new JsonObject();
        mutants.Add(new("wrong-history-type", NodeBytes(root)));

        root = ParseNode(golden.Bytes);
        root["receipts"] = new JsonObject();
        mutants.Add(new("wrong-receipts-type", NodeBytes(root)));

        root = ParseNode(golden.Bytes);
        Claims(root)["adversarial_string"] = new string('s', VdoConstants.MaxJsonStringLength + 1);
        mutants.Add(new("oversized-string", NodeBytes(root)));

        root = ParseNode(golden.Bytes);
        var oversizedArray = new JsonArray();
        for (var index = 0; index <= VdoConstants.MaxJsonArrayItems; index++)
        {
            oversizedArray.Add(index);
        }

        Claims(root)["adversarial_array"] = oversizedArray;
        mutants.Add(new("oversized-array", NodeBytes(root)));

        root = ParseNode(golden.Bytes);
        var nested = new JsonArray();
        var cursor = nested;
        for (var index = 0; index <= VdoConstants.MaxJsonDepth; index++)
        {
            var child = new JsonArray();
            cursor.Add(child);
            cursor = child;
        }

        Claims(root)["adversarial_nesting"] = nested;
        mutants.Add(new("oversized-nesting", NodeBytes(root)));

        root = ParseNode(golden.Bytes);
        var alternateRoot = ParseNode(alternate.Bytes);
        root["receipts"] = alternateRoot["receipts"]!.DeepClone();
        mutants.Add(new("swapped-receipts-between-objects", NodeBytes(root)));

        root = ParseNode(golden.Bytes);
        var mixedRoot = ParseNode(mixed.Bytes);
        root["receipts"] = mixedRoot["receipts"]!.DeepClone();
        mutants.Add(new("mixed-receipt-profile", NodeBytes(root)));

        root = ParseNode(golden.Bytes);
        var alternateEvents = alternateRoot["history"]!.AsArray();
        root["history"]!.AsArray()[0] = alternateEvents[0]!.DeepClone();
        mutants.Add(new("swapped-events-between-histories", NodeBytes(root)));

        root = ParseNode(golden.Bytes);
        var events = root["history"]!.AsArray();
        events.Add(events[0]!.DeepClone());
        mutants.Add(new("replayed-first-event", NodeBytes(root)));

        root = ParseNode(golden.Bytes);
        events = root["history"]!.AsArray();
        events.Add(events[^1]!.DeepClone());
        mutants.Add(new("duplicated-last-event", NodeBytes(root)));

        root = ParseNode(golden.Bytes);
        events = root["history"]!.AsArray();
        if (events.Count > 1)
        {
            (events[0], events[^1]) = (events[^1]!.DeepClone(), events[0]!.DeepClone());
            mutants.Add(new("swapped-events-within-history", NodeBytes(root)));
        }
        else
        {
            events.Add(events[0]!.DeepClone());
            mutants.Add(new("swapped-events-within-history", NodeBytes(root)));
        }

        root = ParseNode(golden.Bytes);
        var receipts = root["receipts"]!.AsArray();
        receipts.Add(receipts[0]!.DeepClone());
        mutants.Add(new("duplicated-receipt", NodeBytes(root)));

        return mutants;
    }

    internal static IReadOnlyList<JsonMutant> SeedSweep(GoldenProof golden, int seed)
    {
        var mutants = new List<JsonMutant>();
        AddByteFlips(mutants, golden, 64, seed);
        var random = new XorShift32(unchecked((uint)seed));
        for (var index = 0; index < 16; index++)
        {
            var length = 1 + (int)(random.Next() % (uint)golden.Bytes.Length);
            mutants.Add(new($"seed-{seed}-truncation-{index}", golden.Bytes[..length]));
        }

        return mutants;
    }

    private static GoldenProof Load(string name, string proofPath, string trustPath, string? mspPath) =>
        new(name, proofPath, trustPath, mspPath, File.ReadAllBytes(proofPath));

    private static void AddByteFlips(List<JsonMutant> mutants, GoldenProof golden, int count, int seed = 0x13)
    {
        var random = new XorShift32(StableSeed(golden.Name) ^ unchecked((uint)seed));
        for (var index = 0; index < count; index++)
        {
            var bytes = golden.Bytes.ToArray();
            var position = (int)(random.Next() % (uint)bytes.Length);
            var bit = (int)(random.Next() % 8);
            bytes[position] ^= (byte)(1 << bit);
            mutants.Add(new($"byte-flip-{seed}-{index}-{position}-{bit}", bytes));
        }
    }

    private static void AddStructuralTruncations(List<JsonMutant> mutants, GoldenProof golden)
    {
        var insideString = false;
        var escaped = false;
        for (var index = 0; index < golden.Bytes.Length; index++)
        {
            var value = golden.Bytes[index];
            if (insideString)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (value == (byte)'\\')
                {
                    escaped = true;
                }
                else if (value == (byte)'"')
                {
                    insideString = false;
                }

                continue;
            }

            if (value == (byte)'"')
            {
                insideString = true;
            }
            else if (value is (byte)'{' or (byte)'[' or (byte)'}' or (byte)']' or (byte)',' or (byte)':')
            {
                mutants.Add(new($"truncation-{index}", golden.Bytes[..index]));
            }
        }
    }

    private static byte[] AddWhitespace(byte[] bytes)
    {
        using var document = JsonDocument.Parse(bytes);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            document.RootElement.WriteTo(writer);
        }

        return Encoding.UTF8.GetBytes("\n \t" + Encoding.UTF8.GetString(stream.ToArray()) + "\t\n");
    }

    private static byte[] ReorderKeys(byte[] bytes)
    {
        using var document = JsonDocument.Parse(bytes);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            WriteReversed(document.RootElement, writer);
        }

        return stream.ToArray();
    }

    private static void WriteReversed(JsonElement element, Utf8JsonWriter writer)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject().Reverse())
                {
                    writer.WritePropertyName(property.Name);
                    WriteReversed(property.Value, writer);
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteReversed(item, writer);
                }

                writer.WriteEndArray();
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }

    private static byte[] DuplicateRootKey(byte[] bytes)
    {
        var text = Encoding.UTF8.GetString(bytes);
        var opening = text.IndexOf('{');
        Assert.True(opening >= 0);
        return Encoding.UTF8.GetBytes(text.Insert(opening + 1, "\n  \"format\": \"vdo-proof-v1\","));
    }

    private static byte[] ReplaceRequired(byte[] bytes, string oldValue, string newValue)
    {
        var text = Encoding.UTF8.GetString(bytes);
        Assert.Contains(oldValue, text, StringComparison.Ordinal);
        return Encoding.UTF8.GetBytes(text.Replace(oldValue, newValue, StringComparison.Ordinal));
    }

    private static byte[] ReplaceCourseString(byte[] bytes, string replacementToken)
    {
        var text = Encoding.UTF8.GetString(bytes);
        var property = text.IndexOf("\"course\"", StringComparison.Ordinal);
        Assert.True(property >= 0);
        var colon = text.IndexOf(':', property);
        var opening = text.IndexOf('"', colon + 1);
        var closing = text.IndexOf('"', opening + 1);
        Assert.True(colon > property && opening > colon && closing > opening);
        return Encoding.UTF8.GetBytes(text[..opening] + replacementToken + text[(closing + 1)..]);
    }

    private static JsonObject ParseNode(byte[] bytes) =>
        JsonNode.Parse(bytes)!.AsObject();

    private static JsonObject Claims(JsonObject root) =>
        root["object"]!.AsObject()["claims"]!.AsObject();

    private static JsonObject FirstEvent(JsonObject root) =>
        root["history"]!.AsArray()[0]!.AsObject();

    private static byte[] NodeBytes(JsonObject root) =>
        Encoding.UTF8.GetBytes(root.ToJsonString(NodeOptions));

    private static uint StableSeed(string value)
    {
        const uint fnvOffset = 2166136261;
        const uint fnvPrime = 16777619;
        var hash = fnvOffset;
        foreach (var character in value)
        {
            hash = (hash ^ character) * fnvPrime;
        }

        return hash;
    }

    private sealed class XorShift32(uint state)
    {
        private uint _state = state == 0 ? 0x6d2b79f5u : state;

        internal uint Next()
        {
            _state ^= _state << 13;
            _state ^= _state >> 17;
            _state ^= _state << 5;
            return _state;
        }
    }
}
