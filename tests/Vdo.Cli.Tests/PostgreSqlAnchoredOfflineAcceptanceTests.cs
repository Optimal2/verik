// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

namespace Vdo.Cli.Tests;

public sealed class PostgreSqlAnchoredOfflineAcceptanceTests
{
    public static IEnumerable<object[]> Modes() => CliRunner.Modes();

    public static IEnumerable<object[]> SabotageCases()
    {
        foreach (var mode in new[] { ExecutionMode.InProcess, ExecutionMode.ChildProcess })
        {
            yield return [mode, "tampered-batch-branch-resigned.vdo-proof.json", "invalid_anchor_inclusion", 23];
            yield return [mode, "tampered-batch-root-resigned.vdo-proof.json", "invalid_anchor_commitment", 21];
            yield return [mode, "tampered-batch-txid-resigned.vdo-proof.json", "malformed_anchor_receipt", 25];
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task Sql_batch_proof_verifies_both_merkle_levels_fully_offline(ExecutionMode mode)
    {
        var result = await CliRunner.VerifyAsync(
            mode,
            TestPaths.PostgreSqlAnchoredVector("postgresql-anchored.vdo-proof.json"),
            TestPaths.PostgreSqlAnchoredVector("trust-archive.json"));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("VALID_AS_EXPORTED", result.Json.GetProperty("result").GetString());
        var checks = result.Json.GetProperty("anchor_checks").EnumerateArray().ToArray();
        Assert.Equal(4, checks.Length);
        Assert.All(checks, check =>
        {
            Assert.Equal("vdo-postgresql-scootercoin-anchor-v1", check.GetProperty("protocol_version").GetString());
            Assert.True(check.GetProperty("batch_inclusion_path_valid").GetBoolean());
            Assert.True(check.GetProperty("inclusion_path_valid").GetBoolean());
            Assert.True(check.GetProperty("header_hash_valid").GetBoolean());
            Assert.False(string.IsNullOrWhiteSpace(check.GetProperty("batch_root").GetString()));
        });
        Assert.False(result.Json.GetProperty("current_best_chain_checked").GetBoolean());
        Assert.Contains("exporttiden", result.Json.GetProperty("sql_anchor_notice").GetString(), StringComparison.Ordinal);
        Assert.Contains("registerägande", result.Json.GetProperty("sql_anchor_notice").GetString(), StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(SabotageCases))]
    public async Task Correctly_resigned_tampering_is_still_rejected_by_the_batch_profile(
        ExecutionMode mode,
        string fileName,
        string errorCode,
        int exitCode)
    {
        var result = await CliRunner.VerifyAsync(
            mode,
            TestPaths.PostgreSqlAnchoredVector(fileName),
            TestPaths.PostgreSqlAnchoredVector("trust-archive.json"));

        Assert.Equal(exitCode, result.ExitCode);
        Assert.Equal(errorCode, result.ErrorCode);
        Assert.Equal("INVALID", result.Json.GetProperty("result").GetString());
        Assert.DoesNotContain("VALID_AS_EXPORTED", result.StandardOutput, StringComparison.Ordinal);
    }
}
