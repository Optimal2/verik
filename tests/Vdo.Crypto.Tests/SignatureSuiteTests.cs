// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using Vdo.Core;
using Vdo.Crypto;

namespace Vdo.Crypto.Tests;

public sealed class SignatureSuiteTests
{
    private static readonly VdoSigner Signer = new();
    private static readonly VdoVerifier Verifier = new();

    [Fact]
    public void Rfc8032Ed25519PrimitiveVectorsPass()
    {
        using var document = JsonDocument.Parse(VectorBytes("rfc8032-ed25519.json"));
        Assert.Equal("SYNTHETIC-TEST-ONLY", document.RootElement.GetProperty("private_key_label").GetString());
        foreach (var vector in document.RootElement.GetProperty("vectors").EnumerateArray())
        {
            var privateKey = Hex(vector, "private_key_hex");
            var publicKey = Hex(vector, "public_key_hex");
            var message = Hex(vector, "message_hex");
            var expectedSignature = Hex(vector, "signature_hex");
            var key = VdoSignatureSuiteRegistry.Default.Get(VdoConstants.Ed25519).CreateKeyReference(publicKey);
            var signature = Signer.SignPreimage(message, key, privateKey);
            Assert.Equal(Base64Url.Encode(expectedSignature), signature.Value);
            SyntheticFixtures.RequireValid(Verifier.VerifyPreimage(message, key, signature));
        }
    }

    [Theory]
    [InlineData("object")]
    [InlineData("event")]
    [InlineData("receipt")]
    [InlineData("proof")]
    public void Ed25519SignsAndVerifiesEveryP01PreimageWithExactKeyId(string kind)
    {
        var fixture = SignedProofFixture.Create();
        var (preimage, key, signature) = Preimage(fixture, kind);
        SyntheticFixtures.RequireValid(Verifier.VerifyPreimage(preimage, key, signature));
        Assert.Equal(key.KeyId, signature.KeyId);
        Assert.Equal(VdoKeyIds.FromPublicKey(Base64Url.Decode(key.PublicKey)), signature.KeyId);
    }

    [Theory]
    [InlineData("object")]
    [InlineData("event")]
    [InlineData("receipt")]
    [InlineData("proof")]
    public void ChangedSignedContentInvalidatesTheWholeResult(string kind)
    {
        var fixture = SignedProofFixture.Create();
        var proof = fixture.Proof;
        VdoVerificationResult result;
        switch (kind)
        {
            case "object":
                using (var claims = JsonDocument.Parse("{\"synthetic\":true,\"course\":\"CHANGED\"}"))
                {
                    var changed = proof.Object with { Claims = claims.RootElement.Clone() };
                    result = Verifier.VerifyObjectHash(HashBindings.ComputeObjectHash(changed), changed.Issuer, proof.Object.IssuerSignature);
                }

                break;
            case "event":
                var changedEvent = proof.History[0] with { Reason = new EventReason("changed", "synthetic") };
                result = Verifier.VerifyEventHash(HashBindings.ComputeEventHash(changedEvent), changedEvent.Actor, proof.History[0].Signatures[0]);
                break;
            case "receipt":
                var changedReceipt = proof.Receipts[0] with { Status = "pending" };
                result = Verifier.VerifyReceiptHash(HashBindings.ComputeReceiptHash(changedReceipt), fixture.Register.Public, proof.Receipts[0].ReceiptSignature);
                break;
            case "proof":
                var changedProof = proof with { ExportedAt = proof.ExportedAt.AddSeconds(1) };
                result = Verifier.VerifyProofHash(HashBindings.ComputeProofHash(changedProof), changedProof.Exporter, proof.ProofSignature);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }

        SyntheticFixtures.RequireError(VdoErrorCodes.InvalidSignature, result);
        Assert.Null(result.Head);
    }

    [Theory]
    [InlineData("object")]
    [InlineData("event")]
    [InlineData("receipt")]
    [InlineData("proof")]
    public void P256SignsTheSameDomainSeparatedBytes(string kind)
    {
        var fixture = SignedProofFixture.Create();
        var p256 = SyntheticFixtures.P256("all-domains");
        var (preimage, _, _) = Preimage(fixture, kind);
        var signature = Signer.SignPreimage(preimage, p256.Public, p256.PrivateKey);
        Assert.Equal(VdoConstants.EcdsaSecp256r1Sha256, signature.Suite);
        Assert.Equal(64, Base64Url.Decode(signature.Value).Length);
        SyntheticFixtures.RequireValid(Verifier.VerifyPreimage(preimage, p256.Public, signature));
    }

