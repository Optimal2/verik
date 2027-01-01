// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using Vdo.Core;

namespace Vdo.Crypto;

/// <summary>Verification policy is independent of the profile selected when new objects are signed.</summary>
public sealed record VdoSignatureVerificationPolicy(bool AllowHybrid, bool RequireHybrid)
{
    public static VdoSignatureVerificationPolicy Default { get; } = new(AllowHybrid: true, RequireHybrid: false);
    public static VdoSignatureVerificationPolicy ClassicalOnly { get; } = new(AllowHybrid: false, RequireHybrid: false);
    public static VdoSignatureVerificationPolicy HybridRequired { get; } = new(AllowHybrid: true, RequireHybrid: true);

    internal VdoVerificationResult? Validate(VdoProof proof)
    {
        foreach (var signature in EnumerateSignatures(proof))
        {
            if (signature.Suite == VdoConstants.Ed25519MLDsa44V1 && !AllowHybrid)
            {
                return VdoVerificationResult.Failure(
                    VdoErrorCodes.UnsupportedAlgorithm,
                    "The verifier policy does not allow the hybrid signature profile.",
                    signature.KeyId,
                    signature.Suite);
            }

            if (signature.Suite != VdoConstants.Ed25519MLDsa44V1 && RequireHybrid)
            {
                return VdoVerificationResult.Failure(
                    VdoErrorCodes.UnsupportedAlgorithm,
                    "The verifier policy requires the hybrid signature profile for every signature.",
                    signature.KeyId,
                    signature.Suite);
            }
        }

        return null;
    }

    private static IEnumerable<Signature> EnumerateSignatures(VdoProof proof)
    {
        yield return proof.Object.IssuerSignature;
        foreach (var historyEvent in proof.History)
        {
            foreach (var signature in historyEvent.Signatures)
            {
                yield return signature;
            }
        }

        foreach (var receipt in proof.Receipts)
        {
            yield return receipt.ReceiptSignature;
        }

        yield return proof.ProofSignature;
    }
}
