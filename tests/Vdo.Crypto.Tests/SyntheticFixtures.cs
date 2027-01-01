// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Org.BouncyCastle.Crypto.Parameters;
using Vdo.Core;
using Vdo.Crypto;

namespace Vdo.Crypto.Tests;

internal sealed record SyntheticKey(byte[] PrivateKey, KeyReference Public);

internal sealed class SignedProofFixture
{
    internal required SyntheticKey Issuer { get; init; }
    internal required SyntheticKey Owner { get; init; }
    internal required SyntheticKey Register { get; init; }
    internal required SyntheticKey Exporter { get; init; }
    internal required VdoProof Proof { get; init; }
    internal required VdoTrustArchive Archive { get; init; }

    internal static SignedProofFixture Create(bool hybrid = false)
    {
        var issuer = hybrid ? SyntheticFixtures.Hybrid("issuer") : SyntheticFixtures.Ed25519("issuer");
        var owner = hybrid ? SyntheticFixtures.Hybrid("owner") : SyntheticFixtures.Ed25519("owner");
        var register = hybrid ? SyntheticFixtures.Hybrid("register") : SyntheticFixtures.Ed25519("register");
        var exporter = hybrid ? SyntheticFixtures.Hybrid("exporter") : SyntheticFixtures.Ed25519("exporter");
        var signer = new VdoSigner();
        var createdAt = VdoTime.Parse("2026-01-01T00:00:00.000Z");
        using var claimsDocument = JsonDocument.Parse("{\"synthetic\":true,\"course\":\"P02\"}");
        using var detailsDocument = JsonDocument.Parse("{\"synthetic\":true}");
        var unsignedObject = new VdoObject(
            VdoConstants.ObjectFormat,
            Guid.Parse("11111111-1111-4111-8111-111111111111"),
            issuer.Public,
            owner.Public,
            createdAt,
            claimsDocument.RootElement.Clone(),
            null,
            new RegisterReference("memory", SyntheticFixtures.Network, "vdo-memory-register-v1"),
            VdoConstants.HashAlgorithm,
            new Signature(issuer.Public.Suite, issuer.Public.KeyId, Base64Url.Encode(new byte[64])));
        var objectValue = unsignedObject with { IssuerSignature = signer.SignObject(unsignedObject, issuer.PrivateKey) };

        var unsignedEvent = new VdoHistoryEvent(
            1,
            0,
            "issue",
            objectValue.ObjectId,
            Base64Url.Encode(HashBindings.ComputeObjectHash(objectValue)),
            null,
            issuer.Public,
            owner.Public,
            createdAt.AddSeconds(1),
            null,
            Base64Url.Encode(new byte[32]),
            [new Signature(issuer.Public.Suite, issuer.Public.KeyId, Base64Url.Encode(new byte[64]))]);
        var eventWithHash = unsignedEvent with { EventHash = Base64Url.Encode(HashBindings.ComputeEventHash(unsignedEvent)) };
        var eventValue = eventWithHash with { Signatures = [signer.SignEvent(eventWithHash, issuer.PrivateKey)] };

        var unsignedReceipt = new VdoReceipt(
            "memory",
            SyntheticFixtures.Network,
            "vdo-memory-register-v1",
            objectValue.ObjectId,
            eventValue.EventHash,
            0,
            "authoritative",
            "final",
            createdAt.AddSeconds(2),
            detailsDocument.RootElement.Clone(),
            Base64Url.Encode(new byte[32]),
            new Signature(register.Public.Suite, register.Public.KeyId, Base64Url.Encode(new byte[64])));
        var receiptWithHash = unsignedReceipt with { ReceiptHash = Base64Url.Encode(HashBindings.ComputeReceiptHash(unsignedReceipt)) };
        var receiptValue = receiptWithHash with { ReceiptSignature = signer.SignReceipt(receiptWithHash, register.Public, register.PrivateKey) };

        var unsignedProof = new VdoProof(
            VdoConstants.ProofFormat,
            Guid.Parse("22222222-2222-4222-8222-222222222222"),
            createdAt.AddSeconds(3),
            objectValue,
            [eventValue],
            new VdoHead(0, eventValue.EventHash, "active", owner.Public),
            [receiptValue],
            exporter.Public,
            Base64Url.Encode(new byte[32]),
            new Signature(exporter.Public.Suite, exporter.Public.KeyId, Base64Url.Encode(new byte[64])));
        var proofWithHash = unsignedProof with { ProofHash = Base64Url.Encode(HashBindings.ComputeProofHash(unsignedProof)) };
        var proof = proofWithHash with { ProofSignature = signer.SignProof(proofWithHash, exporter.PrivateKey) };
        var archive = new VdoTrustArchive(7,
        [
            SyntheticFixtures.Trusted(issuer.Public, VdoTrustRoles.Issuer),
            SyntheticFixtures.Trusted(owner.Public, VdoTrustRoles.Owner),
            SyntheticFixtures.Trusted(register.Public, VdoTrustRoles.Register),
            SyntheticFixtures.Trusted(exporter.Public, VdoTrustRoles.Exporter),
        ]);
        AssertValid(new VdoVerificationResultAssertion(VdoProofCrypto.Verify(proof, archive)));
        return new SignedProofFixture
        {
            Issuer = issuer,
            Owner = owner,
            Register = register,
            Exporter = exporter,
            Proof = proof,
            Archive = archive,
        };
    }

