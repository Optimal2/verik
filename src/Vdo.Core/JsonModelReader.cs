// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Globalization;
using System.Text.Json;

namespace Vdo.Core;

internal static class JsonModelReader
{
    internal static VdoObject ReadObject(JsonElement root)
    {
        RequireFormat(root, VdoConstants.ObjectFormat, VdoErrorCodes.InvalidObject);
        var fields = new Fields(root, VdoErrorCodes.InvalidObject,
            "format", "object_id", "issuer", "owner", "created_at", "claims", "payload", "register", "hash_algorithm", "issuer_signature");
        return new VdoObject(
            fields.String("format"),
            fields.Guid("object_id"),
            ReadKeyReference(fields.Object("issuer"), VdoErrorCodes.InvalidObject),
            ReadKeyReference(fields.Object("owner"), VdoErrorCodes.InvalidObject),
            fields.Timestamp("created_at"),
            fields.Object("claims").Clone(),
            fields.NullableObject("payload") is { } payload ? ReadPayload(payload) : null,
            ReadRegister(fields.Object("register")),
            fields.String("hash_algorithm"),
            ReadSignature(fields.Object("issuer_signature"), VdoErrorCodes.InvalidObject));
    }

    internal static VdoHistoryEvent ReadEvent(JsonElement root)
    {
        var versionFields = new Fields(root, VdoErrorCodes.InvalidEvent,
            "event_version", "sequence", "operation", "object_id", "object_hash", "previous_hash", "actor", "recipient", "occurred_at", "reason", "event_hash", "signatures");
        var version = versionFields.Integer("event_version");
        if (version != VdoConstants.EventVersion)
        {
            throw new VdoFormatException(VdoErrorCodes.UnsupportedVersion, "The history event version is not supported.");
        }

        return new VdoHistoryEvent(
            checked((int)version),
            versionFields.Integer("sequence"),
            versionFields.String("operation"),
            versionFields.Guid("object_id"),
            versionFields.String("object_hash"),
            versionFields.NullableString("previous_hash"),
            ReadKeyReference(versionFields.Object("actor"), VdoErrorCodes.InvalidEvent),
            versionFields.NullableObject("recipient") is { } recipient ? ReadKeyReference(recipient, VdoErrorCodes.InvalidEvent) : null,
            versionFields.Timestamp("occurred_at"),
            versionFields.NullableObject("reason") is { } reason ? ReadReason(reason) : null,
            versionFields.String("event_hash"),
            versionFields.Array("signatures").EnumerateArray().Select(item => ReadSignature(item, VdoErrorCodes.InvalidEvent)).ToArray());
    }

    internal static VdoProof ReadProof(JsonElement root)
    {
        RequireFormat(root, VdoConstants.ProofFormat, VdoErrorCodes.InvalidObject);
        var fields = new Fields(root, VdoErrorCodes.InvalidObject,
            "format", "proof_id", "exported_at", "object", "history", "head", "receipts", "exporter", "proof_hash", "proof_signature");
        return new VdoProof(
            fields.String("format"),
            fields.Guid("proof_id"),
            fields.Timestamp("exported_at"),
            ReadObject(fields.Object("object")),
            fields.Array("history").EnumerateArray().Select(ReadEvent).ToArray(),
            ReadHead(fields.Object("head")),
            fields.Array("receipts").EnumerateArray().Select(ReadReceipt).ToArray(),
            ReadKeyReference(fields.Object("exporter"), VdoErrorCodes.InvalidObject),
            fields.String("proof_hash"),
            ReadSignature(fields.Object("proof_signature"), VdoErrorCodes.InvalidObject));
    }

    internal static VdoReceipt ReadReceipt(JsonElement root)
    {
        var fields = new Fields(root, VdoErrorCodes.InvalidObject,
            "track", "network", "protocol_version", "object_id", "event_hash", "sequence", "role", "status", "observed_at", "details", "receipt_hash", "receipt_signature");
        return new VdoReceipt(
            fields.String("track"),
            fields.String("network"),
            fields.String("protocol_version"),
            fields.Guid("object_id"),
            fields.String("event_hash"),
            fields.Integer("sequence"),
            fields.String("role"),
            fields.String("status"),
            fields.Timestamp("observed_at"),
            fields.Object("details").Clone(),
            fields.String("receipt_hash"),
            ReadSignature(fields.Object("receipt_signature"), VdoErrorCodes.InvalidObject));
    }

    private static VdoHead ReadHead(JsonElement root)
    {
        var fields = new Fields(root, VdoErrorCodes.InvalidObject, "sequence", "event_hash", "state", "owner");
        return new VdoHead(
            fields.Integer("sequence"),
            fields.String("event_hash"),
            fields.String("state"),
            ReadKeyReference(fields.Object("owner"), VdoErrorCodes.InvalidObject));
    }

    private static KeyReference ReadKeyReference(JsonElement root, string errorCode)
    {
        var fields = new Fields(root, errorCode, "key_id", "suite", "public_key");
        return new KeyReference(fields.String("key_id"), fields.String("suite"), fields.String("public_key"));
    }

    private static Signature ReadSignature(JsonElement root, string errorCode)
    {
        var fields = new Fields(root, errorCode, "suite", "key_id", "value");
        return new Signature(fields.String("suite"), fields.String("key_id"), fields.String("value"));
    }

