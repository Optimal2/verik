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
using Vdo.Register.PostgreSql;
using Vdo.Register.PostgreSql.Tests;
using Vdo.Register.ScooterCoin;
using ScooterCoinSim;

namespace Vdo.Cli.Tests;

internal static class PostgreSqlVectorGenerator
{
    internal const string Network = "12121212-1212-4121-8121-121212121212";
    internal const string ObjectId = "34343434-3434-4343-8343-343434343434";
    private const string ProofId = "56565656-5656-4565-8565-565656565656";
    private static readonly DateTimeOffset CreatedAt = VdoTime.Parse("2026-03-04T10:15:30.123Z");
    private static readonly DateTimeOffset ExportedAt = VdoTime.Parse("2026-03-04T10:20:30.123Z");
    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    internal static async Task<IReadOnlyDictionary<string, byte[]>> GenerateAsync()
    {
        var cluster = new PostgreSqlClusterFixture();
        await cluster.InitializeAsync();
        try
        {
            await using var database = await PostgreSqlTestDatabase.CreateAsync(cluster);
            var scenario = await CreateScenarioAsync(database);
            var validBytes = NormalizeLf(VdoJson.SerializeProof(scenario.Proof, indented: true));
            var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["postgresql.vdo-proof.json"] = validBytes,
                ["trust-archive.json"] = NormalizeLf(VdoTrustArchiveJson.Serialize(scenario.Archive, indented: true)),
                ["tampered-track.vdo-proof.json"] = Tamper(validBytes, root =>
                    root["receipts"]![0]!["track"] = "foreign-sql"),
                ["tampered-network.vdo-proof.json"] = Tamper(validBytes, root =>
                    root["receipts"]![0]!["network"] = "abababab-abab-4bab-8bab-abababababab"),
                ["tampered-protocol-version.vdo-proof.json"] = Tamper(validBytes, root =>
                    root["receipts"]![0]!["protocol_version"] = "vdo-sql-register-v2"),
                ["tampered-object-id.vdo-proof.json"] = Tamper(validBytes, root =>
                    root["receipts"]![0]!["object_id"] = "cdcdcdcd-cdcd-4dcd-8dcd-cdcdcdcdcdcd"),
                ["tampered-event-hash.vdo-proof.json"] = Tamper(validBytes, root =>
                    root["receipts"]![0]!["event_hash"] = Base64Url.Encode(new byte[32])),
                ["tampered-sequence.vdo-proof.json"] = Tamper(validBytes, root =>
                    root["receipts"]![0]!["sequence"] = 99),
                ["tampered-role.vdo-proof.json"] = Tamper(validBytes, root =>
                    root["receipts"]![0]!["role"] = "anchor"),
                ["tampered-status.vdo-proof.json"] = Tamper(validBytes, root =>
                    root["receipts"]![0]!["status"] = "pending"),
                ["tampered-observed-at.vdo-proof.json"] = Tamper(validBytes, root =>
                    root["receipts"]![0]!["observed_at"] = "2026-03-04T10:16:31.123Z"),
                ["tampered-details.vdo-proof.json"] = Tamper(validBytes, root =>
                    root["receipts"]![0]!["details"]!["isolation"] = "read committed"),
                ["tampered-receipt-hash.vdo-proof.json"] = Tamper(validBytes, root =>
                    root["receipts"]![0]!["receipt_hash"] = Base64Url.Encode(new byte[32])),
                ["tampered-receipt-signature.vdo-proof.json"] = Tamper(validBytes, root =>
                    root["receipts"]![0]!["receipt_signature"]!["value"] = Base64Url.Encode(new byte[64])),
                ["incomplete-receipt.vdo-proof.json"] = Tamper(validBytes, root =>
                    root["receipts"]![0]!.AsObject().Remove("details")),
                ["invalid-details-resigned.vdo-proof.json"] = NormalizeLf(VdoJson.SerializeProof(
                    ResignProof(ChangeHeadReceipt(scenario, receipt => receipt with
                    {
                        Details = JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["isolation"] = "read committed" }),
                    }), scenario), indented: true)),
                ["foreign-track.vdo-proof.json"] = NormalizeLf(VdoJson.SerializeProof(
                    AddForeignAnchor(scenario), indented: true)),
            };
            return files;
        }
        finally
        {
            await cluster.DisposeAsync();
        }
    }

    internal static async Task<IReadOnlyDictionary<string, byte[]>> GenerateAnchoredAsync()
    {
        var cluster = new PostgreSqlClusterFixture();
        await cluster.InitializeAsync();
        try
        {
            await using var database = await PostgreSqlTestDatabase.CreateAsync(cluster);
            var scenario = await CreateScenarioAsync(database, anchored: true);
            var validBytes = NormalizeLf(VdoJson.SerializeProof(scenario.Proof, indented: true));
            return new SortedDictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["postgresql-anchored.vdo-proof.json"] = validBytes,
                ["trust-archive.json"] = NormalizeLf(VdoTrustArchiveJson.Serialize(scenario.Archive, indented: true)),
                ["tampered-batch-branch-resigned.vdo-proof.json"] = SerializeAnchorChange(scenario, details =>
                    details["batch_merkle_branch"]![0] = Base64Url.Encode(new byte[32])),
                ["tampered-batch-root-resigned.vdo-proof.json"] = SerializeAnchorChange(scenario, details =>
                    details["batch_root"] = Base64Url.Encode(new byte[32])),
                ["tampered-batch-txid-resigned.vdo-proof.json"] = SerializeAnchorChange(scenario, details =>
                    details["txid"] = new string('0', 64)),
            };
        }
        finally
        {
            await cluster.DisposeAsync();
        }
    }

    private static byte[] SerializeAnchorChange(PostgreSqlScenario scenario, Action<JsonObject> change)
    {
        var receipt = scenario.Proof.Receipts.Single(item =>
            item.ProtocolVersion == ScooterCoinBatchAnchor.PostgreSqlReceiptProtocol && item.Sequence == 3);
        var details = Details(receipt);
        change(details);
        var signed = ResignReceipt(receipt with { Details = Element(details) }, scenario.AnchorKey!);
        var receipts = scenario.Proof.Receipts.Select(item => ReferenceEquals(item, receipt) ? signed : item).ToArray();
        return NormalizeLf(VdoJson.SerializeProof(
            ResignProof(scenario.Proof with { Receipts = receipts }, scenario), indented: true));
    }

    private static async Task<PostgreSqlScenario> CreateScenarioAsync(PostgreSqlTestDatabase database, bool anchored = false)
    {
        var issuer = CreateKey("issuer");
        var ownerA = CreateKey("owner-a");
        var ownerB = CreateKey("owner-b");
        var ownerC = CreateKey("owner-c");
        var registerKey = CreateKey("register");
        var exporter = CreateKey("exporter");
        var signer = new VdoSigner();
        var signatures = new CryptoRegisterSignatures(registerKey);
        var register = new PostgreSqlRegister(
            database.ApplicationConnectionString,
            Network,
            signatures,
            signatures,
            timeProvider: new FixedTimeProvider(CreatedAt.AddMinutes(2)));
        var objectId = Guid.Parse(ObjectId);
        var unsignedObject = new VdoObject(
            VdoConstants.ObjectFormat,
            objectId,
            issuer.Public,
            ownerA.Public,
            CreatedAt,
            JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["course"] = "P06B-POSTGRESQL-OFFLINE",
                ["synthetic"] = true,
            }),
            null,
            new RegisterReference("postgresql", Network, PostgreSqlRegister.ProtocolVersion),
            VdoConstants.HashAlgorithm,
            Placeholder(issuer.Public));
        var objectValue = unsignedObject with { IssuerSignature = signer.SignObject(unsignedObject, issuer.PrivateKey) };
        var issue = SignEvent(new VdoHistoryEvent(
            VdoConstants.EventVersion,
            0,
            "issue",
            objectId,
            Base64Url.Encode(HashBindings.ComputeObjectHash(objectValue)),
            null,
            issuer.Public,
            ownerA.Public,
            CreatedAt.AddSeconds(1),
            null,
            Base64Url.Encode(new byte[32]),
            [Placeholder(issuer.Public)]), issuer, signer);
        _ = await register.Issue(new IssueCommand(objectValue, issue, "p06b-vector-issue"));

        var head = await register.GetHead(objectId);
        var firstTransfer = SignEvent(new VdoHistoryEvent(
            VdoConstants.EventVersion,
            head.Sequence + 1,
            "transfer",
            objectId,
            Base64Url.Encode(HashBindings.ComputeObjectHash(objectValue)),
            head.EventHash,
            ownerA.Public,
            ownerB.Public,
            CreatedAt.AddSeconds(2),
            null,
            Base64Url.Encode(new byte[32]),
            [Placeholder(ownerA.Public)]), ownerA, signer);
        _ = await register.Transfer(new TransferCommand(firstTransfer, head.EventHash, "p06b-vector-transfer-b"));

        head = await register.GetHead(objectId);
        var secondTransfer = SignEvent(new VdoHistoryEvent(
            VdoConstants.EventVersion,
            head.Sequence + 1,
            "transfer",
            objectId,
            Base64Url.Encode(HashBindings.ComputeObjectHash(objectValue)),
            head.EventHash,
            ownerB.Public,
            ownerC.Public,
            CreatedAt.AddSeconds(3),
            null,
            Base64Url.Encode(new byte[32]),
            [Placeholder(ownerB.Public)]), ownerB, signer);
        _ = await register.Transfer(new TransferCommand(secondTransfer, head.EventHash, "p06b-vector-transfer-c"));

        head = await register.GetHead(objectId);
        var revoke = SignEvent(new VdoHistoryEvent(
            VdoConstants.EventVersion,
            head.Sequence + 1,
            "revoke",
            objectId,
            Base64Url.Encode(HashBindings.ComputeObjectHash(objectValue)),
            head.EventHash,
            issuer.Public,
            null,
            CreatedAt.AddSeconds(4),
            new EventReason("synthetic_vector_revoked", null),
            Base64Url.Encode(new byte[32]),
            [Placeholder(issuer.Public)]), issuer, signer);
        _ = await register.Revoke(new RevokeCommand(revoke, head.EventHash, "p06b-vector-revoke"));

        head = await register.GetHead(objectId);
        var history = await register.GetHistory(objectId, -1, PostgreSqlRegister.MaxPageSize);
        var receipts = new List<VdoReceipt>(history.Events.Count);
        foreach (var historyEvent in history.Events)
        {
            receipts.Add(await register.GetReceipt(objectId, historyEvent.EventHash));
        }

        SyntheticKey? anchorKey = null;
        if (anchored)
        {
            anchorKey = CreateKey("postgresql-scootercoin-anchor");
            var simulated = new SimulatedChain(ScooterCoinChainOptions.SimnetChainId);
            var chain = new SimulatedScooterCoinChain(simulated, produceBlockOnSubmit: true, initialBlockTime: 500);
            var funding = simulated.GetUnspentOutputs().Single().OutPoint;
            var anchorer = new PostgreSqlScooterCoinAnchorer(
                database.ApplicationConnectionString,
                Network,
                chain,
                new CryptoRegisterSignatures(anchorKey),
                new ScooterCoinChainOptions
                {
                    InitialFundingOutPoint = new ChainOutPoint(funding.TransactionId, funding.OutputIndex),
                    RequiredConfirmationDepth = 1,
                    FundingScript = "simkey:vdo-p16-synthetic-funding",
                },
                timeProvider: new FixedTimeProvider(CreatedAt.AddMinutes(3)));
            Assert.Equal(FinalityStatus.Final, (await anchorer.RunOnceAsync()).State);
            receipts.AddRange(await anchorer.GetFinalReceiptsAsync(objectId));
        }

        var unsignedProof = new VdoProof(
            VdoConstants.ProofFormat,
            Guid.Parse(ProofId),
            ExportedAt,
            objectValue,
            history.Events,
            new VdoHead(head.Sequence, head.EventHash, head.State, head.Owner),
            receipts,
            exporter.Public,
            Base64Url.Encode(new byte[32]),
            Placeholder(exporter.Public));
        var proofWithHash = unsignedProof with { ProofHash = Base64Url.Encode(HashBindings.ComputeProofHash(unsignedProof)) };
        var proof = proofWithHash with { ProofSignature = signer.SignProof(proofWithHash, exporter.PrivateKey) };
        var trustedKeys = new List<VdoTrustedKey>
        {
            Trusted(issuer.Public, VdoTrustRoles.Issuer),
            Trusted(ownerA.Public, VdoTrustRoles.Owner),
            Trusted(ownerB.Public, VdoTrustRoles.Owner),
            Trusted(ownerC.Public, VdoTrustRoles.Owner),
            Trusted(registerKey.Public, VdoTrustRoles.Register),
            Trusted(exporter.Public, VdoTrustRoles.Exporter),
        };
        if (anchorKey is not null)
        {
            trustedKeys.Add(Trusted(anchorKey.Public, VdoTrustRoles.Register, ScooterCoinChainOptions.SimnetChainId));
        }

        var archive = new VdoTrustArchive(1, trustedKeys);
        var verification = VdoProofCrypto.Verify(proof, archive);
        Assert.True(verification.IsValid, verification.Message);
        return new PostgreSqlScenario(proof, archive, registerKey, exporter, anchorKey);
    }

    private static VdoProof ChangeHeadReceipt(PostgreSqlScenario scenario, Func<VdoReceipt, VdoReceipt> change)
    {
        var changed = change(scenario.Proof.Receipts[^1]);
        var signed = ResignReceipt(changed, scenario.RegisterKey);
        var receipts = scenario.Proof.Receipts.ToArray();
        receipts[^1] = signed;
        return scenario.Proof with { Receipts = receipts };
    }

    private static VdoProof AddForeignAnchor(PostgreSqlScenario scenario)
    {
        var source = scenario.Proof.Receipts[^1];
        var anchor = source with
        {
            Track = "scootercoin",
            ProtocolVersion = "vdo-scootercoin-anchor-v1",
            Role = "anchor",
            Details = JsonSerializer.SerializeToElement(new Dictionary<string, string>()),
        };
        var signed = ResignReceipt(anchor, scenario.RegisterKey);
        return ResignProof(scenario.Proof with { Receipts = [.. scenario.Proof.Receipts, signed] }, scenario);
    }

    private static VdoReceipt ResignReceipt(VdoReceipt receipt, SyntheticKey registerKey)
    {
        var signer = new VdoSigner();
        var unsigned = receipt with
        {
            ReceiptHash = Base64Url.Encode(new byte[32]),
            ReceiptSignature = Placeholder(registerKey.Public),
        };
        var withHash = unsigned with { ReceiptHash = Base64Url.Encode(HashBindings.ComputeReceiptHash(unsigned)) };
        return withHash with { ReceiptSignature = signer.SignReceipt(withHash, registerKey.Public, registerKey.PrivateKey) };
    }

    private static VdoProof ResignProof(VdoProof proof, PostgreSqlScenario scenario)
    {
        var signer = new VdoSigner();
        var unsigned = proof with
        {
            ProofHash = Base64Url.Encode(new byte[32]),
            ProofSignature = Placeholder(scenario.Exporter.Public),
        };
        var withHash = unsigned with { ProofHash = Base64Url.Encode(HashBindings.ComputeProofHash(unsigned)) };
        return withHash with { ProofSignature = signer.SignProof(withHash, scenario.Exporter.PrivateKey) };
    }

    private static VdoHistoryEvent SignEvent(VdoHistoryEvent unsigned, SyntheticKey actor, VdoSigner signer)
    {
        var withHash = unsigned with { EventHash = Base64Url.Encode(HashBindings.ComputeEventHash(unsigned)) };
        return withHash with { Signatures = [signer.SignEvent(withHash, actor.PrivateKey)] };
    }

    private static Signature Placeholder(KeyReference key) => new(key.Suite, key.KeyId, Base64Url.Encode(new byte[64]));

    private static VdoTrustedKey Trusted(KeyReference key, string role, string? network = null) => new(
        key.KeyId,
        key.Suite,
        key.PublicKey,
        role,
        network ?? Network,
        VdoTime.Parse("2020-01-01T00:00:00.000Z"),
        VdoTime.Parse("2030-01-01T00:00:00.000Z"),
        null);

    private static SyntheticKey CreateKey(string label)
    {
        var seed = SHA256.HashData(Encoding.ASCII.GetBytes("SYNTHETIC-TEST-ONLY:p06b:postgresql:ed25519:" + label));
        var privateParameters = new Ed25519PrivateKeyParameters(seed);
        var publicKey = privateParameters.GeneratePublicKey().GetEncoded();
        var reference = VdoSignatureSuiteRegistry.Default.Get(VdoConstants.Ed25519).CreateKeyReference(publicKey);
        return new SyntheticKey(seed, reference);
    }

    private static byte[] Tamper(byte[] input, Action<JsonObject> change)
    {
        var root = JsonNode.Parse(input)!.AsObject();
        change(root);
        return NormalizeLf(JsonSerializer.SerializeToUtf8Bytes(root, IndentedJson));
    }

    private static JsonObject Details(VdoReceipt receipt) => JsonNode.Parse(receipt.Details.GetRawText())!.AsObject();

    private static JsonElement Element(JsonObject value) => JsonSerializer.SerializeToElement(value);

    private static byte[] NormalizeLf(byte[] utf8Json) =>
        Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(utf8Json).Replace("\r\n", "\n", StringComparison.Ordinal));

    private sealed record SyntheticKey(byte[] PrivateKey, KeyReference Public);

    private sealed record PostgreSqlScenario(
        VdoProof Proof,
        VdoTrustArchive Archive,
        SyntheticKey RegisterKey,
        SyntheticKey Exporter,
        SyntheticKey? AnchorKey = null);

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
