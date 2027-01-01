// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

namespace Vdo.Cli.Tests;

public sealed class PostgreSqlOfflineAcceptanceTests
{
    public static IEnumerable<object[]> Modes() => CliRunner.Modes();

    public static IEnumerable<object[]> SabotageCases()
    {
        foreach (var mode in new[] { ExecutionMode.InProcess, ExecutionMode.ChildProcess })
        {
            yield return [mode, "tampered-track.vdo-proof.json", "invalid_object", 10];
            yield return [mode, "tampered-network.vdo-proof.json", "invalid_object", 10];
            yield return [mode, "tampered-protocol-version.vdo-proof.json", "unsupported_version", 14];
            yield return [mode, "tampered-object-id.vdo-proof.json", "invalid_object", 10];
            yield return [mode, "tampered-event-hash.vdo-proof.json", "invalid_object", 10];
            yield return [mode, "tampered-sequence.vdo-proof.json", "invalid_object", 10];
            yield return [mode, "tampered-role.vdo-proof.json", "invalid_object", 10];
            yield return [mode, "tampered-status.vdo-proof.json", "invalid_object", 10];
            yield return [mode, "tampered-observed-at.vdo-proof.json", "invalid_object", 10];
            yield return [mode, "tampered-details.vdo-proof.json", "invalid_object", 10];
            yield return [mode, "tampered-receipt-hash.vdo-proof.json", "invalid_object", 10];
            yield return [mode, "tampered-receipt-signature.vdo-proof.json", "invalid_object", 10];
            yield return [mode, "incomplete-receipt.vdo-proof.json", "invalid_object", 10];
            yield return [mode, "invalid-details-resigned.vdo-proof.json", "invalid_object", 10];
            yield return [mode, "foreign-track.vdo-proof.json", "malformed_anchor_receipt", 25];
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task Adapter_exported_postgresql_proof_is_valid_as_exported_offline(ExecutionMode mode)
    {
        var result = await CliRunner.VerifyAsync(
            mode,
            TestPaths.PostgreSqlVector("postgresql.vdo-proof.json"),
            TestPaths.PostgreSqlVector("trust-archive.json"));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(string.Empty, result.StandardError);
        Assert.Equal("VALID_AS_EXPORTED", result.Json.GetProperty("result").GetString());
        Assert.Equal(PostgreSqlVectorGenerator.ObjectId, result.Json.GetProperty("object_id").GetString());
        Assert.Equal("revoked", result.Json.GetProperty("state").GetString());
        Assert.Equal(3, result.Json.GetProperty("head_sequence").GetInt64());
        Assert.False(result.Json.GetProperty("current_register_state_checked").GetBoolean());
    }

    [Theory]
    [MemberData(nameof(SabotageCases))]
    public async Task Every_postgresql_receipt_field_class_fails_without_partial_success(
        ExecutionMode mode,
        string fileName,
        string errorCode,
        int exitCode)
    {
        var result = await CliRunner.VerifyAsync(
            mode,
            TestPaths.PostgreSqlVector(fileName),
            TestPaths.PostgreSqlVector("trust-archive.json"));

        Assert.Equal(exitCode, result.ExitCode);
        Assert.Equal(errorCode, result.ErrorCode);
        Assert.Equal("INVALID", result.Json.GetProperty("result").GetString());
        Assert.DoesNotContain("VALID_AS_EXPORTED", result.StandardOutput, StringComparison.Ordinal);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, result.Json.GetProperty("object_id").ValueKind);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, result.Json.GetProperty("head_sequence").ValueKind);
        Assert.Equal(string.Empty, result.StandardError);
    }
}
