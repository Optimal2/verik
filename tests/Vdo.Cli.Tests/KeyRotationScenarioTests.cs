// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text;
using Vdo.Core;
using Vdo.Crypto;

namespace Vdo.Cli.Tests;

public sealed class KeyRotationScenarioTests
{
    public static IEnumerable<object[]> ValidVectorCases()
    {
        foreach (var mode in new[] { ExecutionMode.InProcess, ExecutionMode.ChildProcess })
        {
            yield return [mode, "rotated-history.vdo-proof.json"];
            yield return [mode, "rotated-history-legacy-exporter.vdo-proof.json"];
        }
    }

    public static IEnumerable<object[]> TamperVectorCases()
    {
        foreach (var mode in new[] { ExecutionMode.InProcess, ExecutionMode.ChildProcess })
        {
            yield return [mode, "compromised-owner-trust-archive-v2.json", "rotated-history.vdo-proof.json", "invalid_signature", 12];
            yield return [mode, "compromised-register-trust-archive-v2.json", "rotated-history.vdo-proof.json", "invalid_signature", 12];
            yield return [mode, "compromised-issuer-trust-archive-v2.json", "rotated-history.vdo-proof.json", "invalid_signature", 12];
            yield return [mode, "missing-owner-trust-archive-v2.json", "rotated-history.vdo-proof.json", "invalid_signature", 12];
            yield return [mode, "missing-issuer-trust-archive-v2.json", "rotated-history.vdo-proof.json", "invalid_signature", 12];
            yield return [mode, "wrong-role-trust-archive-v2.json", "rotated-history.vdo-proof.json", "invalid_signature", 12];
            yield return [mode, "gap-trust-archive-v2.json", "rotated-history.vdo-proof.json", "invalid_signature", 12];
            yield return [mode, "duplicate-key-trust-archive-v2.json", "rotated-history.vdo-proof.json", "invalid_object", 10];
            yield return [mode, "tampered-trust-archive-v2.json", "rotated-history.vdo-proof.json", "invalid_object", 10];
            yield return [mode, "trust-archive-v2.json", "outside-validity-exporter.vdo-proof.json", "invalid_signature", 12];
        }
    }

    public static IEnumerable<object[]> CompromiseBoundaries()
    {
        foreach (var role in new[] { "issuer", "owner", "register", "exporter" })
        {
            yield return [role, true];
            yield return [role, false];
        }
    }

    [Theory]
    [MemberData(nameof(ValidVectorCases))]
    public async Task All_four_key_generations_remain_valid_in_exported_history(ExecutionMode mode, string proofName)
    {
        var result = await CliRunner.VerifyAsync(
            mode,
            TestPaths.RotationVector(proofName),
            TestPaths.RotationVector("trust-archive-v2.json"));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("VALID_AS_EXPORTED", result.Json.GetProperty("result").GetString());
        Assert.Equal("revoked", result.Json.GetProperty("state").GetString());
        Assert.Equal(3, result.Json.GetProperty("head_sequence").GetInt64());
        Assert.Equal(14, result.Json.GetProperty("trust_archive_version").GetInt32());
        Assert.False(result.Json.GetProperty("current_register_state_checked").GetBoolean());
    }

