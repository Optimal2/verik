// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

namespace Vdo.Core;

public static class VdoHistory
{
    public static VdoHead Replay(
        VdoObject value,
        IReadOnlyList<VdoHistoryEvent> history,
        Func<VdoObject, VdoHistoryEvent, bool>? authorizeIssuerSuccessor = null)
    {
        VdoModelValidator.ValidateObject(value);
        ArgumentNullException.ThrowIfNull(history);
        if (history.Count is < 1 or > VdoConstants.MaxHistoryLength)
        {
            throw new VdoFormatException(VdoErrorCodes.InvalidEvent, "History must be non-empty and within the format limit.");
        }

        var objectHash = Base64Url.Encode(HashBindings.ComputeObjectHash(value));
        var owner = value.Owner;
        var state = "active";
        for (var index = 0; index < history.Count; index++)
        {
            var historyEvent = history[index];
            VdoModelValidator.ValidateEvent(historyEvent);
            Require(historyEvent.Sequence == index, "History contains a sequence gap or non-unit increment.");
            Require(historyEvent.ObjectId == value.ObjectId && historyEvent.ObjectHash == objectHash,
                "History event is not bound to the embedded object.");
            HashBindings.ValidateEventHash(historyEvent);
            Require(state == "active", "No event may follow a terminal revoke.");

            if (index == 0)
            {
                Require(historyEvent.Operation == "issue" && historyEvent.PreviousHash is null,
                    "History must start with issue at sequence 0 and a null previous_hash.");
                Require(historyEvent.Actor == value.Issuer && historyEvent.Recipient == value.Owner,
                    "The issue actor and recipient must match the object issuer and first owner.");
                continue;
            }

            Require(historyEvent.PreviousHash == history[index - 1].EventHash,
                "previous_hash does not match the preceding event_hash.");
            switch (historyEvent.Operation)
            {
                case "transfer":
                    Require(historyEvent.Actor == owner, "transfer actor is not the current owner.");
                    Require(historyEvent.Recipient is not null, "transfer recipient is required.");
                    owner = historyEvent.Recipient!;
                    break;
                case "revoke":
                    Require(
                        historyEvent.Actor == value.Issuer || authorizeIssuerSuccessor?.Invoke(value, historyEvent) == true,
                        "revoke actor must be the object issuer or an explicitly authorised issuer successor.");
                    Require(historyEvent.Recipient is null, "revoke recipient must be null.");
                    Require(historyEvent.Reason is not null && !string.IsNullOrWhiteSpace(historyEvent.Reason.Code),
                        "revoke requires a machine-readable reason code.");
                    state = "revoked";
                    break;
                default:
                    throw new VdoFormatException(VdoErrorCodes.InvalidEvent, "Only the first event may be issue.");
            }
        }

        var head = history[^1];
        return new VdoHead(head.Sequence, head.EventHash, state, owner);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new VdoFormatException(VdoErrorCodes.InvalidEvent, message);
        }
    }
}
