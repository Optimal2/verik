// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using Vdo.Core;
using Vdo.Register.Abstractions;

namespace Vdo.Register.ScooterCoin;

internal static class SignatureRules
{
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

    internal static void VerifyHistory(VdoObject value, IReadOnlyList<VdoHistoryEvent> history, ISignatureVerifier verifier)
    {
        _ = VdoHistory.Replay(value, history);
        VerifyObject(value, verifier);
        foreach (VdoHistoryEvent historyEvent in history)
        {
            VerifyEvent(historyEvent, verifier);
        }
    }

    private static void Verify(KeyReference key, Signature signature, byte[] preimage, ISignatureVerifier verifier)
    {
        if (signature.KeyId != key.KeyId || signature.Suite != key.Suite || !verifier.Verify(key, signature, preimage))
        {
            throw new RegisterException(RegisterErrorCodes.InvalidSignature);
        }
    }
}
