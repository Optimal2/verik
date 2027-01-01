// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Org.BouncyCastle.Crypto.Parameters;
using Vdo.Core;
using Vdo.Crypto;
using Vdo.Register.Abstractions;
using Vdo.Register.Memory;
using Vdo.Register.PostgreSql;

namespace Vdo.Acceptance.Tests;

internal sealed record SyntheticAcceptanceKey(byte[] PrivateKey, KeyReference Public);

internal sealed class CoreAcceptanceHarness
{
    internal const string Network = "synthetic-core-acceptance";
    private static readonly DateTimeOffset InitialTime = VdoTime.Parse("2026-01-01T00:00:00.000Z");
    private readonly CryptoRegisterSignatures _registerSignatures;

    internal CoreAcceptanceHarness()
    {
        Issuer = CreateKey("core-issuer");
        OwnerA = CreateKey("core-owner-a");
        OwnerB = CreateKey("core-owner-b");
        OwnerC = CreateKey("core-owner-c");
        RegisterKey = CreateKey("core-register");
        Exporter = CreateKey("core-exporter");
        _registerSignatures = new CryptoRegisterSignatures(RegisterKey);
        Register = CreateEmptyRegister();
        Archive = CreateArchive(Network);
    }

    internal SyntheticAcceptanceKey Issuer { get; }

    internal SyntheticAcceptanceKey OwnerA { get; }

    internal SyntheticAcceptanceKey OwnerB { get; }

    internal SyntheticAcceptanceKey OwnerC { get; }

    internal SyntheticAcceptanceKey RegisterKey { get; }

    internal SyntheticAcceptanceKey Exporter { get; }

    internal MemoryRegister Register { get; }

    internal VdoTrustArchive Archive { get; }

    internal MemoryRegister CreateEmptyRegister() => new(
        Network,
        _registerSignatures,
        _registerSignatures,
        new FixedAcceptanceTimeProvider(InitialTime.AddMinutes(1)));

    internal PostgreSqlRegister CreatePostgreSqlRegister(string connectionString, string network) => new(
        connectionString,
        network,
        _registerSignatures,
        _registerSignatures,
        timeProvider: new FixedAcceptanceTimeProvider(InitialTime.AddMinutes(1)));

    internal VdoTrustArchive CreateArchive(string network) => new(11,
    [
        Trusted(Issuer.Public, VdoTrustRoles.Issuer, network),
        Trusted(OwnerA.Public, VdoTrustRoles.Owner, network),
        Trusted(OwnerB.Public, VdoTrustRoles.Owner, network),
        Trusted(OwnerC.Public, VdoTrustRoles.Owner, network),
        Trusted(RegisterKey.Public, VdoTrustRoles.Register, network),
        Trusted(Exporter.Public, VdoTrustRoles.Exporter, network),
    ]);

