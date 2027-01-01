// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Globalization;
using System.Text.Json;
using Vdo.Cli;
using Vdo.Core;
using Vdo.Crypto;

namespace Vdo.Acceptance.Tests;

public sealed class ThreatModelTests
{
    [Fact]
    public async Task ReorderedSignedHistoryIsInvalidEventWithoutPartialSuccess()
    {
        var harness = new CoreAcceptanceHarness();
        var issue = harness.CreateIssue("threat-model-reorder-issue");
        _ = await harness.Register.Issue(issue);
        var firstHead = await harness.Register.GetHead(issue.Object.ObjectId);
        _ = await harness.Register.Transfer(CoreAcceptanceHarness.CreateTransfer(
            issue.Object, firstHead, harness.OwnerA, harness.OwnerB, "threat-model-reorder-first"));
        var secondHead = await harness.Register.GetHead(issue.Object.ObjectId);
        _ = await harness.Register.Transfer(CoreAcceptanceHarness.CreateTransfer(
            issue.Object, secondHead, harness.OwnerB, harness.OwnerC, "threat-model-reorder-second"));
        var original = await harness.ExportProofAsync(harness.Register, issue.Object.ObjectId);
        var reordered = original.History.ToArray();
        (reordered[1], reordered[2]) = (reordered[2], reordered[1]);

        var result = VdoProofCrypto.Verify(original with { History = reordered }, harness.Archive);

        Assert.True(VdoProofCrypto.Verify(original, harness.Archive).IsValid);
        Assert.False(result.IsValid, result.Message);
        Assert.Equal(VdoErrorCodes.InvalidEvent, result.ErrorCode);
        Assert.Null(result.Head);
    }

    [Fact]
    public async Task CorrectlyResignedProofCannotBeReplayedForAnotherObject()
    {
        var harness = new CoreAcceptanceHarness();
        var originalIssue = harness.CreateIssue("threat-model-replay-original");
        var otherIssue = harness.CreateIssue("threat-model-replay-other");
        _ = await harness.Register.Issue(originalIssue);
        _ = await harness.Register.Issue(otherIssue);
        var original = await harness.ExportProofAsync(harness.Register, originalIssue.Object.ObjectId);
        var replayed = original with { Object = otherIssue.Object };
        replayed = replayed with { ProofHash = Base64Url.Encode(HashBindings.ComputeProofHash(replayed)) };
        replayed = replayed with
        {
            ProofSignature = new VdoSigner().SignProof(replayed, harness.Exporter.PrivateKey),
        };

        var result = VdoProofCrypto.Verify(replayed, harness.Archive);

        Assert.True(VdoProofCrypto.Verify(original, harness.Archive).IsValid);
        Assert.False(result.IsValid, result.Message);
        Assert.Equal(VdoErrorCodes.InvalidEvent, result.ErrorCode);
        Assert.Null(result.Head);
    }

    [Fact]
    public async Task TruncatedProofFileReturnsInvalidObjectWithoutPartialMetadata()
    {
        var harness = new CoreAcceptanceHarness();
        var issue = harness.CreateIssue("threat-model-truncated-issue");
        _ = await harness.Register.Issue(issue);
        var original = await harness.ExportProofAsync(harness.Register, issue.Object.ObjectId);
        var proofBytes = VdoJson.SerializeProof(original);
        var scratch = Environment.GetEnvironmentVariable("VERIK_TEST_SCRATCH") ?? Path.GetTempPath();
        var directory = Path.Combine(scratch, $"vdo-threat-model-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var proofPath = Path.Combine(directory, "truncated.vdo-proof.json");
        var trustPath = Path.Combine(directory, "trust-archive.json");
        try
        {
            await File.WriteAllBytesAsync(proofPath, proofBytes[..(proofBytes.Length / 2)]);
            await File.WriteAllBytesAsync(trustPath, VdoTrustArchiveJson.Serialize(harness.Archive));
            using var output = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };

            var exitCode = VdoCliApplication.Run(
                ["verify", proofPath, "--trust", trustPath, "--json"], output);

            Assert.Equal(10, exitCode);
            using var report = JsonDocument.Parse(output.ToString());
            Assert.Equal("INVALID", report.RootElement.GetProperty("result").GetString());
            Assert.Equal("invalid_object", report.RootElement.GetProperty("error_code").GetString());
            Assert.Equal(JsonValueKind.Null, report.RootElement.GetProperty("object_id").ValueKind);
            Assert.Equal(JsonValueKind.Null, report.RootElement.GetProperty("head_sequence").ValueKind);
            Assert.DoesNotContain("StackTrace", output.ToString(), StringComparison.Ordinal);
            Assert.True(VdoProofCrypto.Verify(original, harness.Archive).IsValid);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
