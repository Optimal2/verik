// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using Vdo.Core;

namespace Vdo.Crypto;

/// <summary>Combines mathematical verification with role, network and event-time trust policy.</summary>
public sealed class VdoTrustedVerifier
{
    private readonly VdoVerifier _verifier;
    private readonly VdoSignatureSuiteRegistry _registry;

    public VdoTrustedVerifier(VdoSignatureSuiteRegistry? registry = null)
    {
        _registry = registry ?? VdoSignatureSuiteRegistry.Default;
        _verifier = new VdoVerifier(_registry);
    }

    public VdoVerificationResult VerifyObject(VdoObject value, VdoTrustArchive archive)
    {
        var result = _verifier.VerifyObject(value);
        if (!result.IsValid)
        {
            return result;
        }

        return Trust(value.IssuerSignature, () => archive.Resolve(
            value.Issuer, VdoTrustRoles.Issuer, value.Register.Network, value.CreatedAt), archive.Version, value.CreatedAt);
    }

    public VdoVerificationResult VerifyEvent(VdoHistoryEvent value, string network, VdoTrustArchive archive)
    {
        var result = _verifier.VerifyEvent(value);
        if (!result.IsValid)
        {
            return result;
        }

        var role = ActorRole(value.Operation);
        return Trust(value.Actor, () => archive.Resolve(value.Actor, role, network, value.OccurredAt), archive.Version, value.OccurredAt);
    }

    public VdoVerificationResult VerifyReceipt(VdoReceipt value, VdoTrustArchive archive)
    {
        try
        {
            _ = _registry.Get(value.ReceiptSignature.Suite);
            var trusted = archive.Resolve(value.ReceiptSignature, VdoTrustRoles.Register, value.Network, value.ObservedAt);
            var result = _verifier.VerifyReceipt(value, trusted.Reference);
            return result.IsValid
                ? VdoVerificationResult.Success(trusted.KeyId, trusted.Suite, archive.Version, value.ObservedAt)
                : result;
        }
        catch (VdoFormatException exception)
        {
            return VdoVerificationResult.Failure(exception.ErrorCode, exception.Message, value.ReceiptSignature.KeyId, value.ReceiptSignature.Suite);
        }
    }

    public VdoVerificationResult VerifyProofSignature(VdoProof value, string network, VdoTrustArchive archive)
    {
        var result = _verifier.VerifyProof(value);
        if (!result.IsValid)
        {
            return result;
        }

        return Trust(value.ProofSignature, () => archive.Resolve(
            value.Exporter, VdoTrustRoles.Exporter, network, value.ExportedAt), archive.Version, value.ExportedAt);
    }

    internal static string ActorRole(string operation) => operation switch
    {
        "issue" or "revoke" => VdoTrustRoles.Issuer,
        "transfer" => VdoTrustRoles.Owner,
        _ => VdoTrustRoles.Owner,
    };

    private static VdoVerificationResult Trust(
        Signature signature,
        Func<VdoTrustedKey> resolve,
        int archiveVersion,
        DateTimeOffset policyTime) => Trust(signature.KeyId, signature.Suite, resolve, archiveVersion, policyTime);

    private static VdoVerificationResult Trust(
        KeyReference key,
        Func<VdoTrustedKey> resolve,
        int archiveVersion,
        DateTimeOffset policyTime) => Trust(key.KeyId, key.Suite, resolve, archiveVersion, policyTime);

    private static VdoVerificationResult Trust(
        string keyId,
        string suite,
        Func<VdoTrustedKey> resolve,
        int archiveVersion,
        DateTimeOffset policyTime)
    {
        try
        {
            var trusted = resolve();
            return VdoVerificationResult.Success(trusted.KeyId, trusted.Suite, archiveVersion, policyTime);
        }
        catch (VdoFormatException exception)
        {
            return VdoVerificationResult.Failure(exception.ErrorCode, exception.Message, keyId, suite);
        }
    }
}

