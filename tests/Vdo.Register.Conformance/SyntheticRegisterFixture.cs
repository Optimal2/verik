// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text.Json;
using Vdo.Core;
using Vdo.Register.Abstractions;

namespace Vdo.Register.Conformance;

public sealed class SyntheticRegisterFixture
{
    private static readonly DateTimeOffset EventTime = new(2026, 12, 8, 10, 15, 30, 123, TimeSpan.Zero);
    private readonly SyntheticSignatureProvider _signatures;
    private readonly RegisterReference _register;

    public SyntheticRegisterFixture(SyntheticSignatureProvider signatures, RegisterReference register)
    {
        ArgumentNullException.ThrowIfNull(signatures);
        ArgumentNullException.ThrowIfNull(register);
        _signatures = signatures;
        _register = register;
    }

    public IssueCommand Issue(string idempotencyKey, RegisterReference? registerOverride = null)
    {
        var issuer = SyntheticSignatureProvider.CreateKey("synthetic-issuer");
        var owner = SyntheticSignatureProvider.CreateKey("synthetic-owner-a");
        var unsignedObject = new VdoObject(
            VdoConstants.ObjectFormat,
            Guid.NewGuid(),
            issuer,
            owner,
            EventTime,
            JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["course"] = "DEMO-1" }),
            null,
            registerOverride ?? _register,
            VdoConstants.HashAlgorithm,
            SyntheticSignatureProvider.Placeholder(issuer));
        var objectHash = HashBindings.ComputeObjectHash(unsignedObject);
        var value = unsignedObject with
        {
            IssuerSignature = SyntheticSignatureProvider.Sign(issuer, HashBindings.ObjectSignaturePreimage(objectHash)),
        };
        var historyEvent = SignEvent(new VdoHistoryEvent(
            VdoConstants.EventVersion,
            0,
            "issue",
            value.ObjectId,
            Base64Url.Encode(objectHash),
            null,
            issuer,
            owner,
            EventTime,
            null,
            Base64Url.Encode(new byte[32]),
            [SyntheticSignatureProvider.Placeholder(issuer)]));
        return new IssueCommand(value, historyEvent, idempotencyKey);
    }

    public static TransferCommand Transfer(
        VdoObject value,
        HeadRecord head,
        KeyReference recipient,
        string idempotencyKey,
        KeyReference? actor = null)
    {
        var actualActor = actor ?? head.Owner;
        var historyEvent = SignEvent(new VdoHistoryEvent(
            VdoConstants.EventVersion,
            head.Sequence + 1,
            "transfer",
            value.ObjectId,
            Base64Url.Encode(HashBindings.ComputeObjectHash(value)),
            head.EventHash,
            actualActor,
            recipient,
            EventTime,
            null,
            Base64Url.Encode(new byte[32]),
            [SyntheticSignatureProvider.Placeholder(actualActor)]));
        return new TransferCommand(historyEvent, head.EventHash, idempotencyKey);
    }

    public static RevokeCommand Revoke(
        VdoObject value,
        HeadRecord head,
        string idempotencyKey,
        KeyReference? actor = null)
    {
        var actualActor = actor ?? value.Issuer;
        var historyEvent = SignEvent(new VdoHistoryEvent(
            VdoConstants.EventVersion,
            head.Sequence + 1,
            "revoke",
            value.ObjectId,
            Base64Url.Encode(HashBindings.ComputeObjectHash(value)),
            head.EventHash,
            actualActor,
            null,
            EventTime,
            new EventReason("synthetic_revoked", null),
            Base64Url.Encode(new byte[32]),
            [SyntheticSignatureProvider.Placeholder(actualActor)]));
        return new RevokeCommand(historyEvent, head.EventHash, idempotencyKey);
    }

    public static VdoHistoryEvent WithInvalidActorSignature(VdoHistoryEvent value)
    {
        var signature = new Signature(value.Actor.Suite, value.Actor.KeyId, Base64Url.Encode(new byte[32]));
        return value with { Signatures = [signature] };
    }

    public static VdoHistoryEvent ResignEvent(VdoHistoryEvent value) => SignEvent(value);

    private static VdoHistoryEvent SignEvent(VdoHistoryEvent unsigned)
    {
        var eventHash = HashBindings.ComputeEventHash(unsigned);
        var signed = unsigned with { EventHash = Base64Url.Encode(eventHash) };
        return signed with
        {
            Signatures = [SyntheticSignatureProvider.Sign(unsigned.Actor, HashBindings.EventSignaturePreimage(eventHash))],
        };
    }
}
