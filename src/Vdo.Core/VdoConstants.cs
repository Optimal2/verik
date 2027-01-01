// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

namespace Vdo.Core;

public static class VdoConstants
{
    public const string ObjectFormat = "vdo-object-v1";
    public const string ProofFormat = "vdo-proof-v1";
    public const int EventVersion = 1;
    public const string HashAlgorithm = "sha-256";
    public const string Canonicalization = "jcs-rfc8785";
    public const string Ed25519 = "ed25519";
    public const string EcdsaSecp256r1Sha256 = "ecdsa-secp256r1-sha256";
    public const string Ed25519MLDsa44V1 = "ed25519-mldsa44-v1";
    public const string ObjectHashDomain = "vdo-object-v1\0";
    public const string ObjectSignatureDomain = "vdo-object-signature-v1\0";
    public const string EventHashDomain = "vdo-event-v1\0";
    public const string EventSignatureDomain = "vdo-event-signature-v1\0";
    public const string ReceiptHashDomain = "vdo-receipt-v1\0";
    public const string ReceiptSignatureDomain = "vdo-receipt-signature-v1\0";
    public const string ProofHashDomain = "vdo-proof-v1\0";
    public const string ProofSignatureDomain = "vdo-proof-signature-v1\0";
    public const string HybridSignatureDomain = "vdo-hybrid-signature-v1\0";
    public const long MaxSafeInteger = 9_007_199_254_740_991;
    public const int MaxJsonBytes = 16 * 1024 * 1024;
    public const int MaxJsonDepth = 64;
    public const int MaxJsonStringLength = 65_536;
    public const int MaxJsonArrayItems = 10_000;
    public const int MaxHistoryLength = 10_000;
    public const int MaxReceipts = 256;
    public const int MaxSignaturesPerEvent = 16;
    public const int MaxReasonTextLength = 1_024;
}

public static class VdoErrorCodes
{
    public const string InvalidObject = "invalid_object";
    public const string InvalidEvent = "invalid_event";
    public const string InvalidSignature = "invalid_signature";
    public const string WrongOwner = "wrong_owner";
    public const string Revoked = "revoked";
    public const string StaleHead = "stale_head";
    public const string ConflictingTransfer = "conflicting_transfer";
    public const string NotFinal = "not_final";
    public const string UnsupportedVersion = "unsupported_version";
    public const string UnsupportedAlgorithm = "unsupported_algorithm";
}
