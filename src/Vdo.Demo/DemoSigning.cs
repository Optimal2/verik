// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text.Json;
using System.Text.Json.Nodes;
using Vdo.Core;
using Vdo.Crypto;

namespace Vdo.Demo;

internal sealed record DemoIdentity(string Label, string Role, KeyReference Reference, byte[] PrivateKey)
{
    internal DemoPublicIdentity Public => new(Label, Role, true, Reference);
}

internal sealed class DemoSigning
{
    private readonly VdoSigner _signer = new();
    private long _timestampOffset;

    internal DemoSigning(IReadOnlyDictionary<string, DemoIdentity> identities)
    {
        Identities = identities;
    }

    internal IReadOnlyDictionary<string, DemoIdentity> Identities { get; }

    internal (VdoObject Object, VdoHistoryEvent Event, byte[] Body, JsonElement Request) Issue(RegisterInfo register)
    {
        var issuer = Identities["issuer"];
        var owner = Identities["alice"];
        var createdAt = NextTimestamp();
        var placeholder = new VdoObject(
            VdoConstants.ObjectFormat,
            Guid.NewGuid(),
            issuer.Reference,
            owner.Reference,
            createdAt,
            JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["course"] = "DEMO-1",
                ["description"] = "Syntetiskt demonstrationscertifikat",
                ["synthetic"] = true,
            }),
            null,
            new RegisterReference(register.Track, register.Network, register.ProtocolVersion),
            VdoConstants.HashAlgorithm,
            Placeholder(issuer.Reference));
        var value = placeholder with { IssuerSignature = _signer.SignObject(placeholder, issuer.PrivateKey) };
        var issue = SignEvent(new VdoHistoryEvent(
            VdoConstants.EventVersion,
            0,
            "issue",
            value.ObjectId,
            Base64Url.Encode(HashBindings.ComputeObjectHash(value)),
            null,
            issuer.Reference,
            owner.Reference,
            createdAt.AddMilliseconds(1),
            null,
            Base64Url.Encode(new byte[32]),
            [Placeholder(issuer.Reference)]), issuer);
        var body = JsonSerializer.SerializeToUtf8Bytes(new JsonObject
        {
            ["object"] = JsonNode.Parse(VdoJson.SerializeObject(value)),
            ["event"] = JsonNode.Parse(VdoJson.SerializeEvent(issue)),
        });
        return (value, issue, body, Parse(body));
    }

    internal (VdoHistoryEvent Event, byte[] Body, JsonElement Request) Transfer(
        VdoObject value,
        HeadInfo head,
        string actorName,
        string recipientName)
    {
        var actor = Identities[actorName];
        var recipient = Identities[recipientName];
        var transfer = SignEvent(new VdoHistoryEvent(
            VdoConstants.EventVersion,
            head.Sequence + 1,
            "transfer",
            value.ObjectId,
            Base64Url.Encode(HashBindings.ComputeObjectHash(value)),
            head.EventHash,
            actor.Reference,
            recipient.Reference,
            NextTimestamp(),
            null,
            Base64Url.Encode(new byte[32]),
            [Placeholder(actor.Reference)]), actor);
        return Change(transfer, head.EventHash);
    }

    internal (VdoHistoryEvent Event, byte[] Body, JsonElement Request) Revoke(VdoObject value, HeadInfo head)
    {
        var issuer = Identities["issuer"];
        var revoke = SignEvent(new VdoHistoryEvent(
            VdoConstants.EventVersion,
            head.Sequence + 1,
            "revoke",
            value.ObjectId,
            Base64Url.Encode(HashBindings.ComputeObjectHash(value)),
            head.EventHash,
            issuer.Reference,
            null,
            NextTimestamp(),
            new EventReason("demo_revoked", "Syntetisk återkallelse i demon"),
            Base64Url.Encode(new byte[32]),
            [Placeholder(issuer.Reference)]), issuer);
        return Change(revoke, head.EventHash);
    }

    private static (VdoHistoryEvent, byte[], JsonElement) Change(VdoHistoryEvent value, string expectedPreviousHash)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(new JsonObject
        {
            ["event"] = JsonNode.Parse(VdoJson.SerializeEvent(value)),
            ["expected_previous_hash"] = expectedPreviousHash,
        });
        return (value, body, Parse(body));
    }

    private VdoHistoryEvent SignEvent(VdoHistoryEvent value, DemoIdentity actor)
    {
        var withHash = value with { EventHash = Base64Url.Encode(HashBindings.ComputeEventHash(value)) };
        return withHash with { Signatures = [_signer.SignEvent(withHash, actor.PrivateKey)] };
    }

    private DateTimeOffset NextTimestamp()
    {
        var now = DateTimeOffset.UtcNow;
        var milliseconds = new DateTimeOffset(now.Ticks - now.Ticks % TimeSpan.TicksPerMillisecond, TimeSpan.Zero);
        return milliseconds.AddMilliseconds(_timestampOffset++);
    }

    private static Signature Placeholder(KeyReference key) => new(key.Suite, key.KeyId, Base64Url.Encode(new byte[64]));

    private static JsonElement Parse(byte[] body)
    {
        using var document = JsonDocument.Parse(body);
        return document.RootElement.Clone();
    }
}