    [Fact]
    public void SuiteSubstitutionAndUnknownAlgorithmsAreRefused()
    {
        var p256 = SyntheticFixtures.P256("suite-swap");
        var preimage = HashBindings.ObjectSignaturePreimage(new byte[32]);
        var signature = Signer.SignPreimage(preimage, p256.Public, p256.PrivateKey);
        var swapped = signature with { Suite = VdoConstants.Ed25519 };
        SyntheticFixtures.RequireError(VdoErrorCodes.UnsupportedAlgorithm, Verifier.VerifyPreimage(preimage, p256.Public, swapped));
        var unknown = signature with { Suite = "future-suite" };
        SyntheticFixtures.RequireError(VdoErrorCodes.UnsupportedAlgorithm, Verifier.VerifyPreimage(preimage, p256.Public, unknown));
    }

    [Fact]
    public void SignatureOverWrongDomainSeparatorIsInvalid()
    {
        var fixture = SignedProofFixture.Create();
        var objectHash = HashBindings.ComputeObjectHash(fixture.Proof.Object);
        var result = Verifier.VerifyEventHash(
            objectHash,
            fixture.Proof.Object.Issuer,
            fixture.Proof.Object.IssuerSignature);
        SyntheticFixtures.RequireError(VdoErrorCodes.InvalidSignature, result);
    }

    [Theory]
    [InlineData(VdoConstants.Ed25519, 31)]
    [InlineData(VdoConstants.Ed25519, 33)]
    [InlineData(VdoConstants.EcdsaSecp256r1Sha256, 64)]
    [InlineData(VdoConstants.EcdsaSecp256r1Sha256, 66)]
    public void TruncatedAndOversizedPublicKeysAreRejected(string suiteId, int publicKeyLength)
    {
        var publicKey = new byte[publicKeyLength];
        if (suiteId == VdoConstants.EcdsaSecp256r1Sha256 && publicKeyLength > 0)
        {
            publicKey[0] = 4;
        }

        var key = new KeyReference(VdoKeyIds.FromPublicKey(publicKey), suiteId, Base64Url.Encode(publicKey));
        var signature = new Signature(suiteId, key.KeyId, Base64Url.Encode(new byte[64]));
        SyntheticFixtures.RequireError(
            VdoErrorCodes.InvalidSignature,
            Verifier.VerifyPreimage("synthetic"u8.ToArray(), key, signature));
    }

    [Theory]
    [InlineData(VdoConstants.Ed25519, 63)]
    [InlineData(VdoConstants.Ed25519, 65)]
    [InlineData(VdoConstants.EcdsaSecp256r1Sha256, 63)]
    [InlineData(VdoConstants.EcdsaSecp256r1Sha256, 65)]
    public void TruncatedAndOversizedSignaturesAreRejected(string suiteId, int signatureLength)
    {
        var key = suiteId == VdoConstants.Ed25519 ? SyntheticFixtures.Ed25519("signature-length").Public : SyntheticFixtures.P256("signature-length").Public;
        var signature = new Signature(suiteId, key.KeyId, Base64Url.Encode(new byte[signatureLength]));
        SyntheticFixtures.RequireError(
            VdoErrorCodes.InvalidSignature,
            Verifier.VerifyPreimage("synthetic"u8.ToArray(), key, signature));
    }

    [Fact]
    public void ExactKeyIdMismatchIsInvalidSignature()
    {
        var fixture = SignedProofFixture.Create();
        var wrong = fixture.Proof.Object.IssuerSignature with { KeyId = SyntheticFixtures.Ed25519("other").Public.KeyId };
        SyntheticFixtures.RequireError(
            VdoErrorCodes.InvalidSignature,
            Verifier.VerifyObjectHash(HashBindings.ComputeObjectHash(fixture.Proof.Object), fixture.Proof.Object.Issuer, wrong));
    }

