// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text;
using System.Text.Json;

namespace Vdo.Core;

/// <summary>Strict v1 readers and deterministic writers. Canonical output is the default.</summary>
public static class VdoJson
{
    private static readonly JsonSerializerOptions IndentedOptions = new() { WriteIndented = true };

    public static VdoObject DeserializeObject(ReadOnlySpan<byte> utf8Json)
    {
        using var document = StrictJson.Parse(utf8Json, VdoErrorCodes.InvalidObject);
        var value = JsonModelReader.ReadObject(document.RootElement);
        VdoModelValidator.ValidateObject(value);
        return value;
    }

    public static VdoObject DeserializeObject(string json) => DeserializeObject(Encoding.UTF8.GetBytes(json));

    public static VdoHistoryEvent DeserializeEvent(ReadOnlySpan<byte> utf8Json)
    {
        using var document = StrictJson.Parse(utf8Json, VdoErrorCodes.InvalidEvent);
        var value = JsonModelReader.ReadEvent(document.RootElement);
        VdoModelValidator.ValidateEvent(value);
        HashBindings.ValidateEventHash(value);
        return value;
    }

    public static VdoHistoryEvent DeserializeEvent(string json) => DeserializeEvent(Encoding.UTF8.GetBytes(json));

    public static VdoReceipt DeserializeReceipt(ReadOnlySpan<byte> utf8Json)
    {
        using var document = StrictJson.Parse(utf8Json, VdoErrorCodes.InvalidObject);
        var value = JsonModelReader.ReadReceipt(document.RootElement);
        VdoModelValidator.ValidateReceipt(value);
        HashBindings.ValidateReceiptHash(value);
        return value;
    }

    public static VdoReceipt DeserializeReceipt(string json) => DeserializeReceipt(Encoding.UTF8.GetBytes(json));

    public static VdoProof DeserializeProof(ReadOnlySpan<byte> utf8Json)
    {
        using var document = StrictJson.Parse(utf8Json, VdoErrorCodes.InvalidObject);
        var value = JsonModelReader.ReadProof(document.RootElement);
        VdoModelValidator.ValidateProofShape(value);
        return value;
    }

    public static VdoProof DeserializeProof(string json) => DeserializeProof(Encoding.UTF8.GetBytes(json));

    public static byte[] SerializeObject(VdoObject value, bool indented = false)
    {
        VdoModelValidator.ValidateObject(value);
        return SerializeMap(JsonModelMaps.Object(value), indented);
    }

    public static byte[] SerializeEvent(VdoHistoryEvent value, bool indented = false)
    {
        VdoModelValidator.ValidateEvent(value);
        HashBindings.ValidateEventHash(value);
        return SerializeMap(JsonModelMaps.Event(value), indented);
    }

    public static byte[] SerializeReceipt(VdoReceipt value, bool indented = false)
    {
        VdoModelValidator.ValidateReceipt(value);
        HashBindings.ValidateReceiptHash(value);
        return SerializeMap(JsonModelMaps.Receipt(value), indented);
    }

    public static byte[] SerializeProof(
        VdoProof value,
        bool indented = false,
        Func<VdoObject, VdoHistoryEvent, bool>? authorizeIssuerSuccessor = null)
    {
        _ = VdoProofValidator.ValidateStructureAndHashes(value, authorizeIssuerSuccessor);
        return SerializeMap(JsonModelMaps.Proof(value), indented);
    }

    private static byte[] SerializeMap(Dictionary<string, object?> map, bool indented)
    {
        var bytes = indented
            ? JsonSerializer.SerializeToUtf8Bytes(map, IndentedOptions)
            : JcsCanonicalizer.CanonicalizeValue(map);
        if (bytes.Length > VdoConstants.MaxJsonBytes)
        {
            throw new VdoFormatException(VdoErrorCodes.InvalidObject, "Serialised JSON exceeds the format size limit.");
        }

        return bytes;
    }
}
