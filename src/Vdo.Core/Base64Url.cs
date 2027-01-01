// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

namespace Vdo.Core;

public static class Base64Url
{
    public static string Encode(ReadOnlySpan<byte> value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] Decode(string value, string errorCode = VdoErrorCodes.InvalidObject)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length == 0 || value.Length % 4 == 1 || value.Any(c =>
                !(c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_')))
        {
            throw new VdoFormatException(errorCode, "Value is not canonical base64url without padding.");
        }

        try
        {
            var base64 = value.Replace('-', '+').Replace('_', '/');
            base64 += new string('=', (4 - base64.Length % 4) % 4);
            var bytes = Convert.FromBase64String(base64);
            if (!string.Equals(Encode(bytes), value, StringComparison.Ordinal))
            {
                throw new VdoFormatException(errorCode, "Value has non-canonical base64url trailing bits.");
            }

            return bytes;
        }
        catch (FormatException exception)
        {
            throw new VdoFormatException(errorCode, "Value is not valid base64url.", exception);
        }
    }

    public static byte[] DecodeHash(string value, string errorCode = VdoErrorCodes.InvalidObject)
    {
        var bytes = Decode(value, errorCode);
        if (bytes.Length != 32)
        {
            throw new VdoFormatException(errorCode, "A sha-256 hash must contain exactly 32 bytes.");
        }

        return bytes;
    }
}
