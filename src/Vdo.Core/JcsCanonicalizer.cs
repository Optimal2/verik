// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Vdo.Core;

/// <summary>RFC 8785 JSON Canonicalization Scheme (JCS).</summary>
public static class JcsCanonicalizer
{
    public static byte[] CanonicalizeUtf8(ReadOnlySpan<byte> utf8Json)
    {
        using var document = StrictJson.Parse(utf8Json, VdoErrorCodes.InvalidObject);
        return Canonicalize(document.RootElement);
    }

    public static byte[] Canonicalize(JsonElement value)
    {
        using var output = new MemoryStream();
        WriteJsonElement(value, output);
        return output.ToArray();
    }

    internal static byte[] CanonicalizeValue(object? value)
    {
        using var output = new MemoryStream();
        WriteValue(value, output);
        return output.ToArray();
    }

    private static void WriteValue(object? value, Stream output)
    {
        switch (value)
        {
            case null:
                WriteAscii(output, "null");
                break;
            case JsonElement element:
                WriteJsonElement(element, output);
                break;
            case string text:
                WriteString(text, output);
                break;
            case bool boolean:
                WriteAscii(output, boolean ? "true" : "false");
                break;
            case int integer:
                WriteAscii(output, integer.ToString(CultureInfo.InvariantCulture));
                break;
            case long integer:
                WriteAscii(output, integer.ToString(CultureInfo.InvariantCulture));
                break;
            case double number:
                WriteAscii(output, NumberToString(number));
                break;
            case IReadOnlyDictionary<string, object?> dictionary:
                WriteProperties(dictionary.Select(pair => new KeyValuePair<string, object?>(pair.Key, pair.Value)), output);
                break;
            case IEnumerable<KeyValuePair<string, object?>> properties:
                WriteProperties(properties, output);
                break;
            case IEnumerable<object?> items:
                WriteArray(items, output);
                break;
            default:
                throw new VdoFormatException(VdoErrorCodes.InvalidObject, $"Unsupported canonical value type: {value.GetType().FullName}.");
        }
    }

    private static void WriteJsonElement(JsonElement value, Stream output)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                WriteProperties(value.EnumerateObject().Select(property =>
                    new KeyValuePair<string, object?>(property.Name, property.Value)), output);
                break;
            case JsonValueKind.Array:
                WriteArray(value.EnumerateArray().Select(item => (object?)item), output);
                break;
            case JsonValueKind.String:
                WriteString(value.GetString()!, output);
                break;
            case JsonValueKind.Number:
                double number;
                try
                {
                    number = value.GetDouble();
                }
                catch (FormatException exception)
                {
                    throw new VdoFormatException(VdoErrorCodes.InvalidObject, "JSON number is outside the IEEE 754 binary64 range.", exception);
                }

                WriteAscii(output, NumberToString(number));
                break;
            case JsonValueKind.True:
                WriteAscii(output, "true");
                break;
            case JsonValueKind.False:
                WriteAscii(output, "false");
                break;
            case JsonValueKind.Null:
                WriteAscii(output, "null");
                break;
            default:
                throw new VdoFormatException(VdoErrorCodes.InvalidObject, "Undefined JSON values cannot be canonicalised.");
        }
    }

    private static void WriteProperties(IEnumerable<KeyValuePair<string, object?>> properties, Stream output)
    {
        var ordered = properties.OrderBy(property => property.Key, StringComparer.Ordinal).ToArray();
        for (var index = 1; index < ordered.Length; index++)
        {
            if (string.Equals(ordered[index - 1].Key, ordered[index].Key, StringComparison.Ordinal))
            {
                throw new VdoFormatException(VdoErrorCodes.InvalidObject, "Duplicate JSON properties are not allowed.");
            }
        }

        WriteAscii(output, "{");
        for (var index = 0; index < ordered.Length; index++)
        {
            if (index > 0)
            {
                WriteAscii(output, ",");
            }

            WriteString(ordered[index].Key, output);
            WriteAscii(output, ":");
            WriteValue(ordered[index].Value, output);
        }

        WriteAscii(output, "}");
    }

    private static void WriteArray(IEnumerable<object?> items, Stream output)
    {
        WriteAscii(output, "[");
        var first = true;
        foreach (var item in items)
        {
            if (!first)
            {
                WriteAscii(output, ",");
            }

            WriteValue(item, output);
            first = false;
        }

        WriteAscii(output, "]");
    }

    private static void WriteString(string value, Stream output)
    {
        StrictJson.ValidateUnicode(value, VdoErrorCodes.InvalidObject);
        WriteAscii(output, "\"");
        var unescaped = new StringBuilder();
        foreach (var character in value)
        {
            string? escape = character switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\b' => "\\b",
                '\t' => "\\t",
                '\n' => "\\n",
                '\f' => "\\f",
                '\r' => "\\r",
                _ when character < 0x20 => "\\u" + ((int)character).ToString("x4", CultureInfo.InvariantCulture),
                _ => null,
            };
            if (escape is null)
            {
                unescaped.Append(character);
                continue;
            }

            Flush(unescaped, output);
            WriteAscii(output, escape);
        }

        Flush(unescaped, output);
        WriteAscii(output, "\"");
    }

    private static void Flush(StringBuilder value, Stream output)
    {
        if (value.Length == 0)
        {
            return;
        }

        var bytes = Encoding.UTF8.GetBytes(value.ToString());
        output.Write(bytes, 0, bytes.Length);
        value.Clear();
    }

    private static void WriteAscii(Stream output, string value)
    {
        var bytes = Encoding.ASCII.GetBytes(value);
        output.Write(bytes, 0, bytes.Length);
    }

    internal static string NumberToString(double value)
    {
        if (!double.IsFinite(value))
        {
            throw new VdoFormatException(VdoErrorCodes.InvalidObject, "NaN and infinite numbers are not allowed.");
        }

        if (value == 0)
        {
            return "0";
        }

        var negative = value < 0;
        var roundTrip = Math.Abs(value).ToString("R", CultureInfo.InvariantCulture);
        var exponentMarker = roundTrip.IndexOfAny(['E', 'e']);
        var mantissa = exponentMarker < 0 ? roundTrip : roundTrip[..exponentMarker];
        var explicitExponent = exponentMarker < 0
            ? 0
            : int.Parse(roundTrip[(exponentMarker + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        var decimalPoint = mantissa.IndexOf('.');
        var decimalPosition = decimalPoint < 0 ? mantissa.Length : decimalPoint;
        var digits = mantissa.Replace(".", string.Empty, StringComparison.Ordinal);
        var leadingZeros = digits.TakeWhile(character => character == '0').Count();
        digits = digits[leadingZeros..];
        var n = decimalPosition + explicitExponent - leadingZeros;
        digits = digits.TrimEnd('0');
        if (digits.Length == 0)
        {
            return "0";
        }

        string result;
        if (digits.Length <= n && n <= 21)
        {
            result = digits + new string('0', n - digits.Length);
        }
        else if (0 < n && n <= 21)
        {
            result = digits.Insert(n, ".");
        }
        else if (-6 < n && n <= 0)
        {
            result = "0." + new string('0', -n) + digits;
        }
        else
        {
            var scientificExponent = n - 1;
            result = digits.Length == 1 ? digits : digits.Insert(1, ".");
            result += "e" + (scientificExponent >= 0 ? "+" : string.Empty) +
                      scientificExponent.ToString(CultureInfo.InvariantCulture);
        }

        return negative ? "-" + result : result;
    }
}
