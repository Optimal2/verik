// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Security.Cryptography;
using Org.BouncyCastle.Crypto.Parameters;
using Vdo.Core;

namespace Vdo.Crypto;

/// <summary>Binary profile v1: Ed25519 bytes followed by ML-DSA-44 bytes; the suite identifier versions both encodings.</summary>
public static class HybridSignatureProfile
{
    public const int Ed25519PublicKeyLength = 32;
    public const int Ed25519PrivateKeyLength = 32;
    public const int Ed25519SignatureLength = 64;
    public const int MLDsa44PublicKeyLength = 1312;
    public const int MLDsa44PrivateKeyLength = 2560;
    public const int MLDsa44SignatureLength = 2420;
    public const int PublicKeyLength = Ed25519PublicKeyLength + MLDsa44PublicKeyLength;
    public const int PrivateKeyLength = Ed25519PrivateKeyLength + MLDsa44PrivateKeyLength;
    public const int SignatureLength = Ed25519SignatureLength + MLDsa44SignatureLength;

    public static KeyReference CreateKeyReference(byte[] ed25519PublicKey, byte[] mlDsaPublicKey)
    {
        var combined = CombinePublicKeys(ed25519PublicKey, mlDsaPublicKey);
        return new KeyReference(VdoKeyIds.FromPublicKey(combined), VdoConstants.Ed25519MLDsa44V1, Base64Url.Encode(combined));
    }

    public static byte[] CombinePublicKeys(byte[] ed25519PublicKey, byte[] mlDsaPublicKey) =>
        Combine(ed25519PublicKey, Ed25519PublicKeyLength, mlDsaPublicKey, MLDsa44PublicKeyLength, "public key");

    public static byte[] CombinePrivateKeys(byte[] ed25519PrivateKey, byte[] mlDsaPrivateKey) =>
        Combine(ed25519PrivateKey, Ed25519PrivateKeyLength, mlDsaPrivateKey, MLDsa44PrivateKeyLength, "private key");

    public static (byte[] Ed25519, byte[] MLDsa44) SplitPublicKey(byte[] combined) =>
        Split(combined, Ed25519PublicKeyLength, MLDsa44PublicKeyLength, "public key");

    public static (byte[] Ed25519, byte[] MLDsa44) SplitPrivateKey(byte[] combined) =>
        Split(combined, Ed25519PrivateKeyLength, MLDsa44PrivateKeyLength, "private key");

    private static byte[] Combine(byte[] first, int firstLength, byte[] second, int secondLength, string label)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        if (first.Length != firstLength || second.Length != secondLength)
        {
            throw CryptoFailures.InvalidSignature($"The hybrid {label} components have invalid lengths.");
        }

        var result = new byte[firstLength + secondLength];
        first.CopyTo(result, 0);
        second.CopyTo(result, firstLength);
        return result;
    }

    private static (byte[], byte[]) Split(byte[] combined, int firstLength, int secondLength, string label)
    {
        ArgumentNullException.ThrowIfNull(combined);
        if (combined.Length != firstLength + secondLength)
        {
            throw CryptoFailures.InvalidSignature($"The hybrid {label} has an invalid length.");
        }

        return (combined[..firstLength], combined[firstLength..]);
    }
}

internal sealed class Ed25519MLDsa44SignatureSuite : IVdoSignatureSuite
{
    private readonly Lazy<IMLDsaProvider> _provider;
    private readonly Ed25519SignatureSuite _classical = new();

    public Ed25519MLDsa44SignatureSuite(IMLDsaProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        _provider = new Lazy<IMLDsaProvider>(() => provider);
    }

