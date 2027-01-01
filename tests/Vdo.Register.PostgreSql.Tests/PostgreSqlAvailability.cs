// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

namespace Vdo.Register.PostgreSql.Tests;

internal static class PostgreSqlAvailability
{
    private static readonly Lazy<(string? BinaryDirectory, string? UnavailableReason)> Location = new(Locate);

    public static bool IsAvailable => Location.Value.UnavailableReason is null;

    public static string? BinaryDirectory => Location.Value.BinaryDirectory;

    public static string UnavailableReason => Location.Value.UnavailableReason
        ?? "PostgreSQL binaries are available.";

    private static (string?, string?) Locate()
    {
        var configured = Environment.GetEnvironmentVariable("VDO_PG_BIN");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return ContainsBinaries(configured)
                ? (configured, null)
                : (null, $"VDO_PG_BIN is set to '{configured}', but initdb and pg_ctl were not found there. Set VDO_PG_BIN to a valid PostgreSQL bin directory.");
        }

        if (OperatingSystem.IsWindows())
        {
            const string windowsDefault = @"C:\Program Files\PostgreSQL\18\bin";
            if (ContainsBinaries(windowsDefault))
            {
                return (windowsDefault, null);
            }
        }
        else
        {
            foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                         .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                if (ContainsBinaries(directory))
                {
                    return (directory, null);
                }
            }
        }

        return (null, "PostgreSQL test binaries were not found. Set VDO_PG_BIN to a directory containing initdb and pg_ctl. The adapter tests are skipped; no existing server is used.");
    }

    private static bool ContainsBinaries(string directory)
    {
        var suffix = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
        return File.Exists(Path.Combine(directory, $"initdb{suffix}"))
            && File.Exists(Path.Combine(directory, $"pg_ctl{suffix}"));
    }
}
