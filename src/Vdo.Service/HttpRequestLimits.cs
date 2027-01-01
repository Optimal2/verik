// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Globalization;
using Vdo.Core;

namespace Vdo.Service;

internal sealed record HttpRequestLimits(
    int MaxBodyBytes,
    int MaxJsonDepth,
    int MaxStringLength,
    int MaxCollectionSize,
    int TimeoutSeconds)
{
    internal const int DefaultMaxBodyBytes = VdoConstants.MaxJsonBytes;
    internal const int DefaultMaxJsonDepth = VdoConstants.MaxJsonDepth;
    internal const int DefaultMaxStringLength = 64 * 1024;
    internal const int DefaultMaxCollectionSize = 1024;
    internal const int DefaultTimeoutSeconds = 30;

    internal static HttpRequestLimits Load(IConfiguration configuration)
    {
        var limits = new HttpRequestLimits(
            Read(configuration, "MaxBodyBytes", DefaultMaxBodyBytes),
            Read(configuration, "MaxJsonDepth", DefaultMaxJsonDepth),
            Read(configuration, "MaxStringLength", DefaultMaxStringLength),
            Read(configuration, "MaxCollectionSize", DefaultMaxCollectionSize),
            Read(configuration, "TimeoutSeconds", DefaultTimeoutSeconds));
        if (limits.MaxBodyBytes is < 1 || limits.MaxBodyBytes > DefaultMaxBodyBytes ||
            limits.MaxJsonDepth is < 1 || limits.MaxJsonDepth > DefaultMaxJsonDepth ||
            limits.MaxStringLength is < 1 || limits.MaxStringLength > 1024 * 1024 ||
            limits.MaxCollectionSize is < 1 || limits.MaxCollectionSize > VdoConstants.MaxHistoryLength ||
            limits.TimeoutSeconds is < 1 or > 300)
        {
            throw Invalid();
        }

        return limits;
    }

    private static int Read(IConfiguration configuration, string name, int defaultValue)
    {
        var text = configuration["HttpLimits:" + name];
        if (string.IsNullOrEmpty(text))
        {
            return defaultValue;
        }

        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
        {
            throw Invalid();
        }

        return value;
    }

    private static ServiceConfigurationException Invalid() => new(
        "VDO_CONFIG_HTTP_LIMIT_INVALID",
        "HTTP request limits must be positive canonical integers within their documented bounds.");
}

internal static class ServiceErrorCodes
{
    internal const string UnsupportedMediaType = "unsupported_media_type";
}