    internal IssueCommand CreateIssue(string idempotencyKey, RegisterReference? register = null, Guid? objectId = null)
    {
        var signer = new VdoSigner();
        var unsignedObject = new VdoObject(
            VdoConstants.ObjectFormat,
            objectId ?? Guid.NewGuid(),
            Issuer.Public,
            OwnerA.Public,
            InitialTime,
            JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["course"] = "DEMO-1",
                ["synthetic"] = true,
            }),
            null,
            register ?? new RegisterReference("memory", Network, MemoryRegister.ProtocolVersion),
            VdoConstants.HashAlgorithm,
            Placeholder(Issuer.Public));
        var value = unsignedObject with { IssuerSignature = signer.SignObject(unsignedObject, Issuer.PrivateKey) };
        var issueEvent = SignEvent(new VdoHistoryEvent(
            VdoConstants.EventVersion,
            0,
            "issue",
            value.ObjectId,
            Base64Url.Encode(HashBindings.ComputeObjectHash(value)),
            null,
            Issuer.Public,
            OwnerA.Public,
            InitialTime.AddSeconds(1),
            null,
            Base64Url.Encode(new byte[32]),
            [Placeholder(Issuer.Public)]), Issuer);
        return new IssueCommand(value, issueEvent, idempotencyKey);
    }

    internal static TransferCommand CreateTransfer(
        VdoObject value,
        HeadRecord head,
        SyntheticAcceptanceKey actor,
        SyntheticAcceptanceKey recipient,
        string idempotencyKey)
    {
        var historyEvent = SignEvent(new VdoHistoryEvent(
            VdoConstants.EventVersion,
            head.Sequence + 1,
            "transfer",
            value.ObjectId,
            Base64Url.Encode(HashBindings.ComputeObjectHash(value)),
            head.EventHash,
            actor.Public,
            recipient.Public,
            InitialTime.AddSeconds(head.Sequence + 2),
            null,
            Base64Url.Encode(new byte[32]),
            [Placeholder(actor.Public)]), actor);
        return new TransferCommand(historyEvent, head.EventHash, idempotencyKey);
    }

    internal RevokeCommand CreateRevoke(
        VdoObject value,
        HeadRecord head,
        string idempotencyKey)
    {
        var historyEvent = SignEvent(new VdoHistoryEvent(
            VdoConstants.EventVersion,
            head.Sequence + 1,
            "revoke",
            value.ObjectId,
            Base64Url.Encode(HashBindings.ComputeObjectHash(value)),
            head.EventHash,
            Issuer.Public,
            null,
            InitialTime.AddSeconds(head.Sequence + 2),
            new EventReason("demo_revoked", "Synthetic core acceptance revocation."),
            Base64Url.Encode(new byte[32]),
            [Placeholder(Issuer.Public)]), Issuer);
        return new RevokeCommand(historyEvent, head.EventHash, idempotencyKey);
    }

    internal async Task<VdoProof> ExportProofAsync(IRegister register, Guid objectId)
    {
        var objectRecord = await register.GetObject(objectId);
        var history = await register.GetHistory(objectId, -1, 1000);
        var head = await register.GetHead(objectId);
        var receipts = new List<VdoReceipt>(history.Events.Count);
        foreach (var historyEvent in history.Events)
        {
            receipts.Add(await register.GetReceipt(objectId, historyEvent.EventHash));
        }

        var unsignedProof = new VdoProof(
            VdoConstants.ProofFormat,
            Guid.NewGuid(),
            InitialTime.AddMinutes(2),
            objectRecord.Object,
            history.Events,
            new VdoHead(head.Sequence, head.EventHash, head.State, head.Owner),
            receipts,
            Exporter.Public,
            Base64Url.Encode(new byte[32]),
            Placeholder(Exporter.Public));
        var withHash = unsignedProof with { ProofHash = Base64Url.Encode(HashBindings.ComputeProofHash(unsignedProof)) };
        return withHash with { ProofSignature = new VdoSigner().SignProof(withHash, Exporter.PrivateKey) };
    }

    internal async Task<MemoryRegister> RestoreFromProofBytesAsync(byte[] exportedBytes)
    {
        var proof = VdoJson.DeserializeProof(exportedBytes);
        var restored = CreateEmptyRegister();
        _ = await restored.Issue(new IssueCommand(proof.Object, proof.History[0], "restore-issue-0"));
        foreach (var historyEvent in proof.History.Skip(1))
        {
            switch (historyEvent.Operation)
            {
                case "transfer":
                    _ = await restored.Transfer(new TransferCommand(
                        historyEvent,
                        historyEvent.PreviousHash!,
                        $"restore-transfer-{historyEvent.Sequence}"));
                    break;
                case "revoke":
                    _ = await restored.Revoke(new RevokeCommand(
                        historyEvent,
                        historyEvent.PreviousHash!,
                        $"restore-revoke-{historyEvent.Sequence}"));
                    break;
                default:
                    throw new InvalidOperationException($"Cannot restore operation {historyEvent.Operation}.");
            }
        }

        return restored;
    }

    private static SyntheticAcceptanceKey CreateKey(string label)
    {
        var seed = SHA256.HashData(Encoding.ASCII.GetBytes("SYNTHETIC-TEST-ONLY:core-acceptance:" + label));
        var privateParameters = new Ed25519PrivateKeyParameters(seed);
        var publicKey = privateParameters.GeneratePublicKey().GetEncoded();
        var reference = VdoSignatureSuiteRegistry.Default.Get(VdoConstants.Ed25519).CreateKeyReference(publicKey);
        return new SyntheticAcceptanceKey(seed, reference);
    }

    private static VdoTrustedKey Trusted(KeyReference key, string role, string network) => new(
        key.KeyId,
        key.Suite,
        key.PublicKey,
        role,
        network,
        VdoTime.Parse("2020-01-01T00:00:00.000Z"),
        VdoTime.Parse("2030-01-01T00:00:00.000Z"),
        null);

    private static Signature Placeholder(KeyReference key) => new(
        key.Suite,
        key.KeyId,
        Base64Url.Encode(new byte[64]));

    private static VdoHistoryEvent SignEvent(VdoHistoryEvent unsigned, SyntheticAcceptanceKey actor)
    {
        var withHash = unsigned with { EventHash = Base64Url.Encode(HashBindings.ComputeEventHash(unsigned)) };
        return withHash with { Signatures = [new VdoSigner().SignEvent(withHash, actor.PrivateKey)] };
    }

    private sealed class CryptoRegisterSignatures(SyntheticAcceptanceKey registerKey) : ISignatureVerifier, IReceiptSigner
    {
        private readonly VdoSigner _signer = new();
        private readonly VdoVerifier _verifier = new();

        public string Suite => registerKey.Public.Suite;

        public string KeyId => registerKey.Public.KeyId;

        public Signature Sign(ReadOnlySpan<byte> preimage) =>
            _signer.SignPreimage(preimage.ToArray(), registerKey.Public, registerKey.PrivateKey);

        public bool Verify(KeyReference key, Signature signature, ReadOnlySpan<byte> preimage) =>
            _verifier.VerifyPreimage(preimage.ToArray(), key, signature).IsValid;
    }

    private sealed class FixedAcceptanceTimeProvider(DateTimeOffset value) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => value;
    }
}
