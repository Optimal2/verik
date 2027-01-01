// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text.Json;

namespace Vdo.Cli.Tests;

public sealed class ScooterCoinOfflineAcceptanceTests
{
    public static IEnumerable<object[]> Modes() => CliRunner.Modes();

    public static IEnumerable<object[]> SabotageCases()
    {
        foreach (var mode in new[] { ExecutionMode.InProcess, ExecutionMode.ChildProcess })
        {
            yield return [mode, "invalid-commitment-resigned.vdo-proof.json", "invalid_anchor_commitment", 21];
            yield return [mode, "broken-transfer-lineage-resigned.vdo-proof.json", "invalid_anchor_commitment", 21];
            yield return [mode, "wrong-event-linkage-resigned.vdo-proof.json", "receipt_event_mismatch", 22];
            yield return [mode, "missing-middle-receipt-resigned.vdo-proof.json", "receipt_event_mismatch", 22];
            yield return [mode, "reordered-receipts-resigned.vdo-proof.json", "receipt_event_mismatch", 22];
            yield return [mode, "duplicate-receipt-resigned.vdo-proof.json", "receipt_event_mismatch", 22];
            yield return [mode, "foreign-object-receipt-resigned.vdo-proof.json", "receipt_event_mismatch", 22];
            yield return [mode, "broken-inclusion-resigned.vdo-proof.json", "invalid_anchor_inclusion", 23];
            yield return [mode, "invalid-header-resigned.vdo-proof.json", "invalid_anchor_header", 24];
            yield return [mode, "invalid-depth-resigned.vdo-proof.json", "malformed_anchor_receipt", 25];
            yield return [mode, "malformed-receipt-resigned.vdo-proof.json", "malformed_anchor_receipt", 25];
            yield return [mode, "future-profile.vdo-proof.json", "unsupported_version", 14];
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task Simulator_transfer_proof_verifies_commitments_inclusion_headers_and_depth(ExecutionMode mode)
    {
        var result = await VerifyValidAsync(mode, "scootercoin.vdo-proof.json");

        Assert.Equal(ScooterCoinVectorGenerator.ObjectId, result.Json.GetProperty("object_id").GetString());
        Assert.Equal(2, result.Json.GetProperty("head_sequence").GetInt64());
        Assert.False(result.Json.GetProperty("current_register_state_checked").GetBoolean());
        Assert.False(result.Json.GetProperty("current_best_chain_checked").GetBoolean());
        var checks = result.Json.GetProperty("anchor_checks").EnumerateArray().ToArray();
        Assert.Equal(3, checks.Length);
        Assert.Equal([0L, 1L, 2L], checks.Select(check => check.GetProperty("sequence").GetInt64()).ToArray());
        foreach (var check in checks)
        {
            Assert.Equal("vdo-scootercoin-transfer-v1", check.GetProperty("protocol_version").GetString());
            Assert.True(check.GetProperty("commitment_matches").GetBoolean());
            Assert.True(check.GetProperty("inclusion_path_valid").GetBoolean());
            Assert.True(check.GetProperty("header_hash_valid").GetBoolean());
            Assert.True(check.GetProperty("previous_output_link_valid").GetBoolean());
            Assert.Equal(3 - check.GetProperty("sequence").GetInt64(), check.GetProperty("depth_declared").GetProperty("confirmation_depth").GetInt64());
            Assert.Equal(1, check.GetProperty("depth_declared").GetProperty("required_confirmation_depth").GetInt32());
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task Legacy_single_head_receipt_keeps_its_original_not_present_lineage_result(ExecutionMode mode)
    {
        var result = await VerifyValidAsync(mode, "legacy-head-only.vdo-proof.json");

        var check = Assert.Single(result.Json.GetProperty("anchor_checks").EnumerateArray());
        Assert.Equal(2, check.GetProperty("sequence").GetInt64());
        Assert.Equal("not_present", check.GetProperty("previous_output_link_valid").GetString());
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task Anchor_profile_verifies_the_op_return_event_commitment(ExecutionMode mode)
    {
        var result = await VerifyValidAsync(mode, "anchor.vdo-proof.json");

        var checks = result.Json.GetProperty("anchor_checks").EnumerateArray().ToArray();
        Assert.Equal(4, checks.Length);
        var anchor = checks[^1];
        Assert.Equal("vdo-scootercoin-anchor-v1", anchor.GetProperty("protocol_version").GetString());
        Assert.True(anchor.GetProperty("commitment_matches").GetBoolean());
        Assert.True(anchor.GetProperty("inclusion_path_valid").GetBoolean());
        Assert.True(anchor.GetProperty("header_hash_valid").GetBoolean());
        Assert.Equal("not_present", anchor.GetProperty("previous_output_link_valid").GetString());
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task Missing_optional_block_material_is_explicitly_not_present_not_silently_verified(ExecutionMode mode)
    {
        var result = await VerifyValidAsync(mode, "without-inclusion.vdo-proof.json");

        var checks = result.Json.GetProperty("anchor_checks").EnumerateArray().ToArray();
        Assert.Equal(3, checks.Length);
        foreach (var check in checks)
        {
            Assert.True(check.GetProperty("commitment_matches").GetBoolean());
            Assert.Equal("not_present", check.GetProperty("inclusion_path_valid").GetString());
            Assert.Equal("not_present", check.GetProperty("header_hash_valid").GetString());
        }
    }

    [Theory]
    [MemberData(nameof(SabotageCases))]
    public async Task Every_scootercoin_failure_has_a_stable_code_and_no_partial_success(
        ExecutionMode mode,
        string fileName,
        string errorCode,
        int exitCode)
    {
        var result = await CliRunner.VerifyAsync(
            mode,
            TestPaths.ScooterCoinVector(fileName),
            TestPaths.ScooterCoinVector("trust-archive.json"));

        Assert.Equal(exitCode, result.ExitCode);
        Assert.Equal(errorCode, result.ErrorCode);
        Assert.Equal("INVALID", result.Json.GetProperty("result").GetString());
        Assert.Equal(JsonValueKind.Null, result.Json.GetProperty("object_id").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.Json.GetProperty("anchor_checks").ValueKind);
        Assert.DoesNotContain("VALID_AS_EXPORTED", result.StandardOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("StackTrace", result.StandardOutput, StringComparison.Ordinal);
        Assert.Equal(string.Empty, result.StandardError);
    }

    [Theory]
    [InlineData(21, 0)]
    [InlineData(1, 2)]
    public async Task Merkle_branch_limit_and_index_consumption_are_enforced(int branchLength, int transactionIndex)
    {
        var generated = await ScooterCoinVectorGenerator.CreateInvalidMerkleProofAsync(branchLength, transactionIndex);
        using var temporary = new TemporaryTestDirectory();
        var proofPath = temporary.File("invalid-merkle.vdo-proof.json");
        var trustPath = temporary.File("trust-archive.json");
        await File.WriteAllBytesAsync(proofPath, generated.Proof);
        await File.WriteAllBytesAsync(trustPath, generated.Trust);

        var result = await CliRunner.VerifyAsync(ExecutionMode.InProcess, proofPath, trustPath);

        Assert.Equal(23, result.ExitCode);
        Assert.Equal("invalid_anchor_inclusion", result.ErrorCode);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task Human_report_limits_the_offline_guarantee_and_distinguishes_register_models(ExecutionMode mode)
    {
        var result = await CliRunner.VerifyAsync(
            mode,
            TestPaths.ScooterCoinVector("scootercoin.vdo-proof.json"),
            TestPaths.ScooterCoinVector("trust-archive.json"),
            json: false);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Resultat: VALID_AS_EXPORTED", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("Merkle-inkludering: kontrollerad och giltig", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("blockheaderhash: kontrollerad och giltig", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("inte att blocket finns på den aktuella bästa kedjan", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("Ett hashkvitto är inte ett auktoritativt register", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("Klientvaliderad överlåtelse", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("Nuvarande registertillstånd har inte kontrollerats.", result.StandardOutput, StringComparison.Ordinal);
    }

    private static async Task<CliRunResult> VerifyValidAsync(ExecutionMode mode, string fileName)
    {
        var result = await CliRunner.VerifyAsync(
            mode,
            TestPaths.ScooterCoinVector(fileName),
            TestPaths.ScooterCoinVector("trust-archive.json"));
        Assert.True(result.ExitCode == 0, result.StandardOutput + result.StandardError);
        Assert.Equal("VALID_AS_EXPORTED", result.Json.GetProperty("result").GetString());
        Assert.Equal(string.Empty, result.StandardError);
        return result;
    }
}
