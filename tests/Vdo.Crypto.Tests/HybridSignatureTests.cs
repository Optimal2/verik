// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using Vdo.Core;
using Vdo.Crypto;

namespace Vdo.Crypto.Tests;

public sealed class HybridSignatureTests
{
    [Fact]
    public void DefaultFixtureNeverCreatesMLDsaSignature()
    {
        var fixture = SignedProofFixture.Create();
        var signatures = fixture.Proof.Object.IssuerSignature.Yield()
            .Concat(fixture.Proof.History.SelectMany(item => item.Signatures))
            .Concat(fixture.Proof.Receipts.Select(item => item.ReceiptSignature))
            .Concat(fixture.Proof.ProofSignature.Yield())
            .ToArray();

        Assert.All(signatures, signature =>
        {
            Assert.NotEqual(VdoConstants.Ed25519MLDsa44V1, signature.Suite);
            Assert.Equal(64, Base64Url.Decode(signature.Value).Length);
        });
    }

    [Fact]
    public void HybridObjectAndProofRoundTripAndVerifyOffline()
    {
        var fixture = SignedProofFixture.Create(hybrid: true);
        var exported = VdoJson.SerializeProof(fixture.Proof);
        var archiveBytes = VdoTrustArchiveJson.Serialize(fixture.Archive);
        var imported = VdoJson.DeserializeProof(exported);
        var archive = VdoTrustArchiveJson.Deserialize(archiveBytes);

        var result = VdoProofCrypto.Verify(imported, archive);

        SyntheticFixtures.RequireValid(result);
        Assert.Equal(VdoConstants.ObjectFormat, imported.Object.Format);
        Assert.Equal(VdoConstants.ProofFormat, imported.Format);
        Assert.Equal(VdoConstants.Ed25519MLDsa44V1, imported.ProofSignature.Suite);
        Assert.Equal(HybridSignatureProfile.SignatureLength, Base64Url.Decode(imported.ProofSignature.Value).Length);
    }

    [Fact]
    public void ChangedSignedPreimageIsRejectedWithInvalidSignature()
    {
        var fixture = SignedProofFixture.Create(hybrid: true);
        var preimage = HashBindings.ObjectSignaturePreimage(HashBindings.ComputeObjectHash(fixture.Proof.Object));
        var changed = preimage.ToArray();
        changed[^1] ^= 1;

        var result = new VdoVerifier().VerifyPreimage(changed, fixture.Issuer.Public, fixture.Proof.Object.IssuerSignature);

        SyntheticFixtures.RequireError(VdoErrorCodes.InvalidSignature, result);
    }

    [Fact]
    public void WrongHybridKeyIsRejectedWithInvalidSignature()
    {
        var fixture = SignedProofFixture.Create(hybrid: true);
        var other = SyntheticFixtures.Hybrid("wrong-key");
        var preimage = HashBindings.ObjectSignaturePreimage(HashBindings.ComputeObjectHash(fixture.Proof.Object));

        var result = new VdoVerifier().VerifyPreimage(preimage, other.Public, fixture.Proof.Object.IssuerSignature);

        SyntheticFixtures.RequireError(VdoErrorCodes.InvalidSignature, result);
    }

    [Fact]
    public void UnknownProfileIsRejectedWithUnsupportedAlgorithm()
    {
        var fixture = SignedProofFixture.Create(hybrid: true);
        var preimage = HashBindings.ObjectSignaturePreimage(HashBindings.ComputeObjectHash(fixture.Proof.Object));
        var unknown = fixture.Proof.Object.IssuerSignature with { Suite = "ed25519-mldsa65-v1" };

        var result = new VdoVerifier().VerifyPreimage(preimage, fixture.Issuer.Public, unknown);

        SyntheticFixtures.RequireError(VdoErrorCodes.UnsupportedAlgorithm, result);
    }

    [Fact]
    public void MissingMandatoryMLDsaComponentIsRejectedEvenWhenClassicalBytesRemain()
    {
        var fixture = SignedProofFixture.Create(hybrid: true);
        var raw = Base64Url.Decode(fixture.Proof.Object.IssuerSignature.Value);
        var missing = fixture.Proof.Object.IssuerSignature with
        {
            Value = Base64Url.Encode(raw.AsSpan(..HybridSignatureProfile.Ed25519SignatureLength)),
        };
        var preimage = HashBindings.ObjectSignaturePreimage(HashBindings.ComputeObjectHash(fixture.Proof.Object));

        var result = new VdoVerifier().VerifyPreimage(preimage, fixture.Issuer.Public, missing);

        SyntheticFixtures.RequireError(VdoErrorCodes.InvalidSignature, result);
    }

    [Fact]
    public void InvalidMandatoryMLDsaComponentIsRejectedEvenWhenClassicalComponentIsUnchanged()
    {
        var fixture = SignedProofFixture.Create(hybrid: true);
        var raw = Base64Url.Decode(fixture.Proof.Object.IssuerSignature.Value);
        raw[^1] ^= 1;
        var invalid = fixture.Proof.Object.IssuerSignature with { Value = Base64Url.Encode(raw) };
        var preimage = HashBindings.ObjectSignaturePreimage(HashBindings.ComputeObjectHash(fixture.Proof.Object));

        var result = new VdoVerifier().VerifyPreimage(preimage, fixture.Issuer.Public, invalid);

        SyntheticFixtures.RequireError(VdoErrorCodes.InvalidSignature, result);
    }