    private static void AssertValid(VdoVerificationResultAssertion assertion) => assertion.AssertValid();
}

internal readonly struct VdoVerificationResultAssertion
{
    private readonly VdoVerificationResult _result;
    internal VdoVerificationResultAssertion(VdoVerificationResult result) => _result = result;
    internal void AssertValid() => Assert.True(_result.IsValid, _result.Message);
}

internal static class SyntheticFixtures
{
    internal const string Network = "synthetic-memory-network";
    internal static readonly DateTimeOffset ValidFrom = VdoTime.Parse("2020-01-01T00:00:00.000Z");
    internal static readonly DateTimeOffset ValidTo = VdoTime.Parse("2030-01-01T00:00:00.000Z");

    internal static SyntheticKey Ed25519(string label)
    {
        var seed = SHA256.HashData(Encoding.ASCII.GetBytes("SYNTHETIC-TEST-ONLY:ed25519:" + label));
        var privateParameters = new Ed25519PrivateKeyParameters(seed);
        var publicKey = privateParameters.GeneratePublicKey().GetEncoded();
        var reference = VdoSignatureSuiteRegistry.Default.Get(VdoConstants.Ed25519).CreateKeyReference(publicKey);
        return new SyntheticKey(seed, reference);
    }

    internal static SyntheticKey Hybrid(string label)
    {
        var classical = Ed25519(label);
        var mlDsa = new BouncyCastleMLDsaProvider().GenerateKey(MLDsaParameterSet.MLDsa44);
        var classicalPublic = Base64Url.Decode(classical.Public.PublicKey);
        return new SyntheticKey(
            HybridSignatureProfile.CombinePrivateKeys(classical.PrivateKey, mlDsa.PrivateKey),
            HybridSignatureProfile.CreateKeyReference(classicalPublic, mlDsa.PublicKey));
    }

    internal static SyntheticKey P256(string label)
    {
        var scalar = SHA256.HashData(Encoding.ASCII.GetBytes("SYNTHETIC-TEST-ONLY:p256:" + label));
        using var ecdsa = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, D = scalar });
        var parameters = ecdsa.ExportParameters(false);
        var publicKey = new byte[65];
        publicKey[0] = 4;
        parameters.Q.X!.CopyTo(publicKey, 1);
        parameters.Q.Y!.CopyTo(publicKey, 33);
        var reference = VdoSignatureSuiteRegistry.Default.Get(VdoConstants.EcdsaSecp256r1Sha256).CreateKeyReference(publicKey);
        return new SyntheticKey(scalar, reference);
    }

    internal static VdoTrustedKey Trusted(
        KeyReference key,
        string role,
        DateTimeOffset? validFrom = null,
        DateTimeOffset? validTo = null,
        string? successor = null,
        string network = Network) => new(
            key.KeyId,
            key.Suite,
            key.PublicKey,
            role,
            network,
            validFrom ?? ValidFrom,
            validTo ?? (successor is null ? ValidTo : null),
            successor);

    internal static VdoVerificationResult RequireValid(VdoVerificationResult result)
    {
        Assert.True(result.IsValid, result.Message);
        Assert.Null(result.ErrorCode);
        return result;
    }

    internal static VdoVerificationResult RequireError(string code, VdoVerificationResult result)
    {
        Assert.False(result.IsValid, result.Message);
        Assert.Equal(code, result.ErrorCode);
        Assert.Null(result.Head);
        Assert.Null(result.TrustArchiveVersion);
        return result;
    }
}
