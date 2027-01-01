// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Vdo.Core;

namespace Vdo.Crypto;

internal sealed class Ed25519SignatureSuite : IVdoSignatureSuite
{
    public string Id => VdoConstants.Ed25519;
    public int PublicKeyLength => 32;
    public int SignatureLength => 64;

    public KeyReference CreateKeyReference(byte[] publicKey)
    {
        ValidatePublicKey(publicKey);
        return new KeyReference(VdoKeyIds.FromPublicKey(publicKey), Id, Base64Url.Encode(publicKey));
    }

    public byte[] Sign(byte[] privateKey, KeyReference key, byte[] preimage)
    {
        ArgumentNullException.ThrowIfNull(privateKey);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(preimage);
        ValidateSuite(key.Suite);
        var publicKey = DecodePublicKey(key.PublicKey);
        if (privateKey.Length != 32)
        {
            throw CryptoFailures.InvalidSignature("An Ed25519 private key seed must contain exactly 32 bytes.");
        }

        try
        {
            var privateParameters = new Ed25519PrivateKeyParameters(privateKey);
            var generatedPublicKey = privateParameters.GeneratePublicKey().GetEncoded();
            if (!generatedPublicKey.AsSpan().SequenceEqual(publicKey))
            {
                throw CryptoFailures.InvalidSignature("The Ed25519 private key does not match the public key reference.");
            }

            var signer = new Ed25519Signer();
            signer.Init(true, privateParameters);
            signer.BlockUpdate(preimage, 0, preimage.Length);
            return signer.GenerateSignature();
        }
        catch (VdoFormatException)
        {
            throw;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            throw CryptoFailures.InvalidSignature("The Ed25519 key could not be used for signing.");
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

            var publicKey = DecodePublicKey(key.PublicKey);
            var signatureBytes = Base64Url.Decode(signature.Value, VdoErrorCodes.InvalidSignature);
            if (signatureBytes.Length != SignatureLength)
            {
                return CryptoFailures.InvalidSignatureResult("An Ed25519 signature must contain exactly 64 bytes.", signature);
            }

            var verifier = new Ed25519Signer();
            verifier.Init(false, new Ed25519PublicKeyParameters(publicKey));
            verifier.BlockUpdate(preimage, 0, preimage.Length);
            return verifier.VerifySignature(signatureBytes)
                ? VdoVerificationResult.Success(key.KeyId, Id)
                : CryptoFailures.InvalidSignatureResult("The Ed25519 signature is mathematically invalid.", signature);
        }
        catch (VdoFormatException exception) when (exception.ErrorCode == VdoErrorCodes.UnsupportedAlgorithm)
        {
            return VdoVerificationResult.Failure(exception.ErrorCode, exception.Message, signature.KeyId, signature.Suite);
        }
        catch (Exception exception) when (exception is VdoFormatException or ArgumentException or InvalidOperationException)
        {
            return CryptoFailures.InvalidSignatureResult("The Ed25519 key or signature encoding is invalid.", signature);
        }
    }

    private static byte[] DecodePublicKey(string encoded)
    {
        var publicKey = Base64Url.Decode(encoded, VdoErrorCodes.InvalidSignature);
        ValidatePublicKey(publicKey);
        return publicKey;
    }

    private static void ValidatePublicKey(byte[] publicKey)
    {
        ArgumentNullException.ThrowIfNull(publicKey);
        if (publicKey.Length != 32)
        {
            throw CryptoFailures.InvalidSignature("An Ed25519 public key must contain exactly 32 bytes.");
        }
    }

    private static void ValidateSuite(string suite)
    {
        if (suite != VdoConstants.Ed25519)
        {
            throw new VdoFormatException(VdoErrorCodes.UnsupportedAlgorithm, $"The suite must be {VdoConstants.Ed25519} for this key.");
        }
    }
}