/// <summary>Full offline cryptographic verification of P01 structure, every signature and trust policy.</summary>
public static class VdoProofCrypto
{
    public static VdoVerificationResult Verify(
        VdoProof proof,
        VdoTrustArchive archive,
        VdoSignatureSuiteRegistry? registry = null,
        VdoSignatureVerificationPolicy? policy = null)
    {
        ArgumentNullException.ThrowIfNull(proof);
        ArgumentNullException.ThrowIfNull(archive);
        var actualRegistry = registry ?? VdoSignatureSuiteRegistry.Default;
        var verifier = new VdoVerifier(actualRegistry);
        var trusted = new VdoTrustedVerifier(actualRegistry);
        try
        {
            VdoHead head;
            try
            {
                head = VdoProofValidator.ValidateStructureAndHashes(proof, archive.IsAuthorizedIssuerSuccessor);
            }
            catch (VdoFormatException exception) when (
                exception.ErrorCode == VdoErrorCodes.InvalidEvent && IsMissingExactIssuer(proof, archive))
            {
                var issuer = proof.Object.Issuer;
                return ContextualFailure(
                    VdoVerificationResult.Failure(
                        VdoErrorCodes.InvalidSignature,
                        "The mathematically identified key is not present in the trust archive and is untrusted.",
                        issuer.KeyId,
                        issuer.Suite),
                    $"History event 0 requires trusted issuer key {issuer.KeyId}.");
            }

            var network = proof.Object.Register.Network;
            var policyFailure = (policy ?? VdoSignatureVerificationPolicy.Default).Validate(proof);
            if (policyFailure is not null)
            {
                return policyFailure;
            }

            var result = trusted.VerifyObject(proof.Object, archive);
            if (!result.IsValid)
            {
                return ContextualFailure(
                    result,
                    $"History event 0 requires trusted issuer key {proof.Object.Issuer.KeyId}.");
            }

            for (var index = 0; index < proof.History.Count; index++)
            {
                var historyEvent = proof.History[index];
                result = VerifyWholeEvent(historyEvent, network, archive, verifier, trusted);
                if (!result.IsValid)
                {
                    return ContextualFailure(
                        result,
                        $"History event {index} requires trusted actor key {historyEvent.Actor.KeyId}.");
                }
            }

            foreach (var receipt in proof.Receipts)
            {
                result = trusted.VerifyReceipt(receipt, archive);
                if (!result.IsValid)
                {
                    return ContextualFailure(
                        result,
                        $"Receipt for history event {receipt.Sequence} requires trusted register key {receipt.ReceiptSignature.KeyId}.");
                }
            }

            result = trusted.VerifyProofSignature(proof, network, archive);
            return result.IsValid
                ? VdoVerificationResult.Success(
                    proof.Exporter.KeyId,
                    proof.Exporter.Suite,
                    archive.Version,
                    proof.ExportedAt,
                    head)
                : result;
        }
        catch (VdoFormatException exception)
        {
            return VdoVerificationResult.Failure(exception.ErrorCode, exception.Message);
        }
    }

    private static bool IsMissingExactIssuer(VdoProof proof, VdoTrustArchive archive) =>
        proof.Object is not null && !archive.Keys.Any(key =>
            key.KeyId == proof.Object.Issuer.KeyId &&
            key.Suite == proof.Object.Issuer.Suite &&
            key.PublicKey == proof.Object.Issuer.PublicKey);

    private static VdoVerificationResult ContextualFailure(VdoVerificationResult result, string context) =>
        VdoVerificationResult.Failure(
            result.ErrorCode ?? VdoErrorCodes.InvalidSignature,
            $"{context} {result.Message}",
            result.KeyId,
            result.Suite);

    private static VdoVerificationResult VerifyWholeEvent(
        VdoHistoryEvent historyEvent,
        string network,
        VdoTrustArchive archive,
        VdoVerifier verifier,
        VdoTrustedVerifier trusted)
    {
        var actorSignatureFound = false;
        foreach (var signature in historyEvent.Signatures)
        {
            var isActor = signature.KeyId == historyEvent.Actor.KeyId && signature.Suite == historyEvent.Actor.Suite;
            KeyReference key;
            if (isActor)
            {
                actorSignatureFound = true;
                key = historyEvent.Actor;
            }
            else
            {
                try
                {
                    key = archive.Resolve(signature, null, network, historyEvent.OccurredAt).Reference;
                }
                catch (VdoFormatException exception)
                {
                    return VdoVerificationResult.Failure(exception.ErrorCode, exception.Message, signature.KeyId, signature.Suite);
                }
            }

            var result = verifier.VerifyEventHash(
                Base64Url.DecodeHash(historyEvent.EventHash, VdoErrorCodes.InvalidEvent), key, signature);
            if (!result.IsValid)
            {
                return result;
            }
        }

        if (!actorSignatureFound)
        {
            return CryptoFailures.InvalidSignatureResult("The mandatory actor signature is missing.");
        }

        return trusted.VerifyEvent(historyEvent, network, archive);
    }
}
