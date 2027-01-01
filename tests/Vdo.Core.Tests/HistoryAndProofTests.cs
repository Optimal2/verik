// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Vdo.Core;

namespace Vdo.Core.Tests;

public sealed class HistoryAndProofTests
{
    [Fact]
    public void GoldenProofMatchesHashAndReplaysToSequenceTwo()
    {
        var proof = GoldenProof();
        var expectedHash = TestVectors.Text("vdo-proof-v1", "revoked.proof_hash").Trim();
        var unsignedCanonical = TestVectors.Hex("vdo-proof-v1", "revoked.unsigned.canonical.hex");

        Assert.Equal(unsignedCanonical, JcsCanonicalizer.CanonicalizeValue(JsonModelMaps.Proof(proof, includeHashAndSignature: false)));
        Assert.Equal(expectedHash, Base64Url.Encode(HashBindings.ComputeProofHash(proof)));
        var hashInput = Encoding.ASCII.GetBytes(VdoConstants.ProofHashDomain).Concat(unsignedCanonical).ToArray();
        Assert.Equal(expectedHash, Base64Url.Encode(SHA256.HashData(hashInput)));

        var head = VdoProofValidator.ValidateStructureAndHashes(proof);
        Assert.Equal(2, head.Sequence);
        Assert.Equal("revoked", head.State);
        Assert.Equal(proof.History[2].EventHash, head.EventHash);
        Assert.Equal(proof.Head.Owner, head.Owner);
        foreach (var historyEvent in proof.History)
        {
            Assert.Equal(historyEvent.EventHash, Base64Url.Encode(HashBindings.ComputeEventHash(historyEvent)));
        }
    }

    [Fact]
    public void IssueOnlyHistoryHasActiveHeadAtSequenceZero()
    {
        var proof = GoldenProof();
        var head = VdoHistory.Replay(proof.Object, [proof.History[0]]);
        Assert.Equal(0, head.Sequence);
        Assert.Equal("active", head.State);
        Assert.Equal(proof.Object.Owner, head.Owner);
    }

    [Fact]
    public void SequenceGapIsInvalidEventAndProducesNoHead()
    {
        var proof = GoldenProof();
        var history = proof.History.ToArray();
        history[1] = history[1] with { Sequence = 3 };
        TestVectors.Error(VdoErrorCodes.InvalidEvent, () => VdoHistory.Replay(proof.Object, history));
    }

    [Fact]
    public void WrongPreviousHashIsInvalidEventAndProducesNoHead()
    {
        var proof = GoldenProof();
        var history = proof.History.ToArray();
        history[1] = history[1] with { PreviousHash = Base64Url.Encode(new byte[32]) };
        TestVectors.Error(VdoErrorCodes.InvalidEvent, () => VdoHistory.Replay(proof.Object, history));
    }

    [Fact]
    public void EventAfterTerminalRevokeIsRejected()
    {
        var proof = GoldenProof();
        var later = TestVectors.CreateEvent(
            proof.Object,
            3,
            "transfer",
            proof.Head.Owner,
            proof.Object.Owner,
            proof.Head.EventHash,
            VdoTime.Parse("2026-12-08T10:15:36.123Z"));
        var history = proof.History.Concat(new[] { later }).ToArray();
        TestVectors.Error(VdoErrorCodes.InvalidEvent, () => VdoHistory.Replay(proof.Object, history));
    }

    [Fact]
    public void TransferActorMustBeCurrentOwner()
    {
        var proof = GoldenProof();
        var invalidTransfer = TestVectors.CreateEvent(
            proof.Object,
            1,
            "transfer",
            proof.Object.Issuer,
            proof.Head.Owner,
            proof.History[0].EventHash,
            VdoTime.Parse("2026-12-08T10:15:32.123Z"));
        TestVectors.Error(VdoErrorCodes.InvalidEvent, () =>
            VdoHistory.Replay(proof.Object, new[] { proof.History[0], invalidTransfer }));
    }

    [Fact]
    public void WrongEventHashIsRejected()
    {
        var proof = GoldenProof();
        var history = proof.History.ToArray();
        history[1] = history[1] with { EventHash = Base64Url.Encode(new byte[32]) };
        TestVectors.Error(VdoErrorCodes.InvalidEvent, () => VdoHistory.Replay(proof.Object, history));
    }

    [Fact]
    public void NonCanonicalHistoryEnumIsRejected()
    {
        var json = ChangedProof(root => root["history"]![1]!["operation"] = "Transfer");
        TestVectors.Error(VdoErrorCodes.InvalidEvent, () => VdoJson.DeserializeProof(json));
    }

