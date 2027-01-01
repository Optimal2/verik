// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Vdo.Core;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace Vdo.Cli.Tests;

public sealed class AdversarialInputTests(ITestOutputHelper output)
{
    private const long MaximumAllocatedBytesPerMutant = 128L * 1024 * 1024;
    private static readonly TimeSpan MaximumVerificationTime = TimeSpan.FromSeconds(5);

    private static readonly Dictionary<string, int> StableFailures = new(StringComparer.Ordinal)
    {
        ["invalid_arguments"] = 2,
        ["invalid_object"] = 10,
        ["invalid_event"] = 11,
        ["invalid_signature"] = 12,
        ["not_final"] = 13,
        ["unsupported_version"] = 14,
        ["unsupported_algorithm"] = 15,
        ["wrong_owner"] = 16,
        ["revoked"] = 17,
        ["stale_head"] = 18,
        ["conflicting_transfer"] = 19,
        ["invalid_anchor_commitment"] = 21,
        ["receipt_event_mismatch"] = 22,
        ["invalid_anchor_inclusion"] = 23,
        ["invalid_anchor_header"] = 24,
        ["malformed_anchor_receipt"] = 25,
        ["policy_denied"] = 27,
    };

    [Fact]
    public async Task Every_golden_profile_survives_deterministic_adversarial_mutations()
    {
        var suiteTimer = Stopwatch.StartNew();
        var executed = 0;
        using var temporary = new TemporaryTestDirectory();
        var proofPath = temporary.File("mutant.vdo-proof.json");
        var goldens = AdversarialJsonMutator.LoadGoldenProofs();

        for (var index = 0; index < goldens.Count; index++)
        {
            var golden = goldens[index];
            var alternate = goldens[(index + 1) % goldens.Count];
            var mixed = goldens[(index + 2) % goldens.Count];
            var baseline = await RunVerification(golden.ProofPath, golden.TrustPath, golden.MspPath);
            Assert.Equal(0, baseline.ExitCode);
            var canonicalGolden = JcsCanonicalizer.CanonicalizeUtf8(golden.Bytes);
            var mutants = AdversarialJsonMutator.FastMutants(golden, alternate, mixed);

            foreach (var mutant in mutants)
            {
                await File.WriteAllBytesAsync(proofPath, mutant.Bytes);
                try
                {
                    var result = await RunVerification(proofPath, golden.TrustPath, golden.MspPath);
                    AssertStableResult(result, mutant, golden.Bytes, canonicalGolden);
                }
                catch (Exception exception)
                {
                    throw new XunitException($"Adversarial mutant {golden.Name}/{mutant.Name} failed: {exception}");
                }

                executed++;
            }

            output.WriteLine($"FAST {golden.Name}: {mutants.Count} mutants");
        }

        suiteTimer.Stop();
        output.WriteLine($"FAST TOTAL: {executed} mutants in {suiteTimer.Elapsed.TotalSeconds:F3} seconds");
        Assert.True(suiteTimer.Elapsed < TimeSpan.FromSeconds(60),
            $"The fast adversarial suite took {suiteTimer.Elapsed.TotalSeconds:F3} seconds.");
        Assert.Equal(8, goldens.Count);
    }

    [Fact]
    [Trait("KraverAdversarialSweep", "true")]
    public async Task Larger_fixed_seed_sweep_is_explicitly_opt_in()
    {
        var executed = 0;
        using var temporary = new TemporaryTestDirectory();
        var proofPath = temporary.File("mutant.vdo-proof.json");
        var goldens = AdversarialJsonMutator.LoadGoldenProofs();
        foreach (var golden in goldens)
        {
            var canonicalGolden = JcsCanonicalizer.CanonicalizeUtf8(golden.Bytes);
            foreach (var mutant in AdversarialJsonMutator.SeedSweep(golden, 0x5137))
            {
                await File.WriteAllBytesAsync(proofPath, mutant.Bytes);
                var result = await RunVerification(proofPath, golden.TrustPath, golden.MspPath);
                AssertStableResult(result, mutant, golden.Bytes, canonicalGolden);
                executed++;
            }
        }

        output.WriteLine($"OPT-IN TOTAL: {executed} mutants");
        Assert.Equal(640, executed);
    }