    private static PayloadReference ReadPayload(JsonElement root)
    {
        var fields = new Fields(root, VdoErrorCodes.InvalidObject, "media_type", "digest", "size_bytes");
        var digestFields = new Fields(fields.Object("digest"), VdoErrorCodes.InvalidObject, "algorithm", "value");
        return new PayloadReference(
            fields.String("media_type"),
            new Digest(digestFields.String("algorithm"), digestFields.String("value")),
            fields.Integer("size_bytes"));
    }

    private static RegisterReference ReadRegister(JsonElement root)
    {
        var fields = new Fields(root, VdoErrorCodes.InvalidObject, "track", "network", "protocol_version");
        return new RegisterReference(fields.String("track"), fields.String("network"), fields.String("protocol_version"));
    }

    private static EventReason ReadReason(JsonElement root)
    {
        var fields = new Fields(root, VdoErrorCodes.InvalidEvent, "code", "text");
        return new EventReason(fields.String("code"), fields.NullableString("text"));
    }

    private static void RequireFormat(JsonElement root, string expected, string errorCode)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new VdoFormatException(errorCode, "A JSON object was expected.");
        }

        if (!root.TryGetProperty("format", out var format) || format.ValueKind != JsonValueKind.String)
        {
            throw new VdoFormatException(errorCode, "Required string JSON property 'format' is missing or invalid.");
        }

        if (!string.Equals(format.GetString(), expected, StringComparison.Ordinal))
        {
            throw new VdoFormatException(VdoErrorCodes.UnsupportedVersion, "The format version is not supported by this v1 reader.");
        }
    }

    private sealed class Fields
    {
        private readonly JsonElement _element;
        private readonly string _errorCode;

        internal Fields(JsonElement element, string errorCode, params string[] allowedFields)
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                throw new VdoFormatException(errorCode, "A JSON object was expected.");
            }

            _element = element;
            _errorCode = errorCode;
            var allowed = new HashSet<string>(allowedFields, StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!allowed.Contains(property.Name))
                {
                    throw new VdoFormatException(errorCode, $"Unknown JSON property '{property.Name}' is not allowed.");
                }
            }
        }

        internal JsonElement Required(string name)
        {
            if (!_element.TryGetProperty(name, out var value))
            {
                throw new VdoFormatException(_errorCode, $"Required JSON property '{name}' is missing.");
            }

            return value;
        }

        internal JsonElement Object(string name)
        {
            var value = Required(name);
            if (value.ValueKind != JsonValueKind.Object)
            {
                throw new VdoFormatException(_errorCode, $"JSON property '{name}' must be an object.");
            }

            return value;
        }

        internal JsonElement? NullableObject(string name)
        {
            var value = Required(name);
            if (value.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            if (value.ValueKind != JsonValueKind.Object)
            {
                throw new VdoFormatException(_errorCode, $"JSON property '{name}' must be an object or null.");
            }

            return value;
        }

        internal JsonElement Array(string name)
        {
            var value = Required(name);
            if (value.ValueKind != JsonValueKind.Array)
            {
                throw new VdoFormatException(_errorCode, $"JSON property '{name}' must be an array.");
            }

            return value;
        }

        internal string String(string name)
        {
            var value = Required(name);
            if (value.ValueKind != JsonValueKind.String)
            {
                throw new VdoFormatException(_errorCode, $"JSON property '{name}' must be a string.");
            }

            return value.GetString()!;
        }

        internal string? NullableString(string name)
        {
            var value = Required(name);
            return value.ValueKind switch
            {
                JsonValueKind.Null => null,
                JsonValueKind.String => value.GetString(),
                _ => throw new VdoFormatException(_errorCode, $"JSON property '{name}' must be a string or null."),
            };
        }

        internal Guid Guid(string name)
        {
            var value = String(name);
            if (!System.Guid.TryParseExact(value, "D", out var parsed) ||
                !string.Equals(parsed.ToString("D"), value, StringComparison.Ordinal))
            {
                throw new VdoFormatException(_errorCode, $"JSON property '{name}' must be a lowercase canonical UUID.");
            }

            return parsed;
        }

        internal DateTimeOffset Timestamp(string name) => VdoTime.Parse(String(name), _errorCode);

        internal long Integer(string name)
        {
            var value = Required(name);
            if (value.ValueKind != JsonValueKind.Number || !IsIntegerToken(value.GetRawText()) ||
                !value.TryGetInt64(out var parsed) || parsed < 0 || parsed > VdoConstants.MaxSafeInteger)
            {
                throw new VdoFormatException(_errorCode, $"JSON property '{name}' must be a non-negative safe integer token.");
            }

            return parsed;
        }

        private static bool IsIntegerToken(string token)
        {
            if (token.Length == 0 || token.IndexOfAny(['.', 'e', 'E']) >= 0 || token[0] == '+')
            {
                return false;
            }

            var start = token[0] == '-' ? 1 : 0;
            if (start == token.Length || token[start] == '0' && token.Length - start > 1)
            {
                return false;
            }

            for (var index = start; index < token.Length; index++)
            {
                if (!char.IsAsciiDigit(token[index]))
                {
                    return false;
                }
            }

            return true;
        }
    }
}
