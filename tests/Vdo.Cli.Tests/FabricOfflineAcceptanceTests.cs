// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text.Json;
using Vdo.Register.Fabric;

namespace Vdo.Cli.Tests;

public sealed class FabricOfflineAcceptanceTests
{
    public static IEnumerable<object[]> Modes() => CliRunner.Modes();

    public static IEnumerable<object[]> SabotageCases()
    {
        foreach (var mode in new[] { ExecutionMode.InProcess, ExecutionMode.ChildProcess })
        {
            yield return [mode, "tampered-event.vdo-proof.json", "invalid_event", 11];
            yield return [mode, "tampered-receipt.vdo-proof.json", "invalid_object", 10];
            yield return [mode, "insufficient-endorsement.vdo-proof.json", "policy_denied", 27];
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task Adapter_exported_fabric_proof_is_valid_as_exported_with_only_the_documented_guarantee(ExecutionMode mode)
    {
        var result = await VerifyValidAsync(mode, json: true);

        Assert.Equal(FabricVectorGenerator.ObjectId, result.Json.GetProperty("object_id").GetString());
        Assert.Equal("active", result.Json.GetProperty("state").GetString());
        Assert.Equal(0, result.Json.GetProperty("head_sequence").GetInt64());
        Assert.False(result.Json.GetProperty("current_register_state_checked").GetBoolean());
        Assert.Equal(FabricReceiptVerifier.VerifiedGuarantee, result.Json.GetProperty("fabric_guarantee").GetString());
        Assert.Empty(result.Json.GetProperty("anchor_checks").EnumerateArray());
        Assert.Null(result.Json.GetProperty("current_best_chain_checked").GetString());
    }

    [Theory]
    [MemberData(nameof(SabotageCases))]
    public async Task Every_fabric_vector_has_a_stable_error_code_and_no_partial_success(
        ExecutionMode mode,
        string fileName,
        string errorCode,
        int exitCode)
    {
        var result = await CliRunner.VerifyAsync(
            mode,
            TestPaths.FabricVector(fileName),
            TestPaths.FabricVector("trust-archive.json"),
            mspPath: TestPaths.FabricVector("msp-archive.json"));

        AssertFailure(result, exitCode, errorCode);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task Wrong_missing_and_unreadable_msp_archives_are_rejected(ExecutionMode mode)
    {
        var wrong = await CliRunner.VerifyAsync(
            mode,
            TestPaths.FabricVector("fabric.vdo-proof.json"),
            TestPaths.FabricVector("trust-archive.json"),
            mspPath: TestPaths.FabricVector("wrong-msp-archive.json"));
        var omitted = await CliRunner.VerifyAsync(
            mode,
            TestPaths.FabricVector("fabric.vdo-proof.json"),
            TestPaths.FabricVector("trust-archive.json"));
        using var temporary = new TemporaryTestDirectory();
        var missing = await CliRunner.VerifyAsync(
            mode,
            TestPaths.FabricVector("fabric.vdo-proof.json"),
            TestPaths.FabricVector("trust-archive.json"),
            mspPath: temporary.File("missing-msp.json"));

        AssertFailure(wrong, 12, "invalid_signature");
        AssertFailure(omitted, 2, "invalid_arguments");
        AssertFailure(missing, 3, "input_unavailable");
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task Human_report_states_exactly_the_fabric_guarantee_and_historical_limit(ExecutionMode mode)
    {
        var result = await VerifyValidAsync(mode, json: false);

        Assert.Contains("Resultat: VALID_AS_EXPORTED", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("Fabric-garanti: " + FabricReceiptVerifier.VerifiedGuarantee, result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("Organisationernas oberoende har inte bedömts.", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("Nuvarande registertillstånd har inte kontrollerats.", result.StandardOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("oberoende organisationer är", result.StandardOutput, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<CliRunResult> VerifyValidAsync(ExecutionMode mode, bool json)
    {
        var result = await CliRunner.VerifyAsync(
            mode,
            TestPaths.FabricVector("fabric.vdo-proof.json"),
            TestPaths.FabricVector("trust-archive.json"),
            mspPath: TestPaths.FabricVector("msp-archive.json"),
            json: json);
        Assert.True(result.ExitCode == 0, result.StandardOutput + result.StandardError);
        Assert.Equal(string.Empty, result.StandardError);
        return result;
    }

    private static void AssertFailure(CliRunResult result, int exitCode, string errorCode)
    {
        Assert.Equal(exitCode, result.ExitCode);
        Assert.Equal(errorCode, result.ErrorCode);
        Assert.Equal("INVALID", result.Json.GetProperty("result").GetString());
        Assert.Equal(JsonValueKind.Null, result.Json.GetProperty("object_id").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.Json.GetProperty("head_sequence").ValueKind);
        Assert.DoesNotContain("VALID_AS_EXPORTED", result.StandardOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("StackTrace", result.StandardOutput, StringComparison.Ordinal);
        Assert.Equal(string.Empty, result.StandardError);
    }
}
