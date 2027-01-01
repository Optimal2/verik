// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Diagnostics;
using System.Globalization;
using System.Text;
using NpgsqlTypes;
using Vdo.Register.PostgreSql.Tests;

namespace Vdo.Acceptance.Tests.Samlad;

internal sealed class PostgreSqlBackupFactAttribute : FactAttribute
{
    public PostgreSqlBackupFactAttribute()
    {
        if (!PostgreSqlAvailability.IsAvailable)
        {
            Skip = PostgreSqlAvailability.UnavailableReason;
            return;
        }

        var suffix = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
        var directory = PostgreSqlAvailability.BinaryDirectory!;
        if (!File.Exists(Path.Combine(directory, "pg_dump" + suffix)) ||
            !File.Exists(Path.Combine(directory, "pg_restore" + suffix)))
        {
            Skip = "PostgreSQL backup binaries were not found. Set VDO_PG_BIN to a directory containing initdb, pg_ctl, pg_dump and pg_restore; the restore acceptance is skipped.";
        }
    }
}

internal static class SamladPostgreSql
{
    internal static async Task RunDatabaseAsync(
        PostgreSqlClusterFixture cluster,
        Func<PostgreSqlClusterFixture, PostgreSqlTestDatabase, Task> body)
    {
        await using var database = await PostgreSqlTestDatabase.CreateAsync(cluster);
        await body(cluster, database);
    }

    internal static async Task RunAsync(
        Func<PostgreSqlClusterFixture, PostgreSqlTestDatabase, Task> body,
        bool clusterStopsDuringBody = false)
    {
        var cluster = new PostgreSqlClusterFixture();
        await cluster.InitializeAsync();
        PostgreSqlTestDatabase? database = null;
        try
        {
            database = await PostgreSqlTestDatabase.CreateAsync(cluster);
            await body(cluster, database);
        }
        finally
        {
            if (database is not null && !clusterStopsDuringBody)
            {
                await database.DisposeAsync();
            }
            await cluster.DisposeAsync();
        }
    }

    internal static async Task<string> CreateEmptyDatabaseAsync(PostgreSqlClusterFixture cluster)
    {
        var name = $"vdo_restore_{Guid.NewGuid():N}";
        await using var administrator = await cluster.OpenSuperuserAsync("postgres");
        await using var create = administrator.CreateCommand();
        create.CommandText = $"CREATE DATABASE {name};";
        _ = await create.ExecuteNonQueryAsync();
        return name;
    }

    internal static async Task DropDatabaseAsync(PostgreSqlClusterFixture cluster, string name)
    {
        await using var administrator = await cluster.OpenSuperuserAsync("postgres");
        await using var drop = administrator.CreateCommand();
        drop.CommandText = $"DROP DATABASE IF EXISTS {name} WITH (FORCE);";
        _ = await drop.ExecuteNonQueryAsync();
    }

    internal static async Task BackupAsync(
        PostgreSqlClusterFixture cluster,
        string database,
        string destination)
    {
        await RunBinaryAsync(
            "pg_dump",
            cluster,
            database,
            ["--format=custom", "--file", destination]);
        Assert.True(new FileInfo(destination).Length > 0, "pg_dump must create a non-empty backup.");
    }

    internal static async Task RestoreBackupAsync(
        PostgreSqlClusterFixture target,
        string emptyDatabase,
        string backupPath)
    {
        // pg_dump excludes cluster-global roles; the two NOLOGIN roles must precede ownership restore.
        await using (var postgres = await target.OpenSuperuserAsync("postgres"))
        await using (var roles = postgres.CreateCommand())
        {
            roles.CommandText = """
                DO $p11$
                BEGIN
                    IF NOT EXISTS (SELECT FROM pg_catalog.pg_roles WHERE rolname = 'vdo_owner') THEN
                        CREATE ROLE vdo_owner NOLOGIN;
                    END IF;
                    IF NOT EXISTS (SELECT FROM pg_catalog.pg_roles WHERE rolname = 'vdo_app') THEN
                        CREATE ROLE vdo_app NOLOGIN;
                    END IF;
                END $p11$;
                """;
            _ = await roles.ExecuteNonQueryAsync();
        }
        await RunBinaryAsync("pg_restore", target, emptyDatabase, ["--exit-on-error", backupPath]);
        await using var administrator = await target.OpenSuperuserAsync(emptyDatabase);
        await using var grant = administrator.CreateCommand();
        grant.CommandText = $"GRANT vdo_app TO {PostgreSqlClusterFixture.ApplicationLoginName};";
        _ = await grant.ExecuteNonQueryAsync();
    }

    internal static async Task<long> CountEventsAsync(PostgreSqlClusterFixture cluster, string database)
    {
        await using var connection = await cluster.OpenSuperuserAsync(database);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM vdo.vdo_events;";
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task RunBinaryAsync(
        string executable,
        PostgreSqlClusterFixture cluster,
        string database,
        IReadOnlyList<string> additionalArguments)
    {
        var suffix = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
        var path = Path.Combine(PostgreSqlAvailability.BinaryDirectory!, executable + suffix);
        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        start.ArgumentList.Add("--host");
        start.ArgumentList.Add(System.Net.IPAddress.Loopback.ToString());
        start.ArgumentList.Add("--port");
        start.ArgumentList.Add(cluster.Port.ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add("--username");
        start.ArgumentList.Add(PostgreSqlClusterFixture.SuperuserName);
        start.ArgumentList.Add("--dbname");
        start.ArgumentList.Add(database);
        foreach (var argument in additionalArguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {path}.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            throw new TimeoutException($"{executable} did not finish within 60 seconds.");
        }

        var standardOutput = await output;
        var standardError = await error;
        Assert.True(process.ExitCode == 0, $"{executable} failed ({process.ExitCode}): {standardOutput}{standardError}");
    }
}