    [Fact]
    public void UnknownEventVersionIsRejected()
    {
        var json = ChangedProof(root => root["history"]![0]!["event_version"] = 2);
        TestVectors.Error(VdoErrorCodes.UnsupportedVersion, () => VdoJson.DeserializeProof(json));
    }

    [Fact]
    public void ProtocolIntegerMustUseAnIntegerToken()
    {
        var json = TestVectors.Text("vdo-proof-v1", "revoked.json").Replace(
            "\"event_version\": 1", "\"event_version\": 1.0", StringComparison.Ordinal);
        TestVectors.Error(VdoErrorCodes.InvalidEvent, () => VdoJson.DeserializeProof(json));
    }

    [Fact]
    public void NewerProofVersionIsRejected()
    {
        var json = ChangedProof(root => root["format"] = "vdo-proof-v2");
        TestVectors.Error(VdoErrorCodes.UnsupportedVersion, () => VdoJson.DeserializeProof(json));
    }

    [Fact]
    public void UnknownRequiredProofFieldIsRejected()
    {
        var json = ChangedProof(root => root["future_required_field"] = true);
        TestVectors.Error(VdoErrorCodes.InvalidObject, () => VdoJson.DeserializeProof(json));
    }

    [Fact]
    public void DeclaredHeadMustMatchReplayedHistory()
    {
        var proof = GoldenProof() with { Head = GoldenProof().Head with { Sequence = 1 } };
        TestVectors.Error(VdoErrorCodes.InvalidEvent, () => VdoProofValidator.ValidateStructureAndHashes(proof));
    }

    [Fact]
    public void ChangedClaimBreaksObjectAndHistoryBinding()
    {
        var proof = GoldenProof();
        using var claims = JsonDocument.Parse("{\"course\":\"DEMO-2\",\"synthetic\":true}");
        var changed = proof with { Object = proof.Object with { Claims = claims.RootElement.Clone() } };
        TestVectors.Error(VdoErrorCodes.InvalidEvent, () => VdoProofValidator.ValidateStructureAndHashes(changed));
    }

    [Fact]
    public void MissingFinalAuthoritativeHeadReceiptIsNotFinal()
    {
        var proof = GoldenProof();
        var pending = TestVectors.WithReceiptHash(proof.Receipts[0] with { Status = "pending" });
        var changed = proof with { Receipts = new[] { pending } };
        TestVectors.Error(VdoErrorCodes.NotFinal, () => VdoProofValidator.ValidateStructureAndHashes(changed));
    }

    [Fact]
    public void ReceiptSequenceAndHashMustIdentifyTheSameEvent()
    {
        var proof = GoldenProof();
        var wrong = TestVectors.WithReceiptHash(proof.Receipts[0] with { Sequence = 0 });
        var changed = proof with { Receipts = new[] { wrong } };
        TestVectors.Error(VdoErrorCodes.InvalidObject, () => VdoProofValidator.ValidateStructureAndHashes(changed));
    }

    [Fact]
    public void WrongProofHashIsRejected()
    {
        var proof = GoldenProof() with { ProofHash = Base64Url.Encode(new byte[32]) };
        TestVectors.Error(VdoErrorCodes.InvalidObject, () => VdoProofValidator.ValidateStructureAndHashes(proof));
    }

    [Fact]
    public void GoldenFilesAreLfUtf8WithoutBomAndProofSerializationIsByteDeterministic()
    {
        var vectorRoot = Path.Combine(AppContext.BaseDirectory, "test-vectors");
        foreach (var file in Directory.EnumerateFiles(vectorRoot, "*", SearchOption.AllDirectories))
        {
            var bytes = File.ReadAllBytes(file);
            Assert.DoesNotContain((byte)'\r', bytes);
            Assert.True(bytes.Length < 3 || bytes[0] != 0xef || bytes[1] != 0xbb || bytes[2] != 0xbf, $"BOM in {file}");
        }

        var canonical = TestVectors.Hex("vdo-proof-v1", "revoked.canonical.hex");
        var proof = VdoJson.DeserializeProof(canonical);
        Assert.Equal(canonical, VdoJson.SerializeProof(proof));
        Assert.Equal(
            TestVectors.Text("vdo-proof-v1", "revoked.proof_hash").Trim(),
            Base64Url.Encode(HashBindings.ComputeProofHash(proof)));
    }

    private static VdoProof GoldenProof() => VdoJson.DeserializeProof(TestVectors.Bytes("vdo-proof-v1", "revoked.json"));

    private static string ChangedProof(Action<System.Text.Json.Nodes.JsonObject> change) =>
        TestVectors.Mutate(TestVectors.Text("vdo-proof-v1", "revoked.json"), change);
}
