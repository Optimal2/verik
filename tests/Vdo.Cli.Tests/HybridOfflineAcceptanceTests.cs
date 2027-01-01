// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text.Json;
using System.Text.Json.Nodes;
using Vdo.Core;
using Vdo.Crypto;

namespace Vdo.Cli.Tests;

public sealed class HybridOfflineAcceptanceTests
{
    [Theory]
    [MemberData(nameof(Modes))]
    public async Task Hybrid_export_is_verified_offline_by_dotnet_cli(ExecutionMode mode)
    {
        using var directory = new TemporaryTestDirectory();
        var scenario = await OfflineVectorGenerator.CreateHybridScenarioAsync();
        var proofPath = directory.File("hybrid.vdo-proof.json");
        var trustPath = directory.File("hybrid-trust-archive.json");
        var payloadPath = directory.File("payload.bin");
        await File.WriteAllBytesAsync(proofPath, VdoJson.SerializeProof(scenario.Proof, indented: true));
        await File.WriteAllBytesAsync(trustPath, VdoTrustArchiveJson.Serialize(scenario.Archive, indented: true));
        await File.WriteAllBytesAsync(payloadPath, "synthetic-hybrid-original\n"u8.ToArray());

        var result = await CliRunner.VerifyAsync(
            mode,
            proofPath,
            trustPath,
            payloadPath,
            signaturePolicy: "require-hybrid");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("VALID_AS_EXPORTED", result.Json.GetProperty("result").GetString());
        Assert.True(result.Json.GetProperty("payload_checked").GetBoolean());

        await File.WriteAllBytesAsync(payloadPath, "synthetic-hybrid-CHANGED\n"u8.ToArray());
        var changedPayload = await CliRunner.VerifyAsync(mode, proofPath, trustPath, payloadPath);
        Assert.NotEqual(0, changedPayload.ExitCode);
        Assert.Equal("payload_mismatch", changedPayload.ErrorCode);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task Same_committed_export_is_valid_in_dotnet_and_python_verifiers(ExecutionMode mode)
    {
        var result = await CliRunner.VerifyAsync(
            mode,
            TestPaths.HybridVector("hybrid.vdo-proof.json"),
            TestPaths.HybridVector("trust-archive.json"),
            TestPaths.HybridVector("payload.bin"),
            signaturePolicy: "require-hybrid");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("VALID_AS_EXPORTED", result.Json.GetProperty("result").GetString());
        Assert.True(result.Json.GetProperty("payload_checked").GetBoolean());
    }

    [Fact]
    public async Task Classical_only_policy_and_missing_ML_DSA_component_are_not_downgraded()
    {
        using var directory = new TemporaryTestDirectory();
        var scenario = await OfflineVectorGenerator.CreateHybridScenarioAsync();
        var proofPath = directory.File("hybrid.vdo-proof.json");
        var trustPath = directory.File("hybrid-trust-archive.json");
        await File.WriteAllBytesAsync(proofPath, VdoJson.SerializeProof(scenario.Proof, indented: true));
        await File.WriteAllBytesAsync(trustPath, VdoTrustArchiveJson.Serialize(scenario.Archive, indented: true));

        var policyResult = await CliRunner.VerifyAsync(
            ExecutionMode.InProcess,
            proofPath,
            trustPath,
            signaturePolicy: "classical-only");
        Assert.NotEqual(0, policyResult.ExitCode);
        Assert.Equal(VdoErrorCodes.UnsupportedAlgorithm, policyResult.ErrorCode);

        var root = JsonNode.Parse(await File.ReadAllBytesAsync(proofPath))!.AsObject();
        var signature = root["proof_signature"]!;
        var raw = Base64Url.Decode(signature["value"]!.GetValue<string>());
        signature["value"] = Base64Url.Encode(raw.AsSpan(..HybridSignatureProfile.Ed25519SignatureLength));
        await File.WriteAllBytesAsync(proofPath, JsonSerializer.SerializeToUtf8Bytes(root));
        var missingResult = await CliRunner.VerifyAsync(ExecutionMode.InProcess, proofPath, trustPath);
        Assert.NotEqual(0, missingResult.ExitCode);
        Assert.Equal(VdoErrorCodes.InvalidSignature, missingResult.ErrorCode);
    }

    public static IEnumerable<object[]> Modes() => CliRunner.Modes();
}
