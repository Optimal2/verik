// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Security.Cryptography;
using System.Text.Json;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;
using Vdo.Core;
using Vdo.Crypto;
using Vdo.Register.Abstractions;

namespace Vdo.Register.Fabric.Tests;

internal sealed class LiveCryptography : ISignatureVerifier, IReceiptSigner, IDisposable
{
    private readonly VdoSigner _signer = new();
    private readonly VdoVerifier _verifier = new();
    private readonly Ed25519PrivateKeyParameters _registerPrivate = new(new SecureRandom());
    private readonly KeyReference _registerKey;

    internal LiveCryptography()
    {
        byte[] publicKey = _registerPrivate.GeneratePublicKey().GetEncoded();
        _registerKey = new KeyReference(VdoKeyIds.FromPublicKey(publicKey), VdoConstants.Ed25519, Base64Url.Encode(publicKey));
    }

    public string Suite => _registerKey.Suite;
    public string KeyId => _registerKey.KeyId;

    public Signature Sign(ReadOnlySpan<byte> preimage) => _signer.SignPreimage(preimage.ToArray(), _registerKey, _registerPrivate.GetEncoded());

    public bool Verify(KeyReference key, Signature signature, ReadOnlySpan<byte> preimage) =>
        _verifier.VerifyPreimage(preimage.ToArray(), key, signature).IsValid;

    internal IssueCommand Issue(string network)
    {
        var issuerPrivate = new Ed25519PrivateKeyParameters(new SecureRandom());
        var ownerPrivate = new Ed25519PrivateKeyParameters(new SecureRandom());
        KeyReference issuer = Key(issuerPrivate);
        KeyReference owner = Key(ownerPrivate);
        var unsigned = new VdoObject(VdoConstants.ObjectFormat, Guid.NewGuid(), issuer, owner, DateTimeOffset.UtcNow,
            JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["course"] = "DEMO-1" }), null,
            new RegisterReference("fabric", network, FabricRegister.ProtocolVersion), VdoConstants.HashAlgorithm,
            new Signature(issuer.Suite, issuer.KeyId, Base64Url.Encode([0])));
        byte[] objectHash = HashBindings.ComputeObjectHash(unsigned);
        VdoObject value = unsigned with { IssuerSignature = _signer.SignObjectHash(objectHash, issuer, issuerPrivate.GetEncoded()) };
        var unsignedEvent = new VdoHistoryEvent(1, 0, "issue", value.ObjectId, Base64Url.Encode(objectHash), null,
            issuer, owner, unsigned.CreatedAt, null, Base64Url.Encode(new byte[32]), [new Signature(issuer.Suite, issuer.KeyId, Base64Url.Encode([0]))]);
        byte[] eventHash = HashBindings.ComputeEventHash(unsignedEvent);
        VdoHistoryEvent withHash = unsignedEvent with { EventHash = Base64Url.Encode(eventHash) };
        VdoHistoryEvent signed = withHash with { Signatures = [_signer.SignEventHash(eventHash, issuer, issuerPrivate.GetEncoded())] };
        return new IssueCommand(value, signed, "live-" + Guid.NewGuid().ToString("N"));
    }

    internal static FabricMspTrustAnchor Anchor(string mspId, string path) => new(
        mspId, File.ReadAllText(path), new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero),
        new DateTimeOffset(2035, 1, 1, 0, 0, 0, TimeSpan.Zero));

    public void Dispose() { }

    private static KeyReference Key(Ed25519PrivateKeyParameters privateKey)
    {
        byte[] publicKey = privateKey.GeneratePublicKey().GetEncoded();
        return new KeyReference(VdoKeyIds.FromPublicKey(publicKey), VdoConstants.Ed25519, Base64Url.Encode(publicKey));
    }
}

internal sealed class PemFabricSigner : IFabricIdentitySigner, IDisposable
{
    private readonly ECDsa _key = ECDsa.Create();

    internal PemFabricSigner(string path) => _key.ImportFromPem(File.ReadAllText(path));

    public byte[] Sign(ReadOnlySpan<byte> message) =>
        _key.SignData(message.ToArray(), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);

    public void Dispose() => _key.Dispose();
}
