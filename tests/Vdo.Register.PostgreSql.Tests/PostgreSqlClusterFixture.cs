// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Vdo.Register.PostgreSql.Tests;

public sealed class PostgreSqlClusterFixture : IAsyncLifetime
{
    public const string CollectionName = "Adapter throwaway PostgreSQL cluster";
    public const string SuperuserName = "vdo_adapter_test_superuser";
    public const string ApplicationLoginName = "vdo_adapter_test_app";

    private readonly string _applicationPassword = $"synthetic-{Guid.NewGuid():N}";
    private bool _started;

    public PostgreSqlClusterFixture()
    {
        var scratchRoot = Environment.GetEnvironmentVariable("VERIK_TEST_SCRATCH") ?? Path.GetTempPath();
        RootDirectory = Path.Combine(scratchRoot, $"vdo-postgresql-adapter-tests-{Guid.NewGuid():N}");
        Port = ReserveFreeLoopbackPort();
    }

    public string RootDirectory { get; }
    public int Port { get; }
    private string DataDirectory => Path.Combine(RootDirectory, "data");
    private string LogPath => Path.Combine(RootDirectory, "postgres.log");

    public async Task InitializeAsync()
    {
        if (!PostgreSqlAvailability.IsAvailable)
        {
            return;
        }

        Directory.CreateDirectory(RootDirectory);
        try
        {
            await RunAsync(
                "initdb",
                [
                    "-D", DataDirectory,
                    "--username", SuperuserName,
                    "--auth-local=trust",
                    "--auth-host=trust",
                    "--no-locale",
                    "--encoding=UTF8"
                ]);

            var hba = $"""
                # Only the synthetic test superuser uses trust authentication.
                local all {SuperuserName} trust
                host all {SuperuserName} 127.0.0.1/32 trust
                # Synthetic application logins must authenticate with SCRAM.
                local all all scram-sha-256
                host all all 127.0.0.1/32 scram-sha-256
                host all all ::1/128 reject

                """;
            await File.WriteAllTextAsync(Path.Combine(DataDirectory, "pg_hba.conf"), hba, new UTF8Encoding(false));

            var configuration = $"""

                listen_addresses = '127.0.0.1'
                port = {Port}
                fsync = off
                synchronous_commit = off
                full_page_writes = off
                """;
            if (!OperatingSystem.IsWindows())
            {
                configuration += $"\nunix_socket_directories = '{RootDirectory}'\n";
            }
            await File.AppendAllTextAsync(
                Path.Combine(DataDirectory, "postgresql.conf"), configuration, new UTF8Encoding(false));

            await StartAsync();
            await using var connection = await OpenSuperuserAsync("postgres");
            await using var command = connection.CreateCommand();
            command.CommandText = $"CREATE ROLE {ApplicationLoginName} LOGIN PASSWORD '{_applicationPassword}';";
            await command.ExecuteNonQueryAsync();
        }
        catch
        {
            await StopAndDeleteAsync();
            throw;
        }
    }

    public async Task DisposeAsync() => await StopAndDeleteAsync();

    public async Task RestartAsync()
    {
        await StopAsync("fast");
        await StartAsync();
    }

    public string ConnectionString(string database, bool application = false)
    {
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = IPAddress.Loopback.ToString(),
            Port = Port,
            Database = database,
            Username = application ? ApplicationLoginName : SuperuserName,
            SslMode = SslMode.Disable,
            Pooling = false,
            Timeout = 10,
            CommandTimeout = 60
        };
        if (application)
        {
            builder.Password = _applicationPassword;
        }
        return builder.ConnectionString;
    }

    public async Task<NpgsqlConnection> OpenSuperuserAsync(string database)
    {
        var connection = new NpgsqlConnection(ConnectionString(database));
        await connection.OpenAsync();
        return connection;
    }

    public async Task<NpgsqlConnection> OpenApplicationAsync(string database)
    {
        var connection = new NpgsqlConnection(ConnectionString(database, application: true));
        await connection.OpenAsync();
        return connection;
    }

    public async Task RunDatabaseBinaryAsync(
        string executable,
        string database,
        IReadOnlyList<string> arguments)
    {
        var allArguments = new List<string>
        {
            "--host", IPAddress.Loopback.ToString(),
            "--port", Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--username", SuperuserName,
            "--dbname", database,
        };
        allArguments.AddRange(arguments);
        await RunAsync(executable, allArguments);
    }

    private async Task StartAsync()
    {
        await RunAsync(
            "pg_ctl",
            ["-D", DataDirectory, "-l", LogPath, "-w", "-o", $"-F -p {Port}", "start"],
            captureOutput: false);
        _started = true;
    }

    private async Task StopAsync(string mode)
    {
        if (!_started)
        {
            return;
        }

        await RunAsync(
            "pg_ctl", ["-D", DataDirectory, "-m", mode, "-w", "stop"],
            throwOnError: false, captureOutput: false);
        _started = false;
    }

    private async Task StopAndDeleteAsync()
    {
        await StopAsync("immediate");
        if (!Directory.Exists(RootDirectory))
        {
            return;
        }

        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Directory.Delete(RootDirectory, recursive: true);
                return;
            }
            catch (IOException) when (attempt < 4)
            {
                await Task.Delay(100);
            }
            catch (UnauthorizedAccessException) when (attempt < 4)
            {
                await Task.Delay(100);
            }
        }
        Directory.Delete(RootDirectory, recursive: true);
    }

    private static async Task RunAsync(
        string executable,
        IReadOnlyList<string> arguments,
        bool throwOnError = true,
        bool captureOutput = true)
    {
        var path = Path.Combine(
            PostgreSqlAvailability.BinaryDirectory!,
            OperatingSystem.IsWindows() ? $"{executable}.exe" : executable);
        var startInfo = new ProcessStartInfo
        {
            FileName = path,
            UseShellExecute = false,
            RedirectStandardOutput = captureOutput,
            RedirectStandardError = captureOutput,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException($"Could not start PostgreSQL binary '{path}'.");
        }

        var standardOutput = captureOutput ? process.StandardOutput.ReadToEndAsync() : null;
        var standardError = captureOutput ? process.StandardError.ReadToEndAsync() : null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
            throw new TimeoutException($"PostgreSQL command did not finish within 60 seconds: {path}");
        }

        var stdout = standardOutput is null ? string.Empty : await standardOutput;
        var stderr = standardError is null ? string.Empty : await standardError;
        if (throwOnError && process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"PostgreSQL command failed ({process.ExitCode}): {path}\n{stdout}\n{stderr}");
        }
    }

    private static int ReserveFreeLoopbackPort()
    {
        while (true)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            if (port != 5432)
            {
                return port;
            }
        }
    }
}

[CollectionDefinition(PostgreSqlClusterFixture.CollectionName, DisableParallelization = true)]
public sealed class PostgreSqlCollectionDefinition : ICollectionFixture<PostgreSqlClusterFixture>;
