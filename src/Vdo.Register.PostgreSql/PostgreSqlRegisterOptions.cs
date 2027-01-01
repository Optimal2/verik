// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

namespace Vdo.Register.PostgreSql;

/// <summary>Bounded retry and timeout settings for the PostgreSQL register adapter.</summary>
public sealed record PostgreSqlRegisterOptions
{
    /// <summary>Total write attempts, including the first attempt. Must be between 1 and 8.</summary>
    public int MaxWriteAttempts { get; init; } = 4;

    /// <summary>Delay before the first retry. Later delays double, up to eight times this value.</summary>
    public TimeSpan RetryBaseDelay { get; init; } = TimeSpan.FromMilliseconds(25);

    /// <summary>Timeout applied to each database command.</summary>
    public int CommandTimeoutSeconds { get; init; } = 30;

    internal void Validate()
    {
        if (MaxWriteAttempts is < 1 or > 8)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxWriteAttempts), "MaxWriteAttempts must be between 1 and 8.");
        }

        if (RetryBaseDelay < TimeSpan.Zero || RetryBaseDelay > TimeSpan.FromSeconds(10))
        {
            throw new ArgumentOutOfRangeException(nameof(RetryBaseDelay), "RetryBaseDelay must be between zero and ten seconds.");
        }

        if (CommandTimeoutSeconds is < 1 or > 300)
        {
            throw new ArgumentOutOfRangeException(nameof(CommandTimeoutSeconds), "CommandTimeoutSeconds must be between 1 and 300.");
        }
    }
}