    [Fact]
    public void VerifierWithoutMLDsaProviderReportsUnsupportedAlgorithmWithoutClassicalFallback()
    {
        var fixture = SignedProofFixture.Create(hybrid: true);
        var verifier = new VdoVerifier(VdoSignatureSuiteRegistry.Classical);
        var preimage = HashBindings.ObjectSignaturePreimage(HashBindings.ComputeObjectHash(fixture.Proof.Object));

        var result = verifier.VerifyPreimage(preimage, fixture.Issuer.Public, fixture.Proof.Object.IssuerSignature);

        SyntheticFixtures.RequireError(VdoErrorCodes.UnsupportedAlgorithm, result);
    }

    [Fact]
    public void SigningProfileAndVerifierPolicyAreIndependent()
    {
        var hybrid = SignedProofFixture.Create(hybrid: true);
        var classical = SignedProofFixture.Create();

        SyntheticFixtures.RequireError(
            VdoErrorCodes.UnsupportedAlgorithm,
            VdoProofCrypto.Verify(hybrid.Proof, hybrid.Archive, policy: VdoSignatureVerificationPolicy.ClassicalOnly));
        SyntheticFixtures.RequireValid(VdoProofCrypto.Verify(
            hybrid.Proof,
            hybrid.Archive,
            policy: VdoSignatureVerificationPolicy.HybridRequired));
        SyntheticFixtures.RequireError(
            VdoErrorCodes.UnsupportedAlgorithm,
            VdoProofCrypto.Verify(classical.Proof, classical.Archive, policy: VdoSignatureVerificationPolicy.HybridRequired));
    }

    [Fact]
    public void HybridSuiteResolvesProviderOnlyWhenHybridCryptographyIsUsed()
    {
        var fixture = SignedProofFixture.Create(hybrid: true);
        var resolutions = 0;
        var suite = new Ed25519MLDsa44SignatureSuite(() =>
        {
            resolutions++;
            return new BouncyCastleMLDsaProvider();
        });
        var publicKey = Base64Url.Decode(fixture.Issuer.Public.PublicKey);
        var reference = suite.CreateKeyReference(publicKey);

        Assert.Equal(0, resolutions);

        var preimage = HashBindings.ObjectSignaturePreimage(HashBindings.ComputeObjectHash(fixture.Proof.Object));
        var rawSignature = suite.Sign(fixture.Issuer.PrivateKey, reference, preimage);
        var signature = new Signature(suite.Id, reference.KeyId, Base64Url.Encode(rawSignature));

        Assert.Equal(1, resolutions);
        Assert.True(suite.Verify(reference, preimage, signature).IsValid);
        Assert.Equal(1, resolutions);
    }

    [Theory]
    [InlineData(MLDsaParameterSet.MLDsa44, 1312, 2560, 2420, 1344, 2592, 2484, 1792, 3312)]
    [InlineData(MLDsaParameterSet.MLDsa65, 1952, 4032, 3309, 1984, 4064, 3373, 2646, 4498)]
    [InlineData(MLDsaParameterSet.MLDsa87, 2592, 4896, 4627, 2624, 4928, 4691, 3499, 6255)]
    public void BouncyCastleParameterSetSizesMatchFips204Profile(
        MLDsaParameterSet parameterSet,
        int publicKeyLength,
        int privateKeyLength,
        int signatureLength,
        int hybridPublicKeyLength,
        int hybridPrivateKeyLength,
        int hybridSignatureLength,
        int exportedPublicKeyCharacters,
        int exportedSignatureCharacters)
    {
        var provider = new BouncyCastleMLDsaProvider();
        var key = provider.GenerateKey(parameterSet);
        var message = "synthetic FIPS 204 size measurement"u8.ToArray();

        var signature = provider.Sign(key.PrivateKey, message, parameterSet);

        Assert.Equal(publicKeyLength, key.PublicKey.Length);
        Assert.Equal(privateKeyLength, key.PrivateKey.Length);
        Assert.Equal(signatureLength, signature.Length);
        Assert.Equal(hybridPublicKeyLength, HybridSignatureProfile.Ed25519PublicKeyLength + key.PublicKey.Length);
        Assert.Equal(hybridPrivateKeyLength, HybridSignatureProfile.Ed25519PrivateKeyLength + key.PrivateKey.Length);
        Assert.Equal(hybridSignatureLength, HybridSignatureProfile.Ed25519SignatureLength + signature.Length);
        Assert.Equal(exportedPublicKeyCharacters, Base64Url.Encode(new byte[hybridPublicKeyLength]).Length);
        Assert.Equal(exportedSignatureCharacters, Base64Url.Encode(new byte[hybridSignatureLength]).Length);
        Assert.True(provider.Verify(key.PublicKey, message, signature, parameterSet));
    }
}

internal static class HybridSignatureTestEnumerableExtensions
{
    internal static IEnumerable<T> Yield<T>(this T value)
    {
        yield return value;
    }
}
