// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Org.BouncyCastle.Crypto.Parameters;
using Vdo.Core;
using Vdo.Crypto;
using Vdo.Register.Abstractions;
using Vdo.Register.Memory;

namespace Vdo.Cli.Tests;

internal static class OfflineVectorGenerator
{
    internal const string Network = "synthetic-p06-memory";
    private static readonly DateTimeOffset CreatedAt = VdoTime.Parse("2026-02-03T10:15:30.123Z");
    private static readonly DateTimeOffset ExportedAt = VdoTime.Parse("2026-02-03T10:20:30.123Z");
    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    internal static async Task<IReadOnlyDictionary<string, byte[]>> GenerateAsync()
    {
        var payload = Encoding.ASCII.GetBytes("synthetic-p06-original\n");
        var otherPayload = payload.ToArray();
        otherPayload[0] ^= 1;
        var active = await CreateScenarioAsync(
            Guid.Parse("66666666-6666-4666-8666-666666666666"),
            Guid.Parse("77777777-7777-4777-8777-777777777777"),
            revoked: false,
            payload);
        var revoked = await CreateScenarioAsync(
            Guid.Parse("88888888-8888-4888-8888-888888888888"),
            Guid.Parse("99999999-9999-4999-8999-999999999999"),
            revoked: true,
            payload: null);
        var activeBytes = NormalizeLf(VdoJson.SerializeProof(active.Proof, indented: true));
        var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["active.vdo-proof.json"] = activeBytes,
            ["revoked.vdo-proof.json"] = NormalizeLf(VdoJson.SerializeProof(revoked.Proof, indented: true)),
            ["trust-archive.json"] = VdoTrustArchiveJson.Serialize(active.Archive, indented: true),
            ["unknown-anchor-trust-archive.json"] = VdoTrustArchiveJson.Serialize(
                new VdoTrustArchive(1, active.Archive.Keys.Where(key => key.Role != VdoTrustRoles.Exporter)),
                indented: true),
            ["payload.bin"] = payload,
            ["other-payload.bin"] = otherPayload,
            ["newer-version.vdo-proof.json"] = Tamper(activeBytes, root => root["format"] = "vdo-proof-v2"),
            ["tampered-claim.vdo-proof.json"] = Tamper(activeBytes, root =>
                root["object"]!["claims"]!["course"] = "P06-SABOTAGED"),
            ["tampered-recipient.vdo-proof.json"] = Tamper(activeBytes, root =>
                root["history"]![1]!["recipient"]!["public_key"] = Base64Url.Encode(new byte[32])),
            ["tampered-event-hash.vdo-proof.json"] = Tamper(activeBytes, root =>
                root["history"]![0]!["event_hash"] = Base64Url.Encode(new byte[32])),
            ["tampered-receipt-detail.vdo-proof.json"] = Tamper(activeBytes, root =>
                root["receipts"]![0]!["details"]!["register_sequence"] = 999),
            ["invalid-receipt-profile-resigned.vdo-proof.json"] = NormalizeLf(
                VdoJson.SerializeProof(active.CreateInvalidReceiptProof(), indented: true)),
            ["tampered-proof-signature.vdo-proof.json"] = Tamper(activeBytes, root =>
                root["proof_signature"]!["value"] = Base64Url.Encode(new byte[64])),
        };
        return files;
    }

    internal static Task<OfflineScenario> CreateActiveScenarioAsync() => CreateScenarioAsync(
        Guid.Parse("66666666-6666-4666-8666-666666666666"),
        Guid.Parse("77777777-7777-4777-8777-777777777777"),
        revoked: false,
        Encoding.ASCII.GetBytes("synthetic-p06-original\n"));

    internal static Task<OfflineScenario> CreateHybridScenarioAsync() => CreateScenarioAsync(
        Guid.Parse("12121212-1212-4121-8121-121212121212"),
        Guid.Parse("34343434-3434-4343-8343-343434343434"),
        revoked: false,
        Encoding.ASCII.GetBytes("synthetic-hybrid-original\n"),
        hybrid: true);

    private static async Task<OfflineScenario> CreateScenarioAsync(
        Guid objectId,
        Guid proofId,
        bool revoked,
        byte[]? payload,
        bool hybrid = false)
    {
        var issuer = CreateKey("p06-issuer", hybrid);
        var owner = CreateKey("p06-owner-a", hybrid);
        var recipient = CreateKey("p06-owner-b", hybrid);
        var registerKey = CreateKey("p06-register", hybrid);
        var exporter = CreateKey("p06-exporter", hybrid);
        var signer = new VdoSigner();
        var signatures = new CryptoRegisterSignatures(registerKey);
        var register = new MemoryRegister(Network, signatures, signatures, new FixedTimeProvider(CreatedAt.AddMinutes(2)));
        var objectValue = CreateObject(objectId, issuer, owner, payload, signer);
        var issue = SignEvent(new VdoHistoryEvent(
            VdoConstants.EventVersion,
            0,
            "issue",
            objectId,
            Base64Url.Encode(HashBindings.ComputeObjectHash(objectValue)),
            null,
            issuer.Public,
            owner.Public,
            CreatedAt.AddSeconds(1),
            null,
            Base64Url.Encode(new byte[32]),
            [Placeholder(issuer.Public)]), issuer, signer);
        _ = await register.Issue(new IssueCommand(objectValue, issue, "p06-issue-" + objectId.ToString("N")));

        var currentHead = await register.GetHead(objectId);
        if (revoked)
        {
            var revoke = SignEvent(new VdoHistoryEvent(
                VdoConstants.EventVersion,
                currentHead.Sequence + 1,
                "revoke",
                objectId,
                Base64Url.Encode(HashBindings.ComputeObjectHash(objectValue)),
                currentHead.EventHash,
                issuer.Public,
                null,
                CreatedAt.AddSeconds(3),
                new EventReason("synthetic_revoked", null),
                Base64Url.Encode(new byte[32]),
                [Placeholder(issuer.Public)]), issuer, signer);
            _ = await register.Revoke(new RevokeCommand(revoke, currentHead.EventHash, "p06-revoke-" + objectId.ToString("N")));
        }
        else
        {
            var transfer = SignEvent(new VdoHistoryEvent(
                VdoConstants.EventVersion,
                currentHead.Sequence + 1,
                "transfer",
                objectId,
                Base64Url.Encode(HashBindings.ComputeObjectHash(objectValue)),
                currentHead.EventHash,
                owner.Public,
                recipient.Public,
                CreatedAt.AddSeconds(2),
                null,
                Base64Url.Encode(new byte[32]),
                [Placeholder(owner.Public)]), owner, signer);
            _ = await register.Transfer(new TransferCommand(transfer, currentHead.EventHash, "p06-transfer-" + objectId.ToString("N")));
        }

        currentHead = await register.GetHead(objectId);
        var history = await register.GetHistory(objectId, -1, 100);
        var receipt = await register.GetReceipt(objectId, currentHead.EventHash);
        var unsignedProof = new VdoProof(
            VdoConstants.ProofFormat,
            proofId,
            ExportedAt,
            objectValue,
            history.Events,
            new VdoHead(currentHead.Sequence, currentHead.EventHash, currentHead.State, currentHead.Owner),
            [receipt],
            exporter.Public,
            Base64Url.Encode(new byte[32]),
            Placeholder(exporter.Public));
        var proofWithHash = unsignedProof with { ProofHash = Base64Url.Encode(HashBindings.ComputeProofHash(unsignedProof)) };
        var proof = proofWithHash with { ProofSignature = signer.SignProof(proofWithHash, exporter.PrivateKey) };
        var archive = new VdoTrustArchive(1,
        [
            Trusted(issuer.Public, VdoTrustRoles.Issuer),
            Trusted(owner.Public, VdoTrustRoles.Owner),
            Trusted(registerKey.Public, VdoTrustRoles.Register),
            Trusted(exporter.Public, VdoTrustRoles.Exporter),
        ]);
        var verification = VdoProofCrypto.Verify(proof, archive);
        Assert.True(verification.IsValid, verification.Message);

        VdoProof CreateInvalidReceiptProof()
        {
            var invalidDetails = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["register_sequence"] = receipt.Details.GetProperty("register_sequence").GetInt64(),
                ["test_only"] = false,
            });
            var unsignedReceipt = receipt with
            {
                Details = invalidDetails,
                ReceiptHash = Base64Url.Encode(new byte[32]),
                ReceiptSignature = Placeholder(registerKey.Public),
            };
            var receiptWithHash = unsignedReceipt with
            {
                ReceiptHash = Base64Url.Encode(HashBindings.ComputeReceiptHash(unsignedReceipt)),
            };
            var signedReceipt = receiptWithHash with
            {
                ReceiptSignature = signer.SignReceipt(receiptWithHash, registerKey.Public, registerKey.PrivateKey),
            };
            var invalidUnsignedProof = proof with
            {
                Receipts = [signedReceipt],
                ProofHash = Base64Url.Encode(new byte[32]),
                ProofSignature = Placeholder(exporter.Public),
            };
            var invalidWithHash = invalidUnsignedProof with
            {
                ProofHash = Base64Url.Encode(HashBindings.ComputeProofHash(invalidUnsignedProof)),
            };
            var invalidProof = invalidWithHash with
            {
                ProofSignature = signer.SignProof(invalidWithHash, exporter.PrivateKey),
            };
            Assert.True(VdoProofCrypto.Verify(invalidProof, archive).IsValid);
            return invalidProof;
        }

        async Task RevokeAfterExport()
        {
            var revoke = SignEvent(new VdoHistoryEvent(
                VdoConstants.EventVersion,
                currentHead.Sequence + 1,
                "revoke",
                objectId,
                Base64Url.Encode(HashBindings.ComputeObjectHash(objectValue)),
                currentHead.EventHash,
                issuer.Public,
                null,
                CreatedAt.AddSeconds(4),
                new EventReason("synthetic_after_export", null),
                Base64Url.Encode(new byte[32]),
                [Placeholder(issuer.Public)]), issuer, signer);
            _ = await register.Revoke(new RevokeCommand(revoke, currentHead.EventHash, "p06-after-export-" + objectId.ToString("N")));
            Assert.Equal("revoked", (await register.GetHead(objectId)).State);
        }

        return new OfflineScenario(proof, archive, CreateInvalidReceiptProof, revoked ? null : RevokeAfterExport);
    }

    private static VdoObject CreateObject(
        Guid objectId,
        SyntheticKey issuer,
        SyntheticKey owner,
        byte[]? payload,
        VdoSigner signer)
    {
        PayloadReference? payloadReference = null;
        if (payload is not null)
        {
            payloadReference = new PayloadReference(
                "application/octet-stream",
                new Digest(VdoConstants.HashAlgorithm, Base64Url.Encode(SHA256.HashData(payload))),
                payload.LongLength);
        }

        var unsigned = new VdoObject(
            VdoConstants.ObjectFormat,
            objectId,
            issuer.Public,
            owner.Public,
            CreatedAt,
            JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["course"] = "P06-OFFLINE",
                ["synthetic"] = true,
            }),
            payloadReference,
            new RegisterReference("memory", Network, MemoryRegister.ProtocolVersion),
            VdoConstants.HashAlgorithm,
            Placeholder(issuer.Public));
        return unsigned with { IssuerSignature = signer.SignObject(unsigned, issuer.PrivateKey) };
    }

    private static VdoHistoryEvent SignEvent(VdoHistoryEvent unsigned, SyntheticKey actor, VdoSigner signer)
    {
        var withHash = unsigned with { EventHash = Base64Url.Encode(HashBindings.ComputeEventHash(unsigned)) };
        return withHash with { Signatures = [signer.SignEvent(withHash, actor.PrivateKey)] };
    }

    private static Signature Placeholder(KeyReference key) => new(key.Suite, key.KeyId, Base64Url.Encode(new byte[64]));

    private static VdoTrustedKey Trusted(KeyReference key, string role) => new(
        key.KeyId,
        key.Suite,
        key.PublicKey,
        role,
        Network,
        VdoTime.Parse("2020-01-01T00:00:00.000Z"),
        VdoTime.Parse("2030-01-01T00:00:00.000Z"),
        null);

    private static SyntheticKey CreateKey(string label, bool hybrid = false)
    {
        var seed = SHA256.HashData(Encoding.ASCII.GetBytes("SYNTHETIC-TEST-ONLY:p06:ed25519:" + label));
        var privateParameters = new Ed25519PrivateKeyParameters(seed);
        var publicKey = privateParameters.GeneratePublicKey().GetEncoded();
        var reference = VdoSignatureSuiteRegistry.Default.Get(VdoConstants.Ed25519).CreateKeyReference(publicKey);
        if (!hybrid)
        {
            return new SyntheticKey(seed, reference);
        }

        var mlDsa = new BouncyCastleMLDsaProvider().GenerateKey(Vdo.Crypto.MLDsaParameterSet.MLDsa44);
        return new SyntheticKey(
            HybridSignatureProfile.CombinePrivateKeys(seed, mlDsa.PrivateKey),
            HybridSignatureProfile.CreateKeyReference(publicKey, mlDsa.PublicKey));
    }

    private static byte[] Tamper(byte[] input, Action<JsonObject> change)
    {
        var root = JsonNode.Parse(input)!.AsObject();
        change(root);
        return NormalizeLf(JsonSerializer.SerializeToUtf8Bytes(root, IndentedJson));
    }

    private static byte[] NormalizeLf(byte[] utf8Json) =>
        Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(utf8Json).Replace("\r\n", "\n", StringComparison.Ordinal));

    private sealed record SyntheticKey(byte[] PrivateKey, KeyReference Public);

    private sealed class CryptoRegisterSignatures(SyntheticKey registerKey) : ISignatureVerifier, IReceiptSigner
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

    private sealed class FixedTimeProvider(DateTimeOffset value) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => value;
    }
}

internal sealed record OfflineScenario(
    VdoProof Proof,
    VdoTrustArchive Archive,
    Func<VdoProof> CreateInvalidReceiptProof,
    Func<Task>? RevokeAfterExportAsync);
