// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using Vdo.Core;

namespace Vdo.Crypto;

/// <summary>Signs P01's domain-separated preimages. Private key material is supplied by the caller.</summary>
public sealed class VdoSigner
{
    private readonly VdoSignatureSuiteRegistry _registry;

    public VdoSigner(VdoSignatureSuiteRegistry? registry = null) => _registry = registry ?? VdoSignatureSuiteRegistry.Default;

    public Signature SignObject(VdoObject value, byte[] privateKey) =>
        SignObjectHash(HashBindings.ComputeObjectHash(value), value.Issuer, privateKey);

    public Signature SignObjectHash(byte[] objectHash, KeyReference issuer, byte[] privateKey) =>
        Sign(HashBindings.ObjectSignaturePreimage(objectHash), issuer, privateKey);

    public Signature SignEvent(VdoHistoryEvent value, byte[] privateKey) =>
        SignEventHash(Base64Url.DecodeHash(value.EventHash, VdoErrorCodes.InvalidEvent), value.Actor, privateKey);

    public Signature SignEventHash(byte[] eventHash, KeyReference actor, byte[] privateKey) =>
        Sign(HashBindings.EventSignaturePreimage(eventHash), actor, privateKey);

    public Signature SignReceipt(VdoReceipt value, KeyReference registerKey, byte[] privateKey) =>
        SignReceiptHash(Base64Url.DecodeHash(value.ReceiptHash), registerKey, privateKey);

    public Signature SignReceiptHash(byte[] receiptHash, KeyReference registerKey, byte[] privateKey) =>
        Sign(HashBindings.ReceiptSignaturePreimage(receiptHash), registerKey, privateKey);

    public Signature SignProof(VdoProof value, byte[] privateKey) =>
        SignProofHash(Base64Url.DecodeHash(value.ProofHash), value.Exporter, privateKey);

    public Signature SignProofHash(byte[] proofHash, KeyReference exporter, byte[] privateKey) =>
        Sign(HashBindings.ProofSignaturePreimage(proofHash), exporter, privateKey);

    public Signature SignPreimage(byte[] preimage, KeyReference key, byte[] privateKey) => Sign(preimage, key, privateKey);

    private Signature Sign(byte[] preimage, KeyReference key, byte[] privateKey)
    {
        ArgumentNullException.ThrowIfNull(key);
        var suite = _registry.Get(key.Suite);
        var publicKey = Base64Url.Decode(key.PublicKey, VdoErrorCodes.InvalidSignature);
        if (key.KeyId != VdoKeyIds.FromPublicKey(publicKey))
        {
            throw CryptoFailures.InvalidSignature("key_id is not SHA-256 of the raw public key bytes.");
        }

        var signature = suite.Sign(privateKey, key, preimage);
        return new Signature(key.Suite, key.KeyId, Base64Url.Encode(signature));
    }
}
