// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Security.Cryptography;
using System.Text;
using Vdo.Core;
using Vdo.Register.Abstractions;

namespace Vdo.Register.Conformance;

/// <summary>Deterministic test-only signatures; this is not a cryptographic signature algorithm.</summary>
public sealed class SyntheticSignatureProvider : ISignatureVerifier, IReceiptSigner
{
    private static readonly byte[] PublicKeyDomain = Encoding.ASCII.GetBytes("vdo-synthetic-public-key-v1\0");
    private static readonly byte[] SignatureDomain = Encoding.ASCII.GetBytes("vdo-synthetic-signature-v1\0");
    private readonly KeyReference _registerKey;

    public SyntheticSignatureProvider()
    {
        _registerKey = CreateKey("synthetic-register");
    }

    public string Suite => _registerKey.Suite;

    public string KeyId => _registerKey.KeyId;

    public Signature Sign(ReadOnlySpan<byte> preimage) => Sign(_registerKey, preimage);

    public static Signature Sign(KeyReference key, ReadOnlySpan<byte> preimage)
    {
        ArgumentNullException.ThrowIfNull(key);
        var publicKey = Base64Url.Decode(key.PublicKey);
        return new Signature(key.Suite, key.KeyId, Base64Url.Encode(SignBytes(publicKey, preimage)));
    }

    public bool Verify(KeyReference key, Signature signature, ReadOnlySpan<byte> preimage)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(signature);
        if (signature.KeyId != key.KeyId || signature.Suite != key.Suite)
        {
            return false;
        }

        var publicKey = Base64Url.Decode(key.PublicKey);
        var actual = Base64Url.Decode(signature.Value);
        var expected = SignBytes(publicKey, preimage);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    public static KeyReference CreateKey(string syntheticName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(syntheticName);
        var name = Encoding.UTF8.GetBytes(syntheticName);
        var input = new byte[PublicKeyDomain.Length + name.Length];
        PublicKeyDomain.CopyTo(input, 0);
        name.CopyTo(input, PublicKeyDomain.Length);
        var publicKey = SHA256.HashData(input);
        return new KeyReference(VdoKeyIds.FromPublicKey(publicKey), VdoConstants.Ed25519, Base64Url.Encode(publicKey));
    }

    public static Signature Placeholder(KeyReference key) => new(key.Suite, key.KeyId, Base64Url.Encode([0]));

    private static byte[] SignBytes(byte[] publicKey, ReadOnlySpan<byte> preimage)
    {
        var input = new byte[SignatureDomain.Length + publicKey.Length + preimage.Length];
        SignatureDomain.CopyTo(input, 0);
        publicKey.CopyTo(input, SignatureDomain.Length);
        preimage.CopyTo(input.AsSpan(SignatureDomain.Length + publicKey.Length));
        return SHA256.HashData(input);
    }
}