    [Theory]
    [MemberData(nameof(TamperVectorCases))]
    public async Task Rotation_tamper_vectors_have_stable_all_or_nothing_failures(
        ExecutionMode mode,
        string archiveName,
        string proofName,
        string errorCode,
        int exitCode)
    {
        var result = await CliRunner.VerifyAsync(
            mode,
            TestPaths.RotationVector(proofName),
            TestPaths.RotationVector(archiveName));

        Assert.Equal(exitCode, result.ExitCode);
        Assert.Equal(errorCode, result.ErrorCode);
        Assert.Equal("INVALID", result.Json.GetProperty("result").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, result.Json.GetProperty("head_sequence").ValueKind);
        Assert.DoesNotContain("VALID_AS_EXPORTED", result.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Missing_historical_owner_names_key_and_event_index_in_verifier_and_cli()
    {
        var scenario = RotationVectorGenerator.Create();
        var keyId = scenario.Keys.OwnerFirst.Public.KeyId;
        var result = VdoProofCrypto.Verify(scenario.Proof, scenario.WithoutKey(keyId));

        Assert.Equal(VdoErrorCodes.InvalidSignature, result.ErrorCode);
        Assert.Contains("History event 1", result.Message, StringComparison.Ordinal);
        Assert.Contains(keyId, result.Message, StringComparison.Ordinal);
        var issuerResult = VdoProofCrypto.Verify(
            scenario.Proof,
            scenario.WithoutKey(scenario.Keys.IssuerOld.Public.KeyId));
        Assert.Equal(VdoErrorCodes.InvalidSignature, issuerResult.ErrorCode);
        Assert.Contains("History event 0", issuerResult.Message, StringComparison.Ordinal);
        Assert.Contains(scenario.Keys.IssuerOld.Public.KeyId, issuerResult.Message, StringComparison.Ordinal);

        var cli = await CliRunner.VerifyAsync(
            ExecutionMode.InProcess,
            TestPaths.RotationVector("rotated-history.vdo-proof.json"),
            TestPaths.RotationVector("missing-owner-trust-archive-v2.json"));
        var detail = cli.Json.GetProperty("detail").GetString();
        Assert.Contains("History event 1", detail, StringComparison.Ordinal);
        Assert.Contains(keyId, detail, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(CompromiseBoundaries))]
    public void Compromised_from_rejects_at_and_after_T_but_not_before(string role, bool atCompromiseTime)
    {
        var scenario = RotationVectorGenerator.Create();
        var (keyId, compromiseFrom, proof) = role switch
        {
            "issuer" => (scenario.Keys.IssuerOld.Public.KeyId, RotationVectorGenerator.IssueAt, scenario.Proof),
            "owner" => (scenario.Keys.OwnerFirst.Public.KeyId, RotationVectorGenerator.FirstTransferAt, scenario.Proof),
            "register" => (scenario.Keys.RegisterOld.Public.KeyId, RotationVectorGenerator.SecondReceiptAt, scenario.Proof),
            "exporter" => (scenario.Keys.ExporterOld.Public.KeyId, RotationVectorGenerator.LegacyExportedAt, scenario.LegacyProof),
            _ => throw new ArgumentOutOfRangeException(nameof(role)),
        };
        var policyTime = atCompromiseTime ? compromiseFrom : compromiseFrom.AddMilliseconds(1);
        var archive = scenario.WithKey(keyId, key => key with { CompromisedFrom = policyTime });

        var result = VdoProofCrypto.Verify(proof, archive);

        if (atCompromiseTime)
        {
            Assert.Equal(VdoErrorCodes.InvalidSignature, result.ErrorCode);
            Assert.Contains("compromised from", result.Message, StringComparison.Ordinal);
        }
        else
        {
            Assert.True(result.IsValid, result.Message);
        }
    }

    [Fact]
    public void Every_rotated_role_is_rejected_outside_its_event_time_validity_window()
    {
        var scenario = RotationVectorGenerator.Create();
        var verifier = new VdoTrustedVerifier();
        var signer = new VdoSigner();

        var changedObject = scenario.Proof.Object with { CreatedAt = RotationVectorGenerator.OldIssuerValidTo };
        changedObject = changedObject with { IssuerSignature = signer.SignObject(changedObject, scenario.Keys.IssuerOld.PrivateKey) };
        Assert.Equal(VdoErrorCodes.InvalidSignature, verifier.VerifyObject(changedObject, scenario.Archive).ErrorCode);

        var changedEvent = RotationVectorGenerator.SignEvent(
            scenario.Proof.History[1] with { OccurredAt = RotationVectorGenerator.FirstOwnerValidTo },
            scenario.Keys.OwnerFirst);
        Assert.Equal(
            VdoErrorCodes.InvalidSignature,
            verifier.VerifyEvent(changedEvent, RotationVectorGenerator.Network, scenario.Archive).ErrorCode);

        var changedReceipt = RotationVectorGenerator.SignReceipt(
            scenario.Proof.Receipts[0] with { ObservedAt = RotationVectorGenerator.OldRegisterValidTo },
            scenario.Keys.RegisterOld);
        Assert.Equal(VdoErrorCodes.InvalidSignature, verifier.VerifyReceipt(changedReceipt, scenario.Archive).ErrorCode);

        var changedProof = RotationVectorGenerator.SignProof(scenario.LegacyProof with
        {
            ExportedAt = RotationVectorGenerator.OldExporterValidTo,
        }, scenario.Keys.ExporterOld);
        Assert.Equal(
            VdoErrorCodes.InvalidSignature,
            verifier.VerifyProofSignature(changedProof, RotationVectorGenerator.Network, scenario.Archive).ErrorCode);
    }

    [Fact]
    public void Rotated_issuer_revoke_requires_explicit_archive_successor_policy()
    {
        var scenario = RotationVectorGenerator.Create();

        Assert.Equal(
            VdoErrorCodes.InvalidEvent,
            Assert.Throws<VdoFormatException>(() => VdoProofValidator.ValidateStructureAndHashes(scenario.Proof)).ErrorCode);
        var head = VdoProofValidator.ValidateStructureAndHashes(scenario.Proof, scenario.Archive.IsAuthorizedIssuerSuccessor);
        Assert.Equal(scenario.Proof.Head, head);

        var withoutSuccessorLink = scenario.WithKey(
            scenario.Keys.IssuerOld.Public.KeyId,
            key => key with { Successor = null });
        Assert.Equal(
            VdoErrorCodes.InvalidEvent,
            Assert.Throws<VdoFormatException>(() =>
                VdoProofValidator.ValidateStructureAndHashes(scenario.Proof, withoutSuccessorLink.IsAuthorizedIssuerSuccessor)).ErrorCode);
    }

    [Fact]
    public void Rotation_vectors_are_reproducible_lf_utf8_without_bom()
    {
        var generated = RotationVectorGenerator.Generate();
        if (Environment.GetEnvironmentVariable("VDO_WRITE_OFFLINE_VECTORS") == "1")
        {
            Directory.CreateDirectory(TestPaths.RotationVectorDirectory);
            foreach (var file in generated)
            {
                File.WriteAllBytes(TestPaths.RotationVector(file.Key), file.Value);
            }
        }

        foreach (var expected in generated)
        {
            var actual = File.ReadAllBytes(TestPaths.RotationVector(expected.Key));
            Assert.Equal(expected.Value, actual);
            Assert.DoesNotContain((byte)'\r', actual);
            Assert.False(actual.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }));
            Assert.Equal(Encoding.UTF8.GetString(expected.Value), Encoding.UTF8.GetString(actual));
        }
    }
}
