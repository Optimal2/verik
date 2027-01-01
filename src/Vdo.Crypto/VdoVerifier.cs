// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Security.Cryptography;
using Vdo.Core;

namespace Vdo.Crypto;

/// <summary>Verifies exact key binding and mathematical signatures without granting trust.</summary>
public sealed class VdoVerifier
{
    private readonly VdoSignatureSuiteRegistry _registry;

    public VdoVerifier(VdoSignatureSuiteRegistry? registry = null) => _registry = registry ?? VdoSignatureSuiteRegistry.Default;

    public VdoVerificationResult VerifyObject(VdoObject value) => Invoke(value.IssuerSignature, () =>
        VerifyPreimage(HashBindings.ObjectSignaturePreimage(HashBindings.ComputeObjectHash(value)), value.Issuer, value.IssuerSignature));

    public VdoVerificationResult VerifyObjectHash(byte[] objectHash, KeyReference issuer, Signature signature) =>
        VerifyPreimage(HashBindings.ObjectSignaturePreimage(objectHash), issuer, signature);

    public VdoVerificationResult VerifyEvent(VdoHistoryEvent value)
    {
        var actorSignatures = value.Signatures.Where(signature =>
            signature.KeyId == value.Actor.KeyId && signature.Suite == value.Actor.Suite).ToArray();
        if (actorSignatures.Length != 1)
        {
            return CryptoFailures.InvalidSignatureResult("Exactly one unambiguous actor signature is required for direct event verification.");
        }

        return Invoke(actorSignatures[0], () => VerifyPreimage(
            HashBindings.EventSignaturePreimage(Base64Url.DecodeHash(value.EventHash, VdoErrorCodes.InvalidEvent)),
            value.Actor,
            actorSignatures[0]));
    }

    public VdoVerificationResult VerifyEventHash(byte[] eventHash, KeyReference actor, Signature signature) =>
        VerifyPreimage(HashBindings.EventSignaturePreimage(eventHash), actor, signature);

    public VdoVerificationResult VerifyReceipt(VdoReceipt value, KeyReference registerKey) =>
        Invoke(value.ReceiptSignature, () => VerifyPreimage(
            HashBindings.ReceiptSignaturePreimage(Base64Url.DecodeHash(value.ReceiptHash)),
            registerKey,
            value.ReceiptSignature));

    public VdoVerificationResult VerifyReceiptHash(byte[] receiptHash, KeyReference registerKey, Signature signature) =>
        VerifyPreimage(HashBindings.ReceiptSignaturePreimage(receiptHash), registerKey, signature);

    public VdoVerificationResult VerifyProof(VdoProof value) => Invoke(value.ProofSignature, () =>
        VerifyPreimage(HashBindings.ProofSignaturePreimage(Base64Url.DecodeHash(value.ProofHash)), value.Exporter, value.ProofSignature));

    public VdoVerificationResult VerifyProofHash(byte[] proofHash, KeyReference exporter, Signature signature) =>
        VerifyPreimage(HashBindings.ProofSignaturePreimage(proofHash), exporter, signature);

    public VdoVerificationResult VerifyPreimage(byte[] preimage, KeyReference key, Signature signature)
    {
        ArgumentNullException.ThrowIfNull(preimage);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(signature);
        try
        {
            var suite = _registry.Get(signature.Suite);
            if (key.Suite != signature.Suite)
            {
                return VdoVerificationResult.Failure(
                    VdoErrorCodes.UnsupportedAlgorithm,
                    "The key reference and signature declare different suites; suite substitution is not allowed.",
                    signature.KeyId,
                    signature.Suite);
            }

            var publicKey = Base64Url.Decode(key.PublicKey, VdoErrorCodes.InvalidSignature);
            var expectedKeyId = VdoKeyIds.FromPublicKey(publicKey);
            if (key.KeyId != expectedKeyId || signature.KeyId != expectedKeyId)
            {
                return CryptoFailures.InvalidSignatureResult("key_id is not exactly SHA-256 of the raw public key bytes.", signature);
            }

            if (publicKey.Length != suite.PublicKeyLength)
            {
                return CryptoFailures.InvalidSignatureResult($"The public key length is invalid for {suite.Id}.", signature);
            }

            return suite.Verify(key, preimage, signature);
        }
        catch (VdoFormatException exception)
        {
            return VdoVerificationResult.Failure(exception.ErrorCode, exception.Message, signature.KeyId, signature.Suite);
        }
        catch (Exception exception) when (exception is CryptographicException or PlatformNotSupportedException or ArgumentException or InvalidOperationException)
        {
            return CryptoFailures.InvalidSignatureResult("The key or signature could not be processed.", signature);
        }
    }

    private static VdoVerificationResult Invoke(Signature signature, Func<VdoVerificationResult> verify)
    {
        try
        {
            return verify();
        }
        catch (VdoFormatException exception)
        {
            return VdoVerificationResult.Failure(exception.ErrorCode, exception.Message, signature.KeyId, signature.Suite);
        }
        catch (Exception exception) when (exception is CryptographicException or PlatformNotSupportedException or ArgumentException or InvalidOperationException)
        {
            return CryptoFailures.InvalidSignatureResult("The signature input could not be processed.", signature);
        }
    }
}
