// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using Vdo.Core;

namespace Vdo.Crypto;

/// <summary>A complete signature or proof verification outcome. A failure never contains an accepted head.</summary>
public sealed record VdoVerificationResult
{
    private VdoVerificationResult(
        bool isValid,
        string? errorCode,
        string message,
        string? keyId,
        string? suite,
        int? trustArchiveVersion,
        DateTimeOffset? policyTime,
        VdoHead? head)
    {
        IsValid = isValid;
        ErrorCode = errorCode;
        Message = message;
        KeyId = keyId;
        Suite = suite;
        TrustArchiveVersion = trustArchiveVersion;
        PolicyTime = policyTime;
        Head = head;
    }

    public bool IsValid { get; }
    public string? ErrorCode { get; }
    public string Message { get; }
    public string? KeyId { get; }
    public string? Suite { get; }
    public int? TrustArchiveVersion { get; }
    public DateTimeOffset? PolicyTime { get; }
    public VdoHead? Head { get; }

    public static VdoVerificationResult Success(
        string keyId,
        string suite,
        int? trustArchiveVersion = null,
        DateTimeOffset? policyTime = null,
        VdoHead? head = null) =>
        new(true, null, "The signature and all requested policy checks are valid.", keyId, suite, trustArchiveVersion, policyTime, head);

    public static VdoVerificationResult Failure(string errorCode, string message, string? keyId = null, string? suite = null) =>
        new(false, errorCode, message, keyId, suite, null, null, null);
}

/// <summary>Extends the registry without changing v1 identifiers or preimage formats.</summary>
public interface IVdoSignatureSuite
{
    string Id { get; }
    int PublicKeyLength { get; }
    int SignatureLength { get; }
    KeyReference CreateKeyReference(byte[] publicKey);
    byte[] Sign(byte[] privateKey, KeyReference key, byte[] preimage);
    VdoVerificationResult Verify(KeyReference key, byte[] preimage, Signature signature);
}

public sealed class VdoSignatureSuiteRegistry
{
    private readonly Dictionary<string, IVdoSignatureSuite> _suites;

    public VdoSignatureSuiteRegistry(IEnumerable<IVdoSignatureSuite> suites)
    {
        ArgumentNullException.ThrowIfNull(suites);
        var map = new Dictionary<string, IVdoSignatureSuite>(StringComparer.Ordinal);
        foreach (var suite in suites)
        {
            ArgumentNullException.ThrowIfNull(suite);
            if (!map.TryAdd(suite.Id, suite))
            {
                throw new ArgumentException($"Duplicate signature suite id: {suite.Id}", nameof(suites));
            }
        }

        _suites = map;
    }

    public static VdoSignatureSuiteRegistry Default { get; } = new(
        [new Ed25519SignatureSuite(), new EcdsaSecp256r1Sha256SignatureSuite(),
            new Ed25519MLDsa44SignatureSuite(MLDsaProviders.AutoResolve)]);

    public static VdoSignatureSuiteRegistry Classical { get; } = new(
        [new Ed25519SignatureSuite(), new EcdsaSecp256r1Sha256SignatureSuite()]);

    public IVdoSignatureSuite Get(string suiteId)
    {
        ArgumentNullException.ThrowIfNull(suiteId);
        if (!_suites.TryGetValue(suiteId, out var suite))
        {
            throw new VdoFormatException(VdoErrorCodes.UnsupportedAlgorithm, $"Unsupported signature suite: {suiteId}");
        }

        return suite;
    }
}

internal static class CryptoFailures
{
    internal static VdoFormatException InvalidSignature(string message) =>
        new(VdoErrorCodes.InvalidSignature, message);

    internal static VdoVerificationResult InvalidSignatureResult(string message, Signature? signature = null) =>
        VdoVerificationResult.Failure(VdoErrorCodes.InvalidSignature, message, signature?.KeyId, signature?.Suite);
}