    [Theory]
    [InlineData("oversized-string.vdo-proof.json")]
    [InlineData("oversized-array.vdo-proof.json")]
    [InlineData("oversized-nesting.vdo-proof.json")]
    public async Task Committed_resource_limit_regressions_fail_closed(string fileName)
    {
        var path = Path.Combine(TestPaths.VectorDirectory, "adversarial", fileName);
        var result = await CliRunner.VerifyAsync(ExecutionMode.InProcess, path);

        Assert.Equal(10, result.ExitCode);
        Assert.Equal("invalid_object", result.ErrorCode);
        Assert.Equal("INVALID", result.Json.GetProperty("result").GetString());
        Assert.DoesNotContain("VALID_AS_EXPORTED", result.StandardOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("StackTrace", result.StandardOutput, StringComparison.Ordinal);
    }

    private static async Task<MeasuredRun> RunVerification(string proofPath, string trustPath, string? mspPath)
    {
        var task = Task.Run(() =>
        {
            var arguments = new List<string> { "verify", proofPath, "--trust", trustPath, "--json" };
            if (mspPath is not null)
            {
                arguments.Add("--msp");
                arguments.Add(mspPath);
            }

            using var writer = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
            var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            var timer = Stopwatch.StartNew();
            var exitCode = VdoCliApplication.Run(arguments.ToArray(), writer);
            timer.Stop();
            var allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
            return new MeasuredRun(exitCode, writer.ToString(), timer.Elapsed, allocated);
        });

        return await task.WaitAsync(MaximumVerificationTime);
    }

    private static void AssertStableResult(
        MeasuredRun run,
        JsonMutant mutant,
        byte[] goldenBytes,
        byte[] canonicalGolden)
    {
        Assert.True(run.Elapsed <= MaximumVerificationTime,
            $"Verification took {run.Elapsed.TotalSeconds:F3} seconds.");
        Assert.True(run.Allocated <= MaximumAllocatedBytesPerMutant,
            $"Verification allocated {run.Allocated} bytes on its worker thread.");
        Assert.DoesNotContain("StackTrace", run.Output, StringComparison.Ordinal);

        using var report = JsonDocument.Parse(run.Output);
        var result = report.RootElement.GetProperty("result").GetString();
        if (run.ExitCode == 0)
        {
            Assert.Equal("VALID_AS_EXPORTED", result);
            var canonicalMutant = JcsCanonicalizer.CanonicalizeUtf8(mutant.Bytes);
            Assert.True(canonicalGolden.AsSpan().SequenceEqual(canonicalMutant),
                "A mutant was VALID without being byte-for-byte equal under JCS canonicalisation.");
            return;
        }

        Assert.Equal("INVALID", result);
        Assert.DoesNotContain("VALID_AS_EXPORTED", run.Output, StringComparison.Ordinal);
        var errorCode = report.RootElement.GetProperty("error_code").GetString();
        Assert.NotNull(errorCode);
        Assert.True(StableFailures.TryGetValue(errorCode, out var expectedExitCode),
            $"Unexpected or internal error code '{errorCode}'.");
        Assert.Equal(expectedExitCode, run.ExitCode);

        if (mutant.CanonicallyValid)
        {
            var canonicalMutant = JcsCanonicalizer.CanonicalizeUtf8(mutant.Bytes);
            Assert.True(canonicalGolden.AsSpan().SequenceEqual(canonicalMutant));
            Assert.Fail($"Canonically equivalent {mutant.Name} was rejected with {errorCode}; golden length {goldenBytes.Length}.");
        }
    }

    private sealed record MeasuredRun(int ExitCode, string Output, TimeSpan Elapsed, long Allocated);
}
