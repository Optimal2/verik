// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

namespace Vdo.Register.Abstractions;

public static class RegisterErrorCodes
{
    public const string AlreadyExists = "already_exists";
    public const string NotFound = "not_found";
    public const string InvalidObject = "invalid_object";
    public const string InvalidEvent = "invalid_event";
    public const string InvalidSignature = "invalid_signature";
    public const string WrongOwner = "wrong_owner";
    public const string Revoked = "revoked";
    public const string StaleHead = "stale_head";
    public const string ConflictingTransfer = "conflicting_transfer";
    public const string IdempotencyConflict = "idempotency_conflict";
    public const string NotFinal = "not_final";
    public const string RegisterUnavailable = "register_unavailable";
    public const string PolicyDenied = "policy_denied";
    public const string UnsupportedVersion = "unsupported_version";
    public const string UnsupportedAlgorithm = "unsupported_algorithm";
    public const string Internal = "internal";
}
