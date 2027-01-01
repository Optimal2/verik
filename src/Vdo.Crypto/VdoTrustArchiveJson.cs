// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text.Json;
using Vdo.Core;

namespace Vdo.Crypto;

/// <summary>Strict UTF-8 JSON for the versioned offline trust archive.</summary>
public static class VdoTrustArchiveJson
{
    private const int MaxBytes = 1024 * 1024;
    private static readonly string[] ArchiveFields = ["format", "version", "keys"];
    private static readonly string[] KeyFieldsV1 =
        ["key_id", "suite", "public_key", "role", "network", "valid_from", "valid_to", "successor"];
    private static readonly string[] KeyFieldsV2 = [.. KeyFieldsV1, "compromised_from"];

    public static VdoTrustArchive Deserialize(ReadOnlySpan<byte> utf8Json, VdoSignatureSuiteRegistry? registry = null)
    {
        if (utf8Json.Length is 0 or > MaxBytes)
        {
            throw new VdoFormatException(VdoErrorCodes.InvalidObject, "Trust archive JSON must be non-empty and at most 1 MiB.");
        }

        try
        {
            using var document = JsonDocument.Parse(utf8Json.ToArray(), new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 32,
            });
            RejectDuplicates(document.RootElement);
            var root = RequireObject(document.RootElement);
            RequireExactFields(root, ArchiveFields);
            var format = RequireString(root, "format");
            if (format is not (VdoTrustArchive.FormatV1 or VdoTrustArchive.FormatV2))
            {
                throw new VdoFormatException(VdoErrorCodes.UnsupportedVersion, "Unsupported trust archive format.");
            }

            var versionElement = Required(root, "version");
            if (versionElement.ValueKind != JsonValueKind.Number || !versionElement.TryGetInt32(out var version))
            {
                throw new VdoFormatException(VdoErrorCodes.InvalidObject, "Trust archive version must be an integer.");
            }

            var keysElement = Required(root, "keys");
            if (keysElement.ValueKind != JsonValueKind.Array)
            {
                throw new VdoFormatException(VdoErrorCodes.InvalidObject, "Trust archive keys must be an array.");
            }

            var keys = new List<VdoTrustedKey>();
            foreach (var element in keysElement.EnumerateArray())
            {
                var key = RequireObject(element);
                RequireExactFields(key, format == VdoTrustArchive.FormatV1 ? KeyFieldsV1 : KeyFieldsV2);
                var validTo = NullableString(key, "valid_to");
                var compromisedFrom = format == VdoTrustArchive.FormatV2
                    ? NullableString(key, "compromised_from")
                    : null;
                keys.Add(new VdoTrustedKey(
                    RequireString(key, "key_id"),
                    RequireString(key, "suite"),
                    RequireString(key, "public_key"),
                    RequireString(key, "role"),
                    RequireString(key, "network"),
                    VdoTime.Parse(RequireString(key, "valid_from")),
                    validTo is null ? null : VdoTime.Parse(validTo),
                    NullableString(key, "successor"),
                    compromisedFrom is null ? null : VdoTime.Parse(compromisedFrom)));
            }

            return new VdoTrustArchive(version, keys, registry, format);
        }
        catch (VdoFormatException)
        {
            throw;
        }
        catch (JsonException exception)
        {
            throw new VdoFormatException(VdoErrorCodes.InvalidObject, "Trust archive JSON is invalid.", exception);
        }
        catch (InvalidOperationException exception)
        {
            throw new VdoFormatException(
                VdoErrorCodes.InvalidObject,
                "Trust archive JSON strings must contain valid Unicode scalar values.",
                exception);
        }
    }

    public static VdoTrustArchive Deserialize(string json, VdoSignatureSuiteRegistry? registry = null) =>
        Deserialize(System.Text.Encoding.UTF8.GetBytes(json), registry);

    public static byte[] Serialize(VdoTrustArchive archive, bool indented = false)
    {
        ArgumentNullException.ThrowIfNull(archive);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = indented }))
        {
            writer.WriteStartObject();
            writer.WriteString("format", archive.Format);
            writer.WriteNumber("version", archive.Version);
            writer.WriteStartArray("keys");
            foreach (var key in archive.Keys)
            {
                writer.WriteStartObject();
                writer.WriteString("key_id", key.KeyId);
                writer.WriteString("suite", key.Suite);
                writer.WriteString("public_key", key.PublicKey);
                writer.WriteString("role", key.Role);
                writer.WriteString("network", key.Network);
                writer.WriteString("valid_from", VdoTime.Format(key.ValidFrom));
                if (key.ValidTo is null)
                {
                    writer.WriteNull("valid_to");
                }
                else
                {
                    writer.WriteString("valid_to", VdoTime.Format(key.ValidTo.Value));
                }

                if (key.Successor is null)
                {
                    writer.WriteNull("successor");
                }
                else
                {
                    writer.WriteString("successor", key.Successor);
                }

                if (archive.Format == VdoTrustArchive.FormatV2)
                {
                    if (key.CompromisedFrom is null)
                    {
                        writer.WriteNull("compromised_from");
                    }
                    else
                    {
                        writer.WriteString("compromised_from", VdoTime.Format(key.CompromisedFrom.Value));
                    }
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        var bytes = stream.ToArray();
        if (indented)
        {
            bytes = System.Text.Encoding.UTF8.GetBytes(System.Text.Encoding.UTF8.GetString(bytes).Replace("\r\n", "\n", StringComparison.Ordinal));
        }

        _ = Deserialize(bytes);
        return bytes;
    }

    private static JsonElement RequireObject(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new VdoFormatException(VdoErrorCodes.InvalidObject, "Expected a JSON object in the trust archive.");
        }

        return element;
    }

    private static JsonElement Required(JsonElement value, string name) =>
        value.TryGetProperty(name, out var element)
            ? element
            : throw new VdoFormatException(VdoErrorCodes.InvalidObject, $"Missing trust archive field: {name}");

    private static string RequireString(JsonElement value, string name)
    {
        var element = Required(value, name);
        if (element.ValueKind != JsonValueKind.String)
        {
            throw new VdoFormatException(VdoErrorCodes.InvalidObject, $"Trust archive field {name} must be a string.");
        }

        return element.GetString()!;
    }

    private static string? NullableString(JsonElement value, string name)
    {
        var element = Required(value, name);
        return element.ValueKind switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.String => element.GetString(),
            _ => throw new VdoFormatException(VdoErrorCodes.InvalidObject, $"Trust archive field {name} must be a string or null."),
        };
    }

    private static void RequireExactFields(JsonElement value, string[] expected)
    {
        var actual = value.EnumerateObject().Select(property => property.Name).ToArray();
        if (actual.Length != expected.Length || actual.Any(name => !expected.Contains(name, StringComparer.Ordinal)))
        {
            throw new VdoFormatException(VdoErrorCodes.InvalidObject, "Trust archive fields must exactly match the declared format schema.");
        }
    }

    private static void RejectDuplicates(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name))
                {
                    throw new VdoFormatException(VdoErrorCodes.InvalidObject, $"Duplicate JSON field: {property.Name}");
                }

                RejectDuplicates(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in element.EnumerateArray())
            {
                RejectDuplicates(child);
            }
        }
    }
}
