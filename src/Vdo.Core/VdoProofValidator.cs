// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

namespace Vdo.Core;

/// <summary>Checks structure and hashes. Signature cryptography and trust are deliberately handled by P02.</summary>
public static class VdoProofValidator
{
    public static VdoHead ValidateStructureAndHashes(
        VdoProof value,
        Func<VdoObject, VdoHistoryEvent, bool>? authorizeIssuerSuccessor = null)
    {
        VdoModelValidator.ValidateProofShape(value);
        var derivedHead = VdoHistory.Replay(value.Object, value.History, authorizeIssuerSuccessor);
        if (value.Head != derivedHead)
        {
            throw new VdoFormatException(VdoErrorCodes.InvalidEvent, "The declared head does not match replayed history.");
        }

        var authoritativeFinalHeadReceipt = false;
        foreach (var receipt in value.Receipts)
        {
            HashBindings.ValidateReceiptHash(receipt);
            if (receipt.ObjectId != value.Object.ObjectId || receipt.Sequence < 0 || receipt.Sequence >= value.History.Count)
            {
                throw new VdoFormatException(VdoErrorCodes.InvalidObject, "A receipt is not bound to an event in the embedded history.");
            }

            var historyEvent = value.History[checked((int)receipt.Sequence)];
            if (receipt.EventHash != historyEvent.EventHash)
            {
                throw new VdoFormatException(VdoErrorCodes.InvalidObject, "A receipt sequence and event_hash do not match the same history event.");
            }

            if (receipt.Role != "authoritative")
            {
                continue;
            }

            var register = value.Object.Register;
            if (receipt.Track != register.Track || receipt.Network != register.Network || receipt.ProtocolVersion != register.ProtocolVersion)
            {
                throw new VdoFormatException(VdoErrorCodes.InvalidObject, "An authoritative receipt does not match the object register.");
            }

            if (receipt.Sequence == derivedHead.Sequence && receipt.EventHash == derivedHead.EventHash && receipt.Status == "final")
            {
                authoritativeFinalHeadReceipt = true;
            }
        }

        if (!authoritativeFinalHeadReceipt)
        {
            throw new VdoFormatException(VdoErrorCodes.NotFinal, "A final authoritative receipt for the exported head is required.");
        }

        HashBindings.ValidateProofHash(value);
        return derivedHead;
    }
}
