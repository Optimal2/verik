// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text.Json;

namespace Vdo.Core;

internal static class StrictJson
{
    internal static JsonDocument Parse(ReadOnlySpan<byte> utf8Json, string errorCode)
    {
        if (utf8Json.Length == 0 || utf8Json.Length > VdoConstants.MaxJsonBytes)
        {
            throw new VdoFormatException(errorCode, $"JSON input must contain 1 to {VdoConstants.MaxJsonBytes} bytes.");
        }

        if (utf8Json.Length >= 3 && utf8Json[0] == 0xef && utf8Json[1] == 0xbb && utf8Json[2] == 0xbf)
        {
            throw new VdoFormatException(errorCode, "UTF-8 BOM is not allowed.");
        }

        try
        {
            var document = JsonDocument.Parse(utf8Json.ToArray(), new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = VdoConstants.MaxJsonDepth,
            });
            ValidateElement(document.RootElement, errorCode);
            return document;
        }
        catch (VdoFormatException)
        {
            throw;
        }
        catch (JsonException exception)
        {
            throw new VdoFormatException(errorCode, "Input is not one strict JSON value.", exception);
        }
        catch (FormatException exception)
        {
            throw new VdoFormatException(errorCode, "JSON number is outside the supported binary64 range.", exception);
        }
        catch (InvalidOperationException exception)
        {
            throw new VdoFormatException(errorCode, "JSON strings must contain valid Unicode scalar values.", exception);
        }
    }

    internal static void ValidateUnicode(string value, string errorCode)
    {
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (char.IsHighSurrogate(character))
            {
                if (++index >= value.Length || !char.IsLowSurrogate(value[index]))
                {
                    throw new VdoFormatException(errorCode, "JSON strings must contain valid Unicode scalar values.");
                }
            }
            else if (char.IsLowSurrogate(character))
            {
                throw new VdoFormatException(errorCode, "JSON strings must contain valid Unicode scalar values.");
            }
        }
    }

    private static void ValidateElement(JsonElement element, string errorCode)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    ValidateUnicode(property.Name, errorCode);
                    if (property.Name.Length > VdoConstants.MaxJsonStringLength)
                    {
                        throw new VdoFormatException(errorCode, "A JSON property name exceeds the format string limit.");
                    }

                    if (!names.Add(property.Name))
                    {
                        throw new VdoFormatException(errorCode, $"Duplicate JSON property '{property.Name}' is not allowed.");
                    }

                    ValidateElement(property.Value, errorCode);
                }

                break;
            case JsonValueKind.Array:
                if (element.GetArrayLength() > VdoConstants.MaxJsonArrayItems)
                {
                    throw new VdoFormatException(errorCode, "A JSON array exceeds the format item limit.");
                }

                foreach (var item in element.EnumerateArray())
                {
                    ValidateElement(item, errorCode);
                }

                break;
            case JsonValueKind.String:
                var text = element.GetString()!;
                ValidateUnicode(text, errorCode);
                if (text.Length > VdoConstants.MaxJsonStringLength)
                {
                    throw new VdoFormatException(errorCode, "A JSON string exceeds the format length limit.");
                }

                break;
            case JsonValueKind.Number:
                var number = element.GetDouble();
                if (!double.IsFinite(number))
                {
                    throw new VdoFormatException(errorCode, "NaN, infinity and numbers outside binary64 range are not allowed.");
                }

                break;
        }
    }
}
