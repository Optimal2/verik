// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

namespace Vdo.Cli.Tests;

public sealed class OfflineAcceptanceTests
{
    public static IEnumerable<object[]> Modes() => CliRunner.Modes();

    public static IEnumerable<object[]> SabotageCases()
    {
        foreach (var mode in new[] { ExecutionMode.InProcess, ExecutionMode.ChildProcess })
        {
            yield return [mode, "tampered-claim.vdo-proof.json", "invalid_event", 11];
            yield return [mode, "tampered-recipient.vdo-proof.json", "invalid_event", 11];
            yield return [mode, "tampered-event-hash.vdo-proof.json", "invalid_event", 11];
            yield return [mode, "tampered-receipt-detail.vdo-proof.json", "invalid_object", 10];
            yield return [mode, "tampered-proof-signature.vdo-proof.json", "invalid_signature", 12];
            yield return [mode, "invalid-receipt-profile-resigned.vdo-proof.json", "invalid_object", 10];
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task Valid_memory_proof_is_valid_as_exported_with_required_metadata(ExecutionMode mode)
    {
        var result = await CliRunner.VerifyAsync(mode, TestPaths.Vector("active.vdo-proof.json"));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(string.Empty, result.StandardError);
        var json = result.Json;
        Assert.Equal("VALID_AS_EXPORTED", json.GetProperty("result").GetString());
        Assert.Equal("66666666-6666-4666-8666-666666666666", json.GetProperty("object_id").GetString());
        Assert.Equal("active", json.GetProperty("state").GetString());
        Assert.Equal(1, json.GetProperty("head_sequence").GetInt64());
        Assert.False(string.IsNullOrWhiteSpace(json.GetProperty("head_event_hash").GetString()));
        Assert.Equal("2026-02-03T10:20:30.123Z", json.GetProperty("exported_at").GetString());
        Assert.False(json.GetProperty("current_register_state_checked").GetBoolean());
        Assert.Contains("Nuvarande registertillstånd har inte kontrollerats.", result.StandardOutput, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(SabotageCases))]
    public async Task Every_single_field_sabotage_is_all_or_nothing_failure(
        ExecutionMode mode,
        string fileName,
        string errorCode,
        int exitCode)
    {
        var result = await CliRunner.VerifyAsync(mode, TestPaths.Vector(fileName));

        Assert.Equal(exitCode, result.ExitCode);
        Assert.Equal(errorCode, result.ErrorCode);
        Assert.Equal("INVALID", result.Json.GetProperty("result").GetString());
        Assert.DoesNotContain("VALID_AS_EXPORTED", result.StandardOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("StackTrace", result.StandardOutput, StringComparison.Ordinal);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, result.Json.GetProperty("head_sequence").ValueKind);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task Revoked_history_is_valid_as_exported_but_never_approved_for_further_use(ExecutionMode mode)
    {
        var result = await CliRunner.VerifyAsync(mode, TestPaths.Vector("revoked.vdo-proof.json"), json: false);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Resultat: VALID_AS_EXPORTED", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("Tillstånd vid exporten: revoked", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("inte ett godkännande för fortsatt användning", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("Nuvarande registertillstånd har inte kontrollerats.", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("händelsehash", result.StandardOutput, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task Old_export_is_unchanged_when_register_later_becomes_revoked(ExecutionMode mode)
    {
        var scenario = await OfflineVectorGenerator.CreateActiveScenarioAsync();
        var proofPath = TestPaths.Vector("active.vdo-proof.json");
        var before = await CliRunner.VerifyAsync(mode, proofPath);
        Assert.NotNull(scenario.RevokeAfterExportAsync);
        await scenario.RevokeAfterExportAsync();
        var after = await CliRunner.VerifyAsync(mode, proofPath);

        Assert.Equal(0, before.ExitCode);
        Assert.Equal(before.StandardOutput, after.StandardOutput);
        Assert.Equal("active", after.Json.GetProperty("state").GetString());
        Assert.False(after.Json.GetProperty("current_register_state_checked").GetBoolean());
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task Payload_match_and_mismatch_have_stable_outcomes(ExecutionMode mode)
    {
        var proof = TestPaths.Vector("active.vdo-proof.json");
        var match = await CliRunner.VerifyAsync(mode, proof, payloadPath: TestPaths.Vector("payload.bin"));
        var mismatch = await CliRunner.VerifyAsync(mode, proof, payloadPath: TestPaths.Vector("other-payload.bin"));

        Assert.Equal(0, match.ExitCode);
        Assert.True(match.Json.GetProperty("payload_checked").GetBoolean());
        Assert.Equal(20, mismatch.ExitCode);
        Assert.Equal("payload_mismatch", mismatch.ErrorCode);
        Assert.DoesNotContain("VALID_AS_EXPORTED", mismatch.StandardOutput, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task Payload_for_object_without_payload_is_rejected(ExecutionMode mode)
    {
        var result = await CliRunner.VerifyAsync(
            mode,
            TestPaths.Vector("revoked.vdo-proof.json"),
            payloadPath: TestPaths.Vector("payload.bin"));

        Assert.Equal(20, result.ExitCode);
        Assert.Equal("payload_mismatch", result.ErrorCode);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task Unknown_trust_anchor_and_newer_format_are_rejected_without_fallback(ExecutionMode mode)
    {
        var proof = TestPaths.Vector("active.vdo-proof.json");
        var unknownAnchor = await CliRunner.VerifyAsync(
            mode,
            proof,
            TestPaths.Vector("unknown-anchor-trust-archive.json"));
        var newerVersion = await CliRunner.VerifyAsync(mode, TestPaths.Vector("newer-version.vdo-proof.json"));

        Assert.Equal(12, unknownAnchor.ExitCode);
        Assert.Equal("invalid_signature", unknownAnchor.ErrorCode);
        Assert.Equal(14, newerVersion.ExitCode);
        Assert.Equal("unsupported_version", newerVersion.ErrorCode);
        Assert.DoesNotContain("VALID_AS_EXPORTED", unknownAnchor.StandardOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("VALID_AS_EXPORTED", newerVersion.StandardOutput, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task Missing_invalid_and_oversized_files_have_stable_safe_errors(ExecutionMode mode)
    {
        using var temporary = new TemporaryTestDirectory();
        var missing = temporary.File("missing.json");
        var invalid = temporary.File("invalid.json");
        var oversizedProof = temporary.File("oversized-proof.json");
        var oversizedTrust = temporary.File("oversized-trust.json");
        await File.WriteAllTextAsync(invalid, "{not-json");
        await using (var stream = File.Create(oversizedProof))
        {
            stream.SetLength(16 * 1024 * 1024 + 1L);
        }

        await using (var stream = File.Create(oversizedTrust))
        {
            stream.SetLength(1024 * 1024 + 1L);
        }

        var missingResult = await CliRunner.VerifyAsync(mode, missing);
        var invalidResult = await CliRunner.VerifyAsync(mode, invalid);
        var oversizedProofResult = await CliRunner.VerifyAsync(mode, oversizedProof);
        var oversizedTrustResult = await CliRunner.VerifyAsync(
            mode,
            TestPaths.Vector("active.vdo-proof.json"),
            oversizedTrust);
        var missingPayloadResult = await CliRunner.VerifyAsync(
            mode,
            TestPaths.Vector("active.vdo-proof.json"),
            payloadPath: temporary.File("missing-payload.bin"));

        AssertFailure(missingResult, 3, "input_unavailable");
        AssertFailure(invalidResult, 10, "invalid_object");
        AssertFailure(oversizedProofResult, 4, "input_too_large");
        AssertFailure(oversizedTrustResult, 4, "input_too_large");
        AssertFailure(missingPayloadResult, 3, "input_unavailable");
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task Invalid_command_lines_have_stable_usage_error(ExecutionMode mode)
    {
        var noCommand = await CliRunner.RunAsync(mode, ["--json"]);
        var duplicateTrust = await CliRunner.RunAsync(mode,
        [
            "verify", TestPaths.Vector("active.vdo-proof.json"),
            "--trust", TestPaths.Vector("trust-archive.json"),
            "--trust", TestPaths.Vector("trust-archive.json"), "--json",
        ]);
        var unknownFlag = await CliRunner.RunAsync(mode,
            ["verify", TestPaths.Vector("active.vdo-proof.json"), "--trust", TestPaths.Vector("trust-archive.json"), "--unknown", "--json"]);

        AssertFailure(noCommand, 2, "invalid_arguments");
        AssertFailure(duplicateTrust, 2, "invalid_arguments");
        AssertFailure(unknownFlag, 2, "invalid_arguments");
    }

    [Theory]
    [InlineData("adversarial/nil-proof-id.vdo-proof.json", "trust-archive.json", 10, "invalid_object")]
    [InlineData("adversarial/ed25519-identity-issuer.vdo-proof.json", "adversarial/ed25519-identity-issuer-trust-archive.json", 12, "invalid_signature")]
    [InlineData("adversarial/ed25519-noncanonical-issuer.vdo-proof.json", "adversarial/ed25519-noncanonical-issuer-trust-archive.json", 12, "invalid_signature")]
    [InlineData("adversarial/untrusted-issuer-and-tampered-receipt.vdo-proof.json", "adversarial/untrusted-issuer-trust-archive.json", 10, "invalid_object")]
    [InlineData("adversarial/non-string-proof-format.vdo-proof.json", "trust-archive.json", 10, "invalid_object")]
    [InlineData("adversarial/non-string-object-format.vdo-proof.json", "trust-archive.json", 10, "invalid_object")]
    [InlineData("active.vdo-proof.json", "adversarial/off-curve-p256-trust-archive.json", 10, "invalid_object")]
    [InlineData("active.vdo-proof.json", "adversarial/lone-surrogate-trust-archive.json", 10, "invalid_object")]
    public async Task Committed_core_adversarial_vectors_have_stable_matching_failures(
        string proof,
        string trust,
        int exitCode,
        string errorCode)
    {
        var result = await CliRunner.VerifyAsync(
            ExecutionMode.InProcess,
            TestPaths.Vector(proof),
            TestPaths.Vector(trust));

        AssertFailure(result, exitCode, errorCode);
    }

    private static void AssertFailure(CliRunResult result, int exitCode, string errorCode)
    {
        Assert.Equal(exitCode, result.ExitCode);
        Assert.Equal(errorCode, result.ErrorCode);
        Assert.Equal("INVALID", result.Json.GetProperty("result").GetString());
        Assert.DoesNotContain("VALID_AS_EXPORTED", result.StandardOutput, StringComparison.Ordinal);
        Assert.DoesNotContain(" at ", result.StandardOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("StackTrace", result.StandardOutput, StringComparison.Ordinal);
        Assert.Equal(string.Empty, result.StandardError);
    }
}