    [Fact]
    public void P256AcceptsOnlyRawP1363LowSAndRejectsDerAndHighS()
    {
        var key = SyntheticFixtures.P256("canonical-encoding");
        var preimage = HashBindings.ProofSignaturePreimage(new byte[32]);
        var signature = Signer.SignPreimage(preimage, key.Public, key.PrivateKey);
        var raw = Base64Url.Decode(signature.Value);
        SyntheticFixtures.RequireValid(Verifier.VerifyPreimage(preimage, key.Public, signature));

        var highS = raw.ToArray();
        var order = BigInteger.Parse("0FFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551", System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture);
        var s = new BigInteger(raw.AsSpan(32), isUnsigned: true, isBigEndian: true);
        WriteUnsigned(order - s, highS.AsSpan(32));
        SyntheticFixtures.RequireError(
            VdoErrorCodes.InvalidSignature,
            Verifier.VerifyPreimage(preimage, key.Public, signature with { Value = Base64Url.Encode(highS) }));

        using var ecdsa = ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = Base64Url.Decode(key.Public.PublicKey)[1..33], Y = Base64Url.Decode(key.Public.PublicKey)[33..] },
            D = key.PrivateKey,
        });
        var der = ecdsa.SignData(preimage, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        SyntheticFixtures.RequireError(
            VdoErrorCodes.InvalidSignature,
            Verifier.VerifyPreimage(preimage, key.Public, signature with { Value = Base64Url.Encode(der) }));
    }

    [Fact]
    public void P256RejectsPointOffCurveAsInvalidSignature()
    {
        var publicKey = new byte[65];
        publicKey[0] = 4;
        var key = new KeyReference(
            VdoKeyIds.FromPublicKey(publicKey),
            VdoConstants.EcdsaSecp256r1Sha256,
            Base64Url.Encode(publicKey));
        var rawSignature = new byte[64];
        rawSignature[31] = 1;
        rawSignature[63] = 1;
        var signature = new Signature(key.Suite, key.KeyId, Base64Url.Encode(rawSignature));

        var result = Verifier.VerifyPreimage(HashBindings.EventSignaturePreimage(new byte[32]), key, signature);

        SyntheticFixtures.RequireError(VdoErrorCodes.InvalidSignature, result);
    }

    [Fact]
    public void Ed25519RejectsSmallOrderAndNonCanonicalPublicKeys()
    {
        var identity = new byte[32];
        identity[0] = 1;
        var nonCanonicalIdentity = new byte[32];
        nonCanonicalIdentity[0] = 0xee;
        for (var index = 1; index < 31; index++)
        {
            nonCanonicalIdentity[index] = 0xff;
        }
        nonCanonicalIdentity[31] = 0x7f;

        foreach (var publicKey in new[] { identity, nonCanonicalIdentity })
        {
            var key = new KeyReference(VdoKeyIds.FromPublicKey(publicKey), VdoConstants.Ed25519, Base64Url.Encode(publicKey));
            var forgedSignature = new byte[64];
            forgedSignature[0] = 1;
            var forged = new Signature(VdoConstants.Ed25519, key.KeyId, Base64Url.Encode(forgedSignature));
            SyntheticFixtures.RequireError(
                VdoErrorCodes.InvalidSignature,
                Verifier.VerifyPreimage(HashBindings.EventSignaturePreimage(new byte[32]), key, forged));
        }
    }

    [Fact]
    public void VerificationReturnsOneStableErrorAndNoPartialSuccess()
    {
        var fixture = SignedProofFixture.Create();
        var result = Verifier.VerifyProof(fixture.Proof with { ProofSignature = fixture.Proof.ProofSignature with { Value = Base64Url.Encode(new byte[64]) } });
        SyntheticFixtures.RequireError(VdoErrorCodes.InvalidSignature, result);
        Assert.False(result.IsValid);
        Assert.Null(result.Head);
        Assert.NotNull(result.Message);
    }

    private static (byte[] Preimage, KeyReference Key, Signature Signature) Preimage(SignedProofFixture fixture, string kind)
    {
        var proof = fixture.Proof;
        return kind switch
        {
            "object" => (HashBindings.ObjectSignaturePreimage(HashBindings.ComputeObjectHash(proof.Object)), proof.Object.Issuer, proof.Object.IssuerSignature),
            "event" => (HashBindings.EventSignaturePreimage(Base64Url.DecodeHash(proof.History[0].EventHash)), proof.History[0].Actor, proof.History[0].Signatures[0]),
            "receipt" => (HashBindings.ReceiptSignaturePreimage(Base64Url.DecodeHash(proof.Receipts[0].ReceiptHash)), fixture.Register.Public, proof.Receipts[0].ReceiptSignature),
            "proof" => (HashBindings.ProofSignaturePreimage(Base64Url.DecodeHash(proof.ProofHash)), proof.Exporter, proof.ProofSignature),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
    }

    private static byte[] VectorBytes(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "test-vectors", "crypto", name));
    private static byte[] Hex(JsonElement value, string name) => Convert.FromHexString(value.GetProperty(name).GetString()!);

    private static void WriteUnsigned(BigInteger value, Span<byte> destination)
    {
        var bytes = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        destination.Clear();
        bytes.CopyTo(destination[(destination.Length - bytes.Length)..]);
    }
}
