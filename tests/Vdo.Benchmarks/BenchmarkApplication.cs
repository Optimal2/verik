// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Npgsql;
using ScooterCoinSim;
using Vdo.Cli;
using Vdo.Core;
using Vdo.Crypto;
using Vdo.Register.Abstractions;
using Vdo.Register.Memory;
using Vdo.Register.PostgreSql;
using Vdo.Register.PostgreSql.Migrations;
using Vdo.Register.ScooterCoin;

namespace Vdo.Benchmarks;

public static class BenchmarkApplication
{
    private const string ResultFormat = "vdo-benchmark-result-v1";
    private const string PostgreSqlConnectionVariable = "VDO_BENCHMARK_POSTGRES";
    private static readonly RegisterReference MemoryReference = new(
        "memory", "benchmark-memory", MemoryRegister.ProtocolVersion);
    private static readonly RegisterReference PostgreSqlReference = new(
        "postgresql", "99999999-9999-4999-8999-999999999999", PostgreSqlRegister.ProtocolVersion);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public static async Task<int> RunAsync(string[] args, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        try
        {
            var options = Options.Parse(args);
            var report = await RunBenchmarksAsync(options).ConfigureAwait(false);
            Directory.CreateDirectory(Path.GetDirectoryName(options.ResultPath)!);
            var json = JsonSerializer.Serialize(report, JsonOptions);
            await File.WriteAllTextAsync(options.ResultPath, json + Environment.NewLine, new UTF8Encoding(false)).ConfigureAwait(false);
            PrintTable(output, report);
            return 0;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            output.WriteLine("Benchmark failed: " + exception.Message);
            return 1;
        }
    }

    private static async Task<BenchmarkReport> RunBenchmarksAsync(Options options)
    {
        var started = DateTimeOffset.UtcNow;
        var total = Stopwatch.StartNew();
        var measurements = new List<BenchmarkMeasurement>();
        AddSignatureMeasurements(measurements, options.Smoke);
        AddMerkleMeasurements(measurements, options.Smoke);
        measurements.Add(await MeasureMemoryAsync(options.Smoke).ConfigureAwait(false));
        measurements.Add(await MeasurePostgreSqlAsync(options).ConfigureAwait(false));
        measurements.Add(await MeasureSimulatedAnchorAsync(options.Smoke).ConfigureAwait(false));
        AddCSharpOfflineMeasurement(measurements, options);
        measurements.Add(await MeasurePythonOfflineAsync(options).ConfigureAwait(false));
        total.Stop();

        return new BenchmarkReport(
            ResultFormat,
            started,
            Math.Round(total.Elapsed.TotalMilliseconds, 3),
            options.Smoke ? "smoke" : "full",
            options.MaxThreads,
            new BenchmarkMachine(
                System.Runtime.InteropServices.RuntimeInformation.OSDescription,
                System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
                Environment.ProcessorCount),
            measurements);
    }

    private static void AddSignatureMeasurements(List<BenchmarkMeasurement> measurements, bool smoke)
    {
        var issue = SyntheticData.Issue(MemoryReference, -1, -1);
        var signer = new VdoSigner();
        var verifier = new VdoVerifier();
        var eventHash = Base64Url.DecodeHash(issue.Event.EventHash);
        var signature = signer.SignEventHash(eventHash, issue.Event.Actor, SyntheticData.Issuer.PrivateKey);
        var warmup = smoke ? 1 : 100;
        var iterations = smoke ? 5 : 1_000;
        measurements.Add(Measure(
            "event_sign_ed25519", "crypto", "operations", 1, warmup, iterations,
            () => _ = signer.SignEventHash(eventHash, issue.Event.Actor, SyntheticData.Issuer.PrivateKey),
            "The event hash is precomputed; Ed25519 signing and signature encoding are included."));
        measurements.Add(Measure(
            "event_verify_ed25519", "crypto", "operations", 1, warmup, iterations,
            () => Require(verifier.VerifyEventHash(eventHash, issue.Event.Actor, signature).IsValid, "Event verification failed."),
            "The event hash is precomputed; Ed25519 verification and key binding checks are included."));
    }

