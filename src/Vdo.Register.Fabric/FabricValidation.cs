// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Globalization;
using Vdo.Core;
using Vdo.Register.Abstractions;

namespace Vdo.Register.Fabric;

internal static class FabricValidation
{
    internal static void ObjectAndEvent(VdoObject value, VdoHistoryEvent historyEvent)
    {
        VdoModelValidator.ValidateObject(value);
        VdoModelValidator.ValidateEvent(historyEvent);
        HashBindings.ValidateEventHash(historyEvent);
    }

    internal static void Event(VdoHistoryEvent value, string expectedPreviousHash)
    {
        VdoModelValidator.ValidateEvent(value);
        HashBindings.ValidateEventHash(value);
        _ = Base64Url.DecodeHash(expectedPreviousHash, RegisterErrorCodes.InvalidEvent);
    }

    internal static void VerifyObject(VdoObject value, ISignatureVerifier verifier) =>
        Verify(value.Issuer, value.IssuerSignature, HashBindings.ObjectSignaturePreimage(HashBindings.ComputeObjectHash(value)), verifier);

    internal static void VerifyEvent(VdoHistoryEvent value, ISignatureVerifier verifier)
    {
        Signature? signature = value.Signatures.SingleOrDefault(item =>
            item.KeyId == value.Actor.KeyId && item.Suite == value.Actor.Suite);
        if (signature is null)
        {
            throw new RegisterException(RegisterErrorCodes.InvalidSignature);
        }

        Verify(value.Actor, signature, HashBindings.EventSignaturePreimage(Base64Url.DecodeHash(value.EventHash)), verifier);
    }

    internal static void IdempotencyKey(string value, string errorCode)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 256 || value.Trim() != value)
        {
            throw new RegisterException(errorCode);
        }
    }

    internal static void Page(long afterSequence, int limit)
    {
        if (afterSequence < -1 || afterSequence > VdoConstants.MaxSafeInteger || limit is < 1 or > FabricRegister.MaxPageSize)
        {
            throw new RegisterException(RegisterErrorCodes.InvalidEvent);
        }
    }

    internal static RegisterException MapFormat(VdoFormatException exception, Guid? objectId) =>
        objectId.HasValue && objectId.Value != Guid.Empty
            ? Error(exception.ErrorCode, objectId.Value)
            : new RegisterException(exception.ErrorCode);

    internal static RegisterException Error(string code, Guid objectId, HeadRecord? head = null, string? expected = null)
    {
        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["object_id"] = objectId.ToString("D"),
        };
        if (head is not null)
        {
            details["actual_head_event_hash"] = head.EventHash;
            details["actual_head_sequence"] = head.Sequence.ToString(CultureInfo.InvariantCulture);
        }

        if (expected is not null)
        {
            details["expected_previous_hash"] = expected;
        }

        return new RegisterException(code, details);
    }

    private static void Verify(KeyReference key, Signature signature, byte[] preimage, ISignatureVerifier verifier)
    {
        if (signature.KeyId != key.KeyId || signature.Suite != key.Suite || !verifier.Verify(key, signature, preimage))
        {
            throw new RegisterException(RegisterErrorCodes.InvalidSignature);
        }
    }
}
