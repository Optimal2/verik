// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Collections.ObjectModel;

namespace Vdo.Register.Abstractions;

public sealed class RegisterException : Exception
{
    private static readonly Dictionary<string, string> SafeMessages =
        new(StringComparer.Ordinal)
        {
            [RegisterErrorCodes.AlreadyExists] = "The object or event already exists.",
            [RegisterErrorCodes.NotFound] = "The requested register record was not found.",
            [RegisterErrorCodes.InvalidObject] = "The object or request is invalid.",
            [RegisterErrorCodes.InvalidEvent] = "The event, sequence or page request is invalid.",
            [RegisterErrorCodes.InvalidSignature] = "A signature is invalid.",
            [RegisterErrorCodes.WrongOwner] = "The transfer actor is not the current owner.",
            [RegisterErrorCodes.Revoked] = "The object is terminally revoked.",
            [RegisterErrorCodes.StaleHead] = "The expected head is stale.",
            [RegisterErrorCodes.ConflictingTransfer] = "Another transfer won from the expected head.",
            [RegisterErrorCodes.IdempotencyConflict] = "The idempotency key is bound to another request hash.",
            [RegisterErrorCodes.NotFinal] = "The register result is not final.",
            ["transaction_dropped"] = "The chain transaction is no longer available.",
            ["reorged"] = "A previously final receipt lost its active-chain block.",
            [RegisterErrorCodes.RegisterUnavailable] = "The register is unavailable.",
            [RegisterErrorCodes.PolicyDenied] = "The register policy denied the operation.",
            [RegisterErrorCodes.UnsupportedVersion] = "The format or protocol version is unsupported.",
            [RegisterErrorCodes.UnsupportedAlgorithm] = "The algorithm is unsupported.",
            [RegisterErrorCodes.Internal] = "The register operation failed unexpectedly.",
    };

    private static readonly HashSet<string> SafeDetailKeys = new(StringComparer.Ordinal)
    {
        "object_id",
        "event_hash",
        "sequence",
        "expected_previous_hash",
        "actual_head_event_hash",
        "actual_head_sequence",
    };

    public RegisterException(string errorCode)
        : this(errorCode, null)
    {
    }

    public RegisterException(string errorCode, IReadOnlyDictionary<string, string>? details)
        : base(GetSafeMessage(errorCode))
    {
        ErrorCode = errorCode;
        if (details is null)
        {
            Details = new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(StringComparer.Ordinal));
            return;
        }

        var copy = new Dictionary<string, string>(details.Count, StringComparer.Ordinal);
        foreach (var pair in details)
        {
            if (!SafeDetailKeys.Contains(pair.Key))
            {
                throw new ArgumentException("The register error detail key is not approved as safe.", nameof(details));
            }

            copy.Add(pair.Key, pair.Value);
        }

        Details = new ReadOnlyDictionary<string, string>(copy);
    }

    public string ErrorCode { get; }

    public IReadOnlyDictionary<string, string> Details { get; }

    private static string GetSafeMessage(string errorCode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(errorCode);
        if (!SafeMessages.TryGetValue(errorCode, out var message))
        {
            throw new ArgumentException("Unknown public register error code.", nameof(errorCode));
        }

        return message;
    }
}