    private static void AddMerkleMeasurements(List<BenchmarkMeasurement> measurements, bool smoke)
    {
        int[] sizes = smoke ? [8] : [100, 1_000, 10_000];
        foreach (var size in sizes)
        {
            var hashes = SyntheticData.EventHashes(size);
            var eventIndex = size / 3;
            var branch = PostgreSqlAnchorMerkle.CreateBranch(hashes, eventIndex);
            var root = PostgreSqlAnchorMerkle.ComputeRoot(hashes);
            var warmup = smoke ? 1 : 2;
            var iterations = smoke ? 2 : size switch { 100 => 50, 1_000 => 20, _ => 10 };
            measurements.Add(Measure(
                $"merkle_root_{size}", "merkle", "events", size, warmup, iterations,
                () => Require(PostgreSqlAnchorMerkle.ComputeRoot(hashes) == root, "Merkle root changed."),
                "Double SHA-256, base64url decoding and all tree levels are included."));
            measurements.Add(Measure(
                $"merkle_branch_{size}", "merkle", "events", size, warmup, iterations,
                () => Require(PostgreSqlAnchorMerkle.CreateBranch(hashes, eventIndex).Count == branch.Count, "Merkle branch changed."),
                "Branch creation recomputes the tree, as the production API requires."));
            measurements.Add(Measure(
                $"merkle_verify_{size}", "merkle", "proofs", 1, warmup, iterations,
                () => Require(PostgreSqlAnchorMerkle.Verify(hashes[eventIndex], branch, eventIndex, size, root), "Inclusion proof failed."),
                $"One event inclusion proof from a batch of {size} is verified against the precomputed root."));
        }
    }

    private static Task<BenchmarkMeasurement> MeasureMemoryAsync(bool smoke)
    {
        var size = smoke ? 8 : 1_000;
        var iterations = smoke ? 2 : 3;
        var signatures = new BenchmarkSignatures(SyntheticData.Register);
        var warmup = CreateMemoryPlans(signatures, 1, smoke ? 2 : 20, 100);
        var plans = CreateMemoryPlans(signatures, iterations, size, 200);
        return MeasurePlansAsync(
            "memory_append_" + size, "register", size, warmup, plans,
            "Pre-signed issue commands; validation, replay, receipt signing and the in-memory commit are included.");
    }

    private static AppendPlan[] CreateMemoryPlans(BenchmarkSignatures signatures, int count, int size, int runBase)
    {
        var plans = new AppendPlan[count];
        for (var run = 0; run < count; run++)
        {
            var register = SyntheticData.MemoryRegister(signatures, MemoryReference.Network);
            var commands = Enumerable.Range(0, size).Select(index => SyntheticData.Issue(MemoryReference, runBase + run, index)).ToArray();
            plans[run] = new AppendPlan(register, commands);
        }

        return plans;
    }

    private static async Task<BenchmarkMeasurement> MeasurePostgreSqlAsync(Options options)
    {
        var size = options.Smoke ? 8 : 100;
        var iterations = options.Smoke ? 2 : 3;
        const string name = "postgresql_append";
        var connectionString = Environment.GetEnvironmentVariable(PostgreSqlConnectionVariable);
        if (options.Smoke)
        {
            return BenchmarkMeasurement.Skip(name, "register", "events", size, "PostgreSQL is not part of the tiny smoke workload.");
        }

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return BenchmarkMeasurement.Skip(name, "register", "events", size,
                $"Set {PostgreSqlConnectionVariable} to a dedicated loopback database named vdo_benchmark* to enable this measurement.");
        }

