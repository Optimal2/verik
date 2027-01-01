// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace PostgresSchema.Tests;

public sealed class PostgresClusterFixture : IAsyncLifetime
{
    public const string CollectionName = "Throwaway PostgreSQL cluster";
    public const string SuperuserName = "vdo_test_superuser";
    public const string ApplicationLoginName = "vdo_test_app";

    private readonly string binaryDirectory;
    private readonly string applicationPassword = $"synthetic-{Guid.NewGuid():N}";
    private bool started;

    public PostgresClusterFixture()
    {
        binaryDirectory = LocateBinaryDirectory();
        string scratchRoot = Environment.GetEnvironmentVariable("VERIK_TEST_SCRATCH") ?? Path.GetTempPath();
        RootDirectory = Path.Combine(scratchRoot, $"vdo-postgresql-tests-{Guid.NewGuid():N}");
        Port = ReserveFreeLoopbackPort();
    }

    public string RootDirectory { get; }
    public int Port { get; }
    private string DataDirectory => Path.Combine(RootDirectory, "data");
    private string LogPath => Path.Combine(RootDirectory, "postgres.log");

    public async Task InitializeAsync()
    {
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

            string hba = $"""
                # Only the synthetic test superuser uses trust authentication.
                local all {SuperuserName} trust
                host all {SuperuserName} 127.0.0.1/32 trust
                # Synthetic application logins must authenticate with SCRAM.
                local all all scram-sha-256
                host all all 127.0.0.1/32 scram-sha-256
                host all all ::1/128 reject

                """;
            await File.WriteAllTextAsync(Path.Combine(DataDirectory, "pg_hba.conf"), hba, new UTF8Encoding(false));

            string configuration = $"""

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

            await RunAsync(
                "pg_ctl",
                ["-D", DataDirectory, "-l", LogPath, "-w", "-o", $"-F -p {Port}", "start"],
                captureOutput: false);
            started = true;

            await using NpgsqlConnection connection = await OpenSuperuserAsync("postgres");
            await using NpgsqlCommand command = connection.CreateCommand();
            command.CommandText = $"CREATE ROLE {ApplicationLoginName} LOGIN PASSWORD '{applicationPassword}';";
            await command.ExecuteNonQueryAsync();
        }
        catch
        {
            await StopAndDeleteAsync();
            throw;
        }
    }

    public async Task DisposeAsync() => await StopAndDeleteAsync();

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
            builder.Password = applicationPassword;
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

    public string CreateScratchDirectory(string name)
    {
        string path = Path.Combine(RootDirectory, $"{name}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private async Task StopAndDeleteAsync()
    {
        if (started)
        {
            await RunAsync(
                "pg_ctl", ["-D", DataDirectory, "-m", "immediate", "-w", "stop"],
                throwOnError: false, captureOutput: false);
            started = false;
        }
        if (!Directory.Exists(RootDirectory))
        {
            return;
        }

        for (int attempt = 0; attempt < 5; attempt++)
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

    private async Task RunAsync(
        string executable,
        IReadOnlyList<string> arguments,
        bool throwOnError = true,
        bool captureOutput = true)
    {
        string path = Path.Combine(binaryDirectory, OperatingSystem.IsWindows() ? $"{executable}.exe" : executable);
        var startInfo = new ProcessStartInfo
        {
            FileName = path,
            UseShellExecute = false,
            RedirectStandardOutput = captureOutput,
            RedirectStandardError = captureOutput,
            CreateNoWindow = true
        };
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException($"Could not start '{path}'.");
            }
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new InvalidOperationException($"Could not start PostgreSQL binary '{path}'. {exception.Message}", exception);
        }

        Task<string>? standardOutput = captureOutput ? process.StandardOutput.ReadToEndAsync() : null;
        Task<string>? standardError = captureOutput ? process.StandardError.ReadToEndAsync() : null;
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

        string stdout = standardOutput is null ? string.Empty : await standardOutput;
        string stderr = standardError is null ? string.Empty : await standardError;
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
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            if (port != 5432)
            {
                return port;
            }
        }
    }

    private static string LocateBinaryDirectory()
    {
        string? configured = Environment.GetEnvironmentVariable("VDO_PG_BIN");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (ContainsBinaries(configured))
            {
                return configured;
            }
            throw new InvalidOperationException(
                $"VDO_PG_BIN is set to '{configured}', but initdb and pg_ctl were not found there. " +
                "Install PostgreSQL or set VDO_PG_BIN to its bin directory; these tests never skip.");
        }

        if (OperatingSystem.IsWindows())
        {
            const string windowsDefault = @"C:\Program Files\PostgreSQL\18\bin";
            if (ContainsBinaries(windowsDefault))
            {
                return windowsDefault;
            }
        }
        else
        {
            foreach (string directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                         .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                if (ContainsBinaries(directory))
                {
                    return directory;
                }
            }
        }

        throw new InvalidOperationException(
            "PostgreSQL test binaries were not found. Set VDO_PG_BIN to a directory containing " +
            "initdb and pg_ctl (Windows fallback: C:\\Program Files\\PostgreSQL\\18\\bin; " +
            "other systems: PATH). Tests fail rather than skip and never use an existing server.");
    }

    private static bool ContainsBinaries(string directory)
    {
        string suffix = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
        return File.Exists(Path.Combine(directory, $"initdb{suffix}"))
            && File.Exists(Path.Combine(directory, $"pg_ctl{suffix}"));
    }
}

[CollectionDefinition(PostgresClusterFixture.CollectionName, DisableParallelization = true)]
public sealed class PostgresCollection : ICollectionFixture<PostgresClusterFixture>;
