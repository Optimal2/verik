// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

namespace Vdo.Demo.Tests;

internal static class DemoPostgreSqlAvailability
{
    private static readonly Lazy<(bool Available, string Reason)> Location = new(Locate);

    internal static bool IsAvailable => Location.Value.Available;

    internal static string UnavailableReason => Location.Value.Reason;

    private static (bool, string) Locate()
    {
        var configured = Environment.GetEnvironmentVariable("VDO_PG_BIN");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return ContainsBinaries(configured)
                ? (true, string.Empty)
                : (false, $"VDO_PG_BIN is set to '{configured}', but initdb and pg_ctl were not found there. The PostgreSQL demo pass-through test is skipped; it is not counted as passed.");
        }

        if (OperatingSystem.IsWindows())
        {
            const string windowsDefault = @"C:\Program Files\PostgreSQL\18\bin";
            if (ContainsBinaries(windowsDefault))
            {
                return (true, string.Empty);
            }
        }
        else
        {
            foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                         .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                if (ContainsBinaries(directory))
                {
                    return (true, string.Empty);
                }
            }
        }

        return (false, "PostgreSQL test binaries were not found. Set VDO_PG_BIN to a directory containing initdb and pg_ctl. The PostgreSQL demo pass-through test is skipped; it is not counted as passed.");
    }

    private static bool ContainsBinaries(string directory)
    {
        var suffix = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
        return File.Exists(Path.Combine(directory, $"initdb{suffix}")) &&
            File.Exists(Path.Combine(directory, $"pg_ctl{suffix}"));
    }
}