        try
        {
            var builder = new NpgsqlConnectionStringBuilder(connectionString);
            if (!IsLoopback(builder.Host) || string.IsNullOrWhiteSpace(builder.Database) ||
                !builder.Database.StartsWith("vdo_benchmark", StringComparison.Ordinal))
            {
                return BenchmarkMeasurement.Skip(name, "register", "events", size,
                    "The explicit PostgreSQL target must be loopback-only and its database name must start with vdo_benchmark.");
            }

            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync().ConfigureAwait(false);
                await PostgresMigrationRunner.ApplyAsync(
                    connection, Path.Combine(options.RepositoryRoot, "deploy", "local", "postgresql", "migrations")).ConfigureAwait(false);
            }

            var signatures = new BenchmarkSignatures(SyntheticData.Register);
            var warmup = CreatePostgreSqlPlans(connectionString, signatures, 1, 5, 300);
            var plans = CreatePostgreSqlPlans(connectionString, signatures, iterations, size, 400);
            return await MeasurePlansAsync(name, "register", size, warmup, plans,
                "A migrated local database is required. Pre-signed issue commands include serializable stored-function writes and receipt signing.").ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is NpgsqlException or IOException or TimeoutException or InvalidOperationException or ArgumentException or FormatException)
        {
            return BenchmarkMeasurement.Skip(name, "register", "events", size,
                $"The configured local database was unavailable or could not be migrated ({exception.GetType().Name}); no remote target was contacted.");
        }
    }

    private static AppendPlan[] CreatePostgreSqlPlans(
        string connectionString, BenchmarkSignatures signatures, int count, int size, int runBase)
    {
        var plans = new AppendPlan[count];
        for (var run = 0; run < count; run++)
        {
            var register = new PostgreSqlRegister(connectionString, PostgreSqlReference.Network, signatures, signatures);
            var commands = Enumerable.Range(0, size).Select(index => SyntheticData.Issue(PostgreSqlReference, runBase + run, index)).ToArray();
            plans[run] = new AppendPlan(register, commands);
        }

        return plans;
    }

    private static async Task<BenchmarkMeasurement> MeasureSimulatedAnchorAsync(bool smoke)
    {
        var size = smoke ? 8 : 1_000;
        var iterations = smoke ? 2 : 20;
        var warmup = smoke ? 1 : 2;
        var root = PostgreSqlAnchorMerkle.ComputeRoot(SyntheticData.EventHashes(size));
        var chain = new SimulatedChain(ScooterCoinChainOptions.SimnetChainId);
        var boundary = new SimulatedScooterCoinChain(chain, produceBlockOnSubmit: true, initialBlockTime: 100);
        var genesis = chain.GetUnspentOutputs().Single();
        var funding = new ChainOutPoint(genesis.OutPoint.TransactionId, genesis.OutPoint.OutputIndex);
        var options = new ScooterCoinChainOptions { InitialFundingOutPoint = funding, RequiredConfirmationDepth = 1 };
        var anchor = new ScooterCoinBatchAnchor(boundary, new BenchmarkSignatures(SyntheticData.Register), options);

        async Task AnchorOnce()
        {
            var prepared = await anchor.PrepareAsync(root, funding).ConfigureAwait(false);
            await anchor.BroadcastAsync(prepared).ConfigureAwait(false);
            var observation = await anchor.ObserveAsync(prepared).ConfigureAwait(false);
            Require(observation?.Status == ChainTransactionStatus.Confirmed && observation.ConfirmationDepth >= 1,
                "The simulated anchor was not confirmed.");
            funding = new ChainOutPoint(prepared.TransactionId, prepared.FundingChangeIndex);
        }

        return await MeasureRepeatedAsync(
            "scootercoin_sim_anchor_" + size, "anchor", "events", size, warmup, iterations, AnchorOnce,
            "Prepare, transaction submission, one simulated block and observation are included; Merkle root creation is measured separately.").ConfigureAwait(false);
    }

    private static void AddCSharpOfflineMeasurement(List<BenchmarkMeasurement> measurements, Options options)
    {
        var proof = Path.Combine(options.RepositoryRoot, "test-vectors", "offline", "postgresql-anchored", "postgresql-anchored.vdo-proof.json");
        var trust = Path.Combine(options.RepositoryRoot, "test-vectors", "offline", "postgresql-anchored", "trust-archive.json");
        measurements.Add(Measure(
            "offline_verify_csharp", "offline", "proofs", 1, options.Smoke ? 1 : 2, options.Smoke ? 2 : 20,
            () =>
            {
                using var writer = new StringWriter(CultureInfo.InvariantCulture);
                var exitCode = VdoCliApplication.Run(["verify", proof, "--trust", trust, "--json"], writer);
                Require(exitCode == 0, "C# offline verification failed: " + writer.ToString());
            },
            "The exported PostgreSQL-plus-anchor test vector is read, parsed and verified through Vdo.Cli on every iteration."));
    }

    private static async Task<BenchmarkMeasurement> MeasurePythonOfflineAsync(Options options)
    {
        const string name = "offline_verify_pyverify_cli";
        if (options.Smoke)
        {
            return BenchmarkMeasurement.Skip(name, "offline", "proofs", 1, "Python process startup is not part of the tiny smoke workload.");
        }

        var tools = Path.Combine(options.RepositoryRoot, "tools");
        ProcessResult availability;
        try
        {
            availability = await RunProcessAsync("python", tools, ["-c", "import cryptography"]).ConfigureAwait(false);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return BenchmarkMeasurement.Skip(name, "offline", "proofs", 1,
                "Python was not available; C# offline verification still ran.");
        }

        if (availability.ExitCode != 0)
        {
            return BenchmarkMeasurement.Skip(name, "offline", "proofs", 1,
                "Python with the cryptography package was not available; C# offline verification still ran.");
        }

        var proof = Path.Combine(options.RepositoryRoot, "test-vectors", "offline", "postgresql-anchored", "postgresql-anchored.vdo-proof.json");
        var trust = Path.Combine(options.RepositoryRoot, "test-vectors", "offline", "postgresql-anchored", "trust-archive.json");

        async Task VerifyOnce()
        {
            var result = await RunProcessAsync("python", tools, ["-m", "pyverify", proof, "--trust", trust, "--json"]).ConfigureAwait(false);
            Require(result.ExitCode == 0 && result.StandardOutput.Contains("VALID_AS_EXPORTED", StringComparison.Ordinal),
                "pyverify failed: " + result.StandardError);
        }

        return await MeasureRepeatedAsync(name, "offline", "proofs", 1, 1, 5, VerifyOnce,
            "One Python process is started per proof; interpreter and cryptography import startup are included.").ConfigureAwait(false);
    }

    private static BenchmarkMeasurement Measure(
        string name, string category, string unit, int size, int warmup, int iterations, Action action, string details)
    {
        for (var index = 0; index < warmup; index++)
        {
            action();
        }

        var timer = Stopwatch.StartNew();
        for (var index = 0; index < iterations; index++)
        {
            action();
        }

        timer.Stop();
        return Measured(name, category, unit, size, warmup, iterations, timer.Elapsed, details);
    }

    private static async Task<BenchmarkMeasurement> MeasureRepeatedAsync(
        string name, string category, string unit, int size, int warmup, int iterations, Func<Task> action, string details)
    {
        for (var index = 0; index < warmup; index++)
        {
            await action().ConfigureAwait(false);
        }

        var timer = Stopwatch.StartNew();
        for (var index = 0; index < iterations; index++)
        {
            await action().ConfigureAwait(false);
        }

        timer.Stop();
        return Measured(name, category, unit, size, warmup, iterations, timer.Elapsed, details);
    }

    private static async Task<BenchmarkMeasurement> MeasurePlansAsync(
        string name, string category, int size, AppendPlan[] warmup, AppendPlan[] plans, string details)
    {
        foreach (var plan in warmup)
        {
            await plan.RunAsync().ConfigureAwait(false);
        }

        var timer = Stopwatch.StartNew();
        foreach (var plan in plans)
        {
            await plan.RunAsync().ConfigureAwait(false);
        }

        timer.Stop();
        return Measured(name, category, "events", size, warmup.Length, plans.Length, timer.Elapsed, details);
    }

    private static BenchmarkMeasurement Measured(
        string name, string category, string unit, int size, int warmup, int iterations, TimeSpan elapsed, string details)
    {
        var workload = (double)size * iterations;
        return new BenchmarkMeasurement(
            name,
            category,
            "measured",
            unit,
            size,
            iterations,
            warmup,
            Math.Round(elapsed.TotalMilliseconds, 3),
            Math.Round(elapsed.TotalMilliseconds / iterations, 3),
            Math.Round(workload / elapsed.TotalSeconds, 3),
            details);
    }

    private static bool IsLoopback(string? host) => host is "localhost" or "127.0.0.1" or "::1";

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static async Task<ProcessResult> RunProcessAsync(string executable, string workingDirectory, IReadOnlyList<string> arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException("Could not start " + executable);
        }

        var standardOutput = process.StandardOutput.ReadToEndAsync();
        var standardError = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().ConfigureAwait(false);
        return new ProcessResult(process.ExitCode, await standardOutput.ConfigureAwait(false), await standardError.ConfigureAwait(false));
    }

    private static void PrintTable(TextWriter output, BenchmarkReport report)
    {
        output.WriteLine();
        output.WriteLine("Measurement                         Status    Work  Iterations  Mean ms       Unit/s");
        output.WriteLine("----------------------------------------------------------------------------------");
        foreach (var item in report.Measurements)
        {
            var mean = item.Status == "measured" ? item.MeanMilliseconds.ToString("0.000", CultureInfo.InvariantCulture) : "-";
            var throughput = item.Status == "measured" ? item.ThroughputPerSecond.ToString("0.000", CultureInfo.InvariantCulture) : "-";
            output.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "{0,-35} {1,-9} {2,5} {3,11} {4,8} {5,13} {6}",
                item.Name, item.Status, item.WorkloadSize, item.Iterations, mean, throughput,
                item.Status == "measured" ? item.WorkloadUnit + "/s" : "skipped"));
        }
    }

    private sealed record Options(string RepositoryRoot, string ResultPath, bool Smoke, int MaxThreads)
    {
        internal static Options Parse(string[] args)
        {
            var repositoryRoot = FindRepositoryRoot();
            string? resultPath = null;
            var smoke = false;
            var maxThreads = 4;
            for (var index = 0; index < args.Length; index++)
            {
                switch (args[index])
                {
                    case "--smoke":
                        smoke = true;
                        break;
                    case "--repo-root" when index + 1 < args.Length:
                        repositoryRoot = Path.GetFullPath(args[++index]);
                        break;
                    case "--result" when index + 1 < args.Length:
                        resultPath = Path.GetFullPath(args[++index]);
                        break;
                    case "--max-threads" when index + 1 < args.Length:
                        maxThreads = int.Parse(args[++index], NumberStyles.None, CultureInfo.InvariantCulture);
                        if (maxThreads is < 1 or > 4)
                        {
                            throw new ArgumentException("Max threads must be between one and four.");
                        }

                        break;
                    default:
                        throw new ArgumentException("Unknown or incomplete argument: " + args[index]);
                }
            }

            if (!File.Exists(Path.Combine(repositoryRoot, "Vdo.slnx")))
            {
                throw new ArgumentException("The repository root does not contain Vdo.slnx: " + repositoryRoot);
            }

            resultPath ??= Path.Combine(repositoryRoot, "artifacts", "benchmarks", smoke ? "smoke.json" : "performance.json");
            return new Options(repositoryRoot, resultPath, smoke, maxThreads);
        }

        private static string FindRepositoryRoot()
        {
            foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
            {
                var directory = new DirectoryInfo(start);
                while (directory is not null)
                {
                    if (File.Exists(Path.Combine(directory.FullName, "Vdo.slnx")))
                    {
                        return directory.FullName;
                    }

                    directory = directory.Parent;
                }
            }

            throw new ArgumentException("Could not locate Vdo.slnx. Pass --repo-root explicitly.");
        }
    }

    private sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError);
}
