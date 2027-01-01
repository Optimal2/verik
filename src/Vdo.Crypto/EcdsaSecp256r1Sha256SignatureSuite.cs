// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Numerics;
using System.Security.Cryptography;
using Vdo.Core;

namespace Vdo.Crypto;

internal sealed class EcdsaSecp256r1Sha256SignatureSuite : IVdoSignatureSuite
{
    private static readonly BigInteger GroupOrder = ParseUnsigned("FFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551");
    private static readonly BigInteger HalfGroupOrder = GroupOrder / 2;

    public string Id => VdoConstants.EcdsaSecp256r1Sha256;
    public int PublicKeyLength => 65;
    public int SignatureLength => 64;

    public KeyReference CreateKeyReference(byte[] publicKey)
    {
        var point = DecodePoint(publicKey);
        _ = CreateVerifier(point);
        return new KeyReference(VdoKeyIds.FromPublicKey(publicKey), Id, Base64Url.Encode(publicKey));
    }

    public byte[] Sign(byte[] privateKey, KeyReference key, byte[] preimage)
    {
        ArgumentNullException.ThrowIfNull(privateKey);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(preimage);
        ValidateSuite(key.Suite);
        var point = DecodePoint(key.PublicKey);
        if (privateKey.Length != 32)
        {
            throw CryptoFailures.InvalidSignature("A P-256 private scalar must contain exactly 32 bytes.");
        }

        try
        {
            using var ecdsa = ECDsa.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = point,
                D = privateKey,
            });
            var signature = ecdsa.SignData(preimage, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            return CanonicalizeSignature(signature);
        }
        catch (Exception exception) when (exception is CryptographicException or PlatformNotSupportedException)
        {
            throw new VdoFormatException(VdoErrorCodes.InvalidSignature, "The P-256 private scalar and public point are invalid or do not match.", exception);
        }
    }

    public VdoVerificationResult Verify(KeyReference key, byte[] preimage, Signature signature)
    {
        try
        {
            ValidateSuite(key.Suite);
            ValidateSuite(signature.Suite);
            if (key.KeyId != signature.KeyId)
            {
                return CryptoFailures.InvalidSignatureResult("The signature key_id does not exactly match the public key reference.", signature);
            }

            var point = DecodePoint(key.PublicKey);
            var signatureBytes = Base64Url.Decode(signature.Value, VdoErrorCodes.InvalidSignature);
            if (!HasCanonicalSignatureEncoding(signatureBytes))
            {
                return CryptoFailures.InvalidSignatureResult(
                    "A P-256 signature must be 64-byte IEEE P1363 (r || s), with non-zero r/s and low-S s.", signature);
            }

            using var ecdsa = CreateVerifier(point);
            return ecdsa.VerifyData(preimage, signatureBytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)
                ? VdoVerificationResult.Success(key.KeyId, Id)
                : CryptoFailures.InvalidSignatureResult("The P-256 SHA-256 signature is mathematically invalid.", signature);
        }
        catch (VdoFormatException exception) when (exception.ErrorCode == VdoErrorCodes.UnsupportedAlgorithm)
        {
            return VdoVerificationResult.Failure(exception.ErrorCode, exception.Message, signature.KeyId, signature.Suite);
        }
        catch (Exception exception) when (exception is VdoFormatException or CryptographicException or PlatformNotSupportedException or ArgumentException or InvalidOperationException)
        {
            return CryptoFailures.InvalidSignatureResult("The P-256 public point or signature encoding is invalid.", signature);
        }
    }

    private static ECDsa CreateVerifier(ECPoint point) => ECDsa.Create(new ECParameters
    {
        Curve = ECCurve.NamedCurves.nistP256,
        Q = point,
    });

    private static ECPoint DecodePoint(string encoded) =>
        DecodePoint(Base64Url.Decode(encoded, VdoErrorCodes.InvalidSignature));

    private static ECPoint DecodePoint(byte[] publicKey)
    {
        ArgumentNullException.ThrowIfNull(publicKey);
        if (publicKey.Length != 65 || publicKey[0] != 4)
        {
            throw CryptoFailures.InvalidSignature("A P-256 public key must be a 65-byte uncompressed X9.62 point (04 || X || Y).");
        }

        return new ECPoint
        {
            X = publicKey[1..33],
            Y = publicKey[33..65],
        };
    }

    private static bool HasCanonicalSignatureEncoding(byte[] signature)
    {
        if (signature.Length != 64)
        {
            return false;
        }

        var r = new BigInteger(signature.AsSpan(0, 32), isUnsigned: true, isBigEndian: true);
        var s = new BigInteger(signature.AsSpan(32, 32), isUnsigned: true, isBigEndian: true);
        return r > 0 && r < GroupOrder && s > 0 && s <= HalfGroupOrder;
    }

    private static byte[] CanonicalizeSignature(byte[] signature)
    {
        if (signature.Length != 64)
        {
            throw CryptoFailures.InvalidSignature("The platform did not produce a 64-byte P-256 signature.");
        }

        var s = new BigInteger(signature.AsSpan(32, 32), isUnsigned: true, isBigEndian: true);
        if (s > HalfGroupOrder)
        {
            s = GroupOrder - s;
            WriteUnsigned32(s, signature.AsSpan(32, 32));
        }

        return signature;
    }

    private static BigInteger ParseUnsigned(string hexadecimal) =>
        BigInteger.Parse("0" + hexadecimal, System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture);

    private static void WriteUnsigned32(BigInteger value, Span<byte> destination)
    {
        destination.Clear();
        var bytes = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        if (bytes.Length > 32)
        {
            throw CryptoFailures.InvalidSignature("The P-256 scalar exceeds the field size.");
        }

        bytes.CopyTo(destination[(32 - bytes.Length)..]);
    }

    private static void ValidateSuite(string suite)
    {
        if (suite != VdoConstants.EcdsaSecp256r1Sha256)
        {
            throw new VdoFormatException(
                VdoErrorCodes.UnsupportedAlgorithm,
                $"The suite must be {VdoConstants.EcdsaSecp256r1Sha256} for this key.");
        }
    }
}