    public Ed25519MLDsa44SignatureSuite(Func<IMLDsaProvider> providerFactory)
    {
        ArgumentNullException.ThrowIfNull(providerFactory);
        _provider = new Lazy<IMLDsaProvider>(providerFactory, System.Threading.LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public string Id => VdoConstants.Ed25519MLDsa44V1;
    public int PublicKeyLength => HybridSignatureProfile.PublicKeyLength;
    public int SignatureLength => HybridSignatureProfile.SignatureLength;

    public KeyReference CreateKeyReference(byte[] publicKey)
    {
        ArgumentNullException.ThrowIfNull(publicKey);
        var (ed25519, mlDsa) = HybridSignatureProfile.SplitPublicKey(publicKey);
        return HybridSignatureProfile.CreateKeyReference(ed25519, mlDsa);
    }

    public byte[] Sign(byte[] privateKey, KeyReference key, byte[] preimage)
    {
        ArgumentNullException.ThrowIfNull(privateKey);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(preimage);
        RequireSuite(key.Suite);
        var publicKey = DecodePublicKey(key.PublicKey);
        var (ed25519Public, mlDsaPublic) = HybridSignatureProfile.SplitPublicKey(publicKey);
        var (ed25519Private, mlDsaPrivate) = HybridSignatureProfile.SplitPrivateKey(privateKey);
        var classicalKey = _classical.CreateKeyReference(ed25519Public);
        var hybridPreimage = HashBindings.HybridSignaturePreimage(preimage, key);
        var classicalSignature = _classical.Sign(ed25519Private, classicalKey, hybridPreimage);
        byte[] generatedMlDsaPublic;
        try
        {
            generatedMlDsaPublic = _provider.Value.GetPublicKey(mlDsaPrivate, MLDsaParameterSet.MLDsa44);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            throw CryptoFailures.InvalidSignature("The ML-DSA private key could not be processed.");
        }

        if (!CryptographicOperations.FixedTimeEquals(generatedMlDsaPublic, mlDsaPublic))
        {
            throw CryptoFailures.InvalidSignature("The ML-DSA private key does not match the hybrid public key reference.");
        }

        var mlDsaSignature = _provider.Value.Sign(mlDsaPrivate, hybridPreimage, MLDsaParameterSet.MLDsa44);
        if (mlDsaSignature.Length != HybridSignatureProfile.MLDsa44SignatureLength)
        {
            throw CryptoFailures.InvalidSignature("The ML-DSA provider returned an invalid signature length.");
        }

        var result = new byte[SignatureLength];
        classicalSignature.CopyTo(result, 0);
        mlDsaSignature.CopyTo(result, HybridSignatureProfile.Ed25519SignatureLength);
        return result;
    }

    public VdoVerificationResult Verify(KeyReference key, byte[] preimage, Signature signature)
    {
        try
        {
            RequireSuite(key.Suite);
            RequireSuite(signature.Suite);
            if (key.KeyId != signature.KeyId)
            {
                return CryptoFailures.InvalidSignatureResult("The signature key_id does not exactly match the hybrid public key reference.", signature);
            }

            var publicKey = DecodePublicKey(key.PublicKey);
            var signatureBytes = Base64Url.Decode(signature.Value, VdoErrorCodes.InvalidSignature);
            if (signatureBytes.Length != SignatureLength)
            {
                return CryptoFailures.InvalidSignatureResult("The mandatory Ed25519 and ML-DSA-44 signature components are both required.", signature);
            }

            var (ed25519Public, mlDsaPublic) = HybridSignatureProfile.SplitPublicKey(publicKey);
            var classicalKey = _classical.CreateKeyReference(ed25519Public);
            var classicalSignature = new Signature(
                VdoConstants.Ed25519,
                classicalKey.KeyId,
                Base64Url.Encode(signatureBytes.AsSpan(..HybridSignatureProfile.Ed25519SignatureLength)));
            var hybridPreimage = HashBindings.HybridSignaturePreimage(preimage, key);
            var classicalResult = _classical.Verify(classicalKey, hybridPreimage, classicalSignature);
            if (!classicalResult.IsValid)
            {
                return CryptoFailures.InvalidSignatureResult("The Ed25519 component of the hybrid signature is invalid.", signature);
            }

            var mlDsaSignature = signatureBytes[HybridSignatureProfile.Ed25519SignatureLength..];
            var mlDsaValid = _provider.Value.Verify(mlDsaPublic, hybridPreimage, mlDsaSignature, MLDsaParameterSet.MLDsa44);
            return mlDsaValid
                ? VdoVerificationResult.Success(key.KeyId, Id)
                : CryptoFailures.InvalidSignatureResult("The ML-DSA-44 component of the hybrid signature is invalid.", signature);
        }
        catch (VdoFormatException exception) when (exception.ErrorCode == VdoErrorCodes.UnsupportedAlgorithm)
        {
            return VdoVerificationResult.Failure(exception.ErrorCode, exception.Message, signature.KeyId, signature.Suite);
        }
        catch (Exception exception) when (exception is VdoFormatException or ArgumentException or InvalidOperationException or CryptographicException)
        {
            return CryptoFailures.InvalidSignatureResult("The hybrid key or signature encoding is invalid.", signature);
        }
    }

    private byte[] DecodePublicKey(string encoded)
    {
        var publicKey = Base64Url.Decode(encoded, VdoErrorCodes.InvalidSignature);
        if (publicKey.Length != PublicKeyLength)
        {
            throw CryptoFailures.InvalidSignature("The hybrid public key has an invalid length.");
        }

        var components = HybridSignatureProfile.SplitPublicKey(publicKey);
        _ = _classical.CreateKeyReference(components.Ed25519);
        return publicKey;
    }

    private static void RequireSuite(string suite)
    {
        if (suite != VdoConstants.Ed25519MLDsa44V1)
        {
            throw new VdoFormatException(VdoErrorCodes.UnsupportedAlgorithm, $"The suite must be {VdoConstants.Ed25519MLDsa44V1} for this key.");
        }
    }
}
