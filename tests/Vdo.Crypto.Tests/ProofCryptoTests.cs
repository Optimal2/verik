// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using Vdo.Core;
using Vdo.Crypto;

namespace Vdo.Crypto.Tests;

public sealed class ProofCryptoTests
{
    [Fact]
    public void CompleteProofReturnsHeadOnlyAfterEverySignatureAndTrustCheck()
    {
        var fixture = SignedProofFixture.Create();
        var result = VdoProofCrypto.Verify(fixture.Proof, fixture.Archive);
        SyntheticFixtures.RequireValid(result);
        Assert.Equal(fixture.Proof.Head, result.Head);
        Assert.Equal(7, result.TrustArchiveVersion);
        Assert.Equal(fixture.Proof.ExportedAt, result.PolicyTime);
    }

    [Fact]
    public void UntrustedEmbeddedIssuerInvalidatesWholeOtherwiseValidProof()
    {
        var fixture = SignedProofFixture.Create();
        var archive = new VdoTrustArchive(8,
            fixture.Archive.Keys.Where(key => key.KeyId != fixture.Issuer.Public.KeyId).ToArray());
        var result = VdoProofCrypto.Verify(fixture.Proof, archive);
        SyntheticFixtures.RequireError(VdoErrorCodes.InvalidSignature, result);
        Assert.Contains("untrusted", result.Message, StringComparison.Ordinal);
        Assert.Null(result.Head);
    }

    [Fact]
    public void ExpiredIssuerPolicyInvalidatesWholeProofAtObjectTime()
    {
        var fixture = SignedProofFixture.Create();
        var keys = fixture.Archive.Keys.Select(key => key.KeyId == fixture.Issuer.Public.KeyId
            ? key with { ValidTo = VdoTime.Parse("2025-01-01T00:00:00.000Z") }
            : key).ToArray();
        var result = VdoProofCrypto.Verify(fixture.Proof, new VdoTrustArchive(8, keys));
        SyntheticFixtures.RequireError(VdoErrorCodes.InvalidSignature, result);
    }

    [Fact]
    public void BadProofSignatureNeverReturnsPartialValidHead()
    {
        var fixture = SignedProofFixture.Create();
        var signature = fixture.Proof.ProofSignature with { Value = Base64Url.Encode(new byte[64]) };
        var result = VdoProofCrypto.Verify(fixture.Proof with { ProofSignature = signature }, fixture.Archive);
        SyntheticFixtures.RequireError(VdoErrorCodes.InvalidSignature, result);
        Assert.Null(result.Head);
    }

    [Fact]
    public void UnknownAdditionalEventSignatureIsNotSilentlyIgnored()
    {
        var fixture = SignedProofFixture.Create();
        var unknown = SyntheticFixtures.Ed25519("unknown-cosigner");
        var changedEvent = fixture.Proof.History[0] with
        {
            Signatures = fixture.Proof.History[0].Signatures.Concat(
                [new Signature(unknown.Public.Suite, unknown.Public.KeyId, Base64Url.Encode(new byte[64]))]).ToArray(),
        };
        var unsignedProof = fixture.Proof with { History = [changedEvent] };
        var withHash = unsignedProof with { ProofHash = Base64Url.Encode(HashBindings.ComputeProofHash(unsignedProof)) };
        var changedProof = withHash with { ProofSignature = new VdoSigner().SignProof(withHash, fixture.Exporter.PrivateKey) };
        SyntheticFixtures.RequireError(VdoErrorCodes.InvalidSignature, VdoProofCrypto.Verify(changedProof, fixture.Archive));
    }

    [Fact]
    public void StructuralFailureKeepsItsErrorCodeWhenIssuerIsAlsoUntrusted()
    {
        var fixture = SignedProofFixture.Create();
        var archiveWithoutIssuer = new VdoTrustArchive(8,
            fixture.Archive.Keys.Where(key => key.KeyId != fixture.Issuer.Public.KeyId).ToArray());
        var receipt = fixture.Proof.Receipts[0] with { ReceiptHash = Base64Url.Encode(new byte[32]) };
        var changed = fixture.Proof with { Receipts = [receipt] };

        var result = VdoProofCrypto.Verify(changed, archiveWithoutIssuer);

        SyntheticFixtures.RequireError(VdoErrorCodes.InvalidObject, result);
    }

    [Fact]
    public void HashTamperingRetainsP01StableErrorCode()
    {
        var fixture = SignedProofFixture.Create();
        var changed = fixture.Proof with { Head = fixture.Proof.Head with { State = "revoked" } };
        SyntheticFixtures.RequireError(VdoErrorCodes.InvalidEvent, VdoProofCrypto.Verify(changed, fixture.Archive));
    }
}
