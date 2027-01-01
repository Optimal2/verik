// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Globalization;

namespace Vdo.Core;

public static class VdoTime
{
    private const string TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    public static string Format(DateTimeOffset value)
    {
        if (value.Offset != TimeSpan.Zero)
        {
            throw new VdoFormatException(VdoErrorCodes.InvalidObject, "Timestamp must be in UTC.");
        }

        return value.ToString(TimestampFormat, CultureInfo.InvariantCulture);
    }

    public static DateTimeOffset Parse(string value, string errorCode = VdoErrorCodes.InvalidObject)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length != 24 || !DateTime.TryParseExact(
                value,
                TimestampFormat,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed))
        {
            throw new VdoFormatException(errorCode, "Timestamp must use RFC 3339 UTC form with exactly three fractional digits.");
        }

        return new DateTimeOffset(DateTime.SpecifyKind(parsed, DateTimeKind.Utc), TimeSpan.Zero);
    }
}
