// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Org.BouncyCastle.Crypto.Parameters;
using ScooterCoinSim;
using Vdo.Core;
using Vdo.Crypto;
using Vdo.Register.Abstractions;
using Vdo.Register.ScooterCoin;

namespace Vdo.Cli.Tests;

internal static class ScooterCoinVectorGenerator
{
    internal const string ObjectId = "abababab-abab-4bab-8bab-abababababab";
    private const string ProofId = "acacacac-acac-4cac-8cac-acacacacacac";
    private const string Network = ScooterCoinChainOptions.SimnetChainId;
    private static readonly DateTimeOffset CreatedAt = VdoTime.Parse("2026-04-05T10:15:30.123Z");
    private static readonly DateTimeOffset ExportedAt = VdoTime.Parse("2026-04-05T10:20:30.123Z");
    private static readonly JsonSerializerOptions IndentedJson = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    internal static async Task<IReadOnlyDictionary<string, byte[]>> GenerateAsync()
    {
        var scenario = await CreateScenarioAsync();
        var validBytes = NormalizeLf(VdoJson.SerializeProof(scenario.Proof, indented: true));
        var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["scootercoin.vdo-proof.json"] = validBytes,
            ["legacy-head-only.vdo-proof.json"] = Serialize(scenario, proof => proof with { Receipts = [proof.Receipts[^1]] }),
            ["missing-middle-receipt-resigned.vdo-proof.json"] = Serialize(scenario, proof =>
                proof with { Receipts = [proof.Receipts[0], proof.Receipts[2]] }),
            ["reordered-receipts-resigned.vdo-proof.json"] = Serialize(scenario, proof =>
                proof with { Receipts = [proof.Receipts[0], proof.Receipts[2], proof.Receipts[1]] }),
            ["duplicate-receipt-resigned.vdo-proof.json"] = Serialize(scenario, proof =>
                proof with { Receipts = [.. proof.Receipts, proof.Receipts[^1]] }),
            ["foreign-object-receipt-resigned.vdo-proof.json"] = Serialize(scenario, proof =>
                ChangeMiddleReceipt(scenario, proof, receipt => receipt with { ObjectId = Guid.Parse("bcbcbcbc-bcbc-4cbc-8cbc-bcbcbcbcbcbc") })),
            ["anchor.vdo-proof.json"] = Serialize(scenario, _ => AddAnchor(scenario)),
            ["trust-archive.json"] = NormalizeLf(VdoTrustArchiveJson.Serialize(scenario.Archive, indented: true)),
            ["without-inclusion.vdo-proof.json"] = Serialize(scenario, proof => ChangeReceipts(scenario, proof, receipt =>
            {
                var details = Details(receipt);
                details["block_header"] = null;
                details["block_hash"] = null;
                details["block_height"] = null;
                details["merkle_branch"] = null;
                details["merkle_index"] = null;
                return receipt with { Details = Element(details) };
            })),
            ["invalid-commitment-resigned.vdo-proof.json"] = Serialize(scenario, proof => ChangeHeadReceipt(scenario, proof, receipt =>
            {
                var transaction = Transaction.FromCanonicalBytes(RawTransaction(receipt));
                var output = transaction.Outputs[0];
                var changedScript = output.Script.Replace(
                    receipt.EventHash,
                    Base64Url.Encode(new byte[32]),
                    StringComparison.Ordinal);
                var outputs = transaction.Outputs.ToArray();
                outputs[0] = TransactionOutput.PayToSyntheticKey(output.Value, changedScript);
                var changed = new Transaction(transaction.Inputs, outputs);
                return ChangeTransaction(receipt, changed);
            })),
            ["broken-transfer-lineage-resigned.vdo-proof.json"] = Serialize(scenario, proof => ChangeHeadReceipt(scenario, proof, receipt =>
            {
                var transaction = Transaction.FromCanonicalBytes(RawTransaction(receipt));
                var changed = new Transaction([transaction.Inputs[1]], transaction.Outputs);
                return ChangeTransaction(receipt, changed, updateInclusion: true);
            })),
            ["wrong-event-linkage-resigned.vdo-proof.json"] = Serialize(scenario, proof =>
                ChangeHeadReceipt(scenario, proof, receipt => receipt with { EventHash = proof.History[0].EventHash })),
            ["broken-inclusion-resigned.vdo-proof.json"] = Serialize(scenario, proof => ChangeHeadReceipt(scenario, proof, receipt =>
            {
                var details = Details(receipt);
                details["merkle_index"] = 1;
                return receipt with { Details = Element(details) };
            })),
            ["invalid-header-resigned.vdo-proof.json"] = Serialize(scenario, proof => ChangeHeadReceipt(scenario, proof, receipt =>
            {
                var details = Details(receipt);
                details["block_header"]!["time"] = details["block_header"]!["time"]!.GetValue<long>() + 1;
                return receipt with { Details = Element(details) };
            })),
            ["invalid-depth-resigned.vdo-proof.json"] = Serialize(scenario, proof => ChangeHeadReceipt(scenario, proof, receipt =>
            {
                var details = Details(receipt);
                details["confirmation_depth"] = 0;
                return receipt with { Details = Element(details) };
            })),
            ["malformed-receipt-resigned.vdo-proof.json"] = Serialize(scenario, proof => ChangeHeadReceipt(scenario, proof, receipt =>
            {
                var details = Details(receipt);
                details.Remove("raw_transaction");
                return receipt with { Details = Element(details) };
            })),
            ["future-profile.vdo-proof.json"] = Tamper(validBytes, root =>
                root["receipts"]![1]!["protocol_version"] = "vdo-scootercoin-transfer-v2"),
        };
        return files;
    }

    internal static async Task<(byte[] Proof, byte[] Trust)> CreateInvalidMerkleProofAsync(int branchLength, int transactionIndex)
    {
        var scenario = await CreateScenarioAsync();
        var proof = Serialize(scenario, value => ChangeHeadReceipt(scenario, value, receipt =>
        {
            var details = Details(receipt);
            var zero = new string('0', 64);
            var branch = new JsonArray(Enumerable.Repeat(zero, branchLength).Select(item => (JsonNode?)item).ToArray());
            var current = details["txid"]!.GetValue<string>();
            var index = transactionIndex;
            foreach (var sibling in Enumerable.Repeat(zero, branchLength))
            {
                var joined = Convert.FromHexString(index % 2 == 0 ? current + sibling : sibling + current);
                current = Convert.ToHexString(SHA256.HashData(SHA256.HashData(joined))).ToLowerInvariant();
                index /= 2;
            }

            details["merkle_branch"] = branch;
            details["merkle_index"] = transactionIndex;
            var oldHeader = receipt.Details.GetProperty("block_header");
            var header = new BlockHeader(
                oldHeader.GetProperty("version").GetInt32(),
                oldHeader.GetProperty("previous_block_hash").GetString()!,
                current,
                oldHeader.GetProperty("time").GetInt64(),
                oldHeader.GetProperty("height").GetInt64());
            details["block_header"] = new JsonObject
            {
                ["version"] = header.Version,
                ["previous_block_hash"] = header.PreviousBlockHash,
                ["merkle_root"] = header.MerkleRoot,
                ["time"] = header.Time,
                ["height"] = header.Height,
            };
            details["block_hash"] = header.Hash;
            return receipt with { Details = Element(details) };
        }));
        return (proof, NormalizeLf(VdoTrustArchiveJson.Serialize(scenario.Archive, indented: true)));
    }

    private static async Task<ScooterCoinScenario> CreateScenarioAsync()
    {
        var issuer = CreateKey("issuer");
        var ownerA = CreateKey("owner-a");
        var ownerB = CreateKey("owner-b");
        var ownerC = CreateKey("owner-c");
        var registerKey = CreateKey("register");
        var exporter = CreateKey("exporter");
        var signer = new VdoSigner();
        var signatures = new CryptoRegisterSignatures(registerKey);
        var simulatedChain = new SimulatedChain(Network);
        var chain = new SimulatedScooterCoinChain(simulatedChain, produceBlockOnSubmit: true, initialBlockTime: 100);
        var options = new ScooterCoinChainOptions
        {
            InitialFundingOutPoint = new ChainOutPoint(simulatedChain.GetActiveBlocks()[0].Transactions[0].TxId, 0),
            RequiredConfirmationDepth = 1,
            FundingScript = "simkey:vdo-p06d-synthetic-funding",
        };
        using var register = new ScooterCoinRegister(
            chain,
            signatures,
            signatures,
            options,
            new FixedTimeProvider(CreatedAt.AddMinutes(2)));
        var objectId = Guid.Parse(ObjectId);
        var unsignedObject = new VdoObject(
            VdoConstants.ObjectFormat,
            objectId,
            issuer.Public,
            ownerA.Public,
            CreatedAt,
            JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["course"] = "P06D-SCOOTERCOIN-OFFLINE",
                ["synthetic"] = true,
            }),
            null,
            new RegisterReference("scootercoin", Network, ScooterCoinRegister.ProtocolVersion),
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
        var issueResult = await register.Issue(new IssueCommand(objectValue, issue, "p06d-vector-issue"));
        Assert.Equal(FinalityStatus.Final, issueResult.Status);

        var head = await register.GetHead(objectId);
        var transfer = SignEvent(new VdoHistoryEvent(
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
        var transferResult = await register.Transfer(new TransferCommand(transfer, head.EventHash, "p06d-vector-transfer"));
        Assert.Equal(FinalityStatus.Final, transferResult.Status);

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
        var secondTransferResult = await register.Transfer(new TransferCommand(secondTransfer, head.EventHash, "p06d-vector-transfer-2"));
        Assert.Equal(FinalityStatus.Final, secondTransferResult.Status);

        head = await register.GetHead(objectId);
        var history = await register.GetHistory(objectId, -1, ScooterCoinRegister.MaxPageSize);
        var receipts = new List<VdoReceipt>(history.Events.Count);
        foreach (var historyEvent in history.Events)
        {
            receipts.Add(await register.GetReceipt(objectId, historyEvent.EventHash));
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
        var proof = ResignProof(unsignedProof, exporter);
        var archive = new VdoTrustArchive(1,
        [
            Trusted(issuer.Public, VdoTrustRoles.Issuer),
            Trusted(ownerA.Public, VdoTrustRoles.Owner),
            Trusted(ownerB.Public, VdoTrustRoles.Owner),
            Trusted(ownerC.Public, VdoTrustRoles.Owner),
            Trusted(registerKey.Public, VdoTrustRoles.Register),
            Trusted(exporter.Public, VdoTrustRoles.Exporter),
        ]);
        var verification = VdoProofCrypto.Verify(proof, archive);
        Assert.True(verification.IsValid, verification.Message);
        Assert.True(ScooterCoinReceiptVerifier.VerifyTransferHistory(objectValue, history.Events, receipts, signatures));
        return new ScooterCoinScenario(proof, archive, registerKey, exporter);
    }

    private static byte[] Serialize(ScooterCoinScenario scenario, Func<VdoProof, VdoProof> change)
    {
        var proof = ResignProof(change(scenario.Proof), scenario.Exporter);
        var linkageIsIntentionallyBroken = proof.Receipts.Any(receipt =>
            receipt.ObjectId != proof.Object.ObjectId ||
            receipt.EventHash != proof.History.Single(item => item.Sequence == receipt.Sequence).EventHash);
        if (!linkageIsIntentionallyBroken)
        {
            var verification = VdoProofCrypto.Verify(proof, scenario.Archive);
            Assert.True(verification.IsValid, verification.Message);
        }

        var root = JsonNode.Parse(VdoJson.SerializeProof(scenario.Proof, indented: true))!.AsObject();
        root["receipts"] = new JsonArray(proof.Receipts
            .Select(receipt => JsonNode.Parse(VdoJson.SerializeReceipt(receipt)))
            .ToArray());
        root["proof_hash"] = proof.ProofHash;
        root["proof_signature"] = new JsonObject
        {
            ["suite"] = proof.ProofSignature.Suite,
            ["key_id"] = proof.ProofSignature.KeyId,
            ["value"] = proof.ProofSignature.Value,
        };
        return NormalizeLf(JsonSerializer.SerializeToUtf8Bytes(root, IndentedJson));
    }

    private static VdoProof AddAnchor(ScooterCoinScenario scenario)
    {
        var proof = scenario.Proof;
        var source = proof.Receipts[^1];
        var sourceTransaction = Transaction.FromCanonicalBytes(RawTransaction(source));
        var payload = Encoding.ASCII.GetBytes("vdo-scootercoin-anchor-v1\0")
            .Concat(Base64Url.DecodeHash(source.EventHash))
            .ToArray();
        var transaction = new Transaction(
            sourceTransaction.Inputs,
            [
                TransactionOutput.PayToSyntheticKey(1, "simkey:vdo-p06d-anchor-funding"),
                TransactionOutput.CreateDataCarrier(payload),
            ]);
        var details = Details(source);
        details["output_index"] = 1;
        var changed = source with
        {
            ProtocolVersion = "vdo-scootercoin-anchor-v1",
            Role = "anchor",
            Details = Element(details),
        };
        var anchor = ResignReceipt(ChangeTransaction(changed, transaction, updateInclusion: true), scenario.RegisterKey);
        return proof with { Receipts = [.. proof.Receipts, anchor] };
    }

    private static VdoProof ChangeMiddleReceipt(
        ScooterCoinScenario scenario,
        VdoProof proof,
        Func<VdoReceipt, VdoReceipt> change)
    {
        var receipts = proof.Receipts.ToArray();
        receipts[1] = ResignReceipt(change(receipts[1]), scenario.RegisterKey);
        return proof with { Receipts = receipts };
    }

    private static VdoProof ChangeHeadReceipt(
        ScooterCoinScenario scenario,
        VdoProof proof,
        Func<VdoReceipt, VdoReceipt> change)
    {
        var receipts = proof.Receipts.ToArray();
        receipts[^1] = ResignReceipt(change(receipts[^1]), scenario.RegisterKey);
        return proof with { Receipts = receipts };
    }

    private static VdoProof ChangeReceipts(
        ScooterCoinScenario scenario,
        VdoProof proof,
        Func<VdoReceipt, VdoReceipt> change) =>
        proof with { Receipts = proof.Receipts.Select(receipt => ResignReceipt(change(receipt), scenario.RegisterKey)).ToArray() };

    private static VdoReceipt ChangeTransaction(VdoReceipt receipt, Transaction transaction, bool updateInclusion = false)
    {
        var details = Details(receipt);
        details["raw_transaction"] = Base64Url.Encode(transaction.ToCanonicalBytes());
        details["txid"] = transaction.TxId;
        if (updateInclusion)
        {
            var oldHeader = receipt.Details.GetProperty("block_header");
            var header = new BlockHeader(
                oldHeader.GetProperty("version").GetInt32(),
                oldHeader.GetProperty("previous_block_hash").GetString()!,
                transaction.TxId,
                oldHeader.GetProperty("time").GetInt64(),
                oldHeader.GetProperty("height").GetInt64());
            details["block_header"] = new JsonObject
            {
                ["version"] = header.Version,
                ["previous_block_hash"] = header.PreviousBlockHash,
                ["merkle_root"] = header.MerkleRoot,
                ["time"] = header.Time,
                ["height"] = header.Height,
            };
            details["block_hash"] = header.Hash;
        }

        return receipt with { Details = Element(details) };
    }

    private static byte[] RawTransaction(VdoReceipt receipt) =>
        Base64Url.Decode(receipt.Details.GetProperty("raw_transaction").GetString()!);

    private static JsonObject Details(VdoReceipt receipt) => JsonNode.Parse(receipt.Details.GetRawText())!.AsObject();

    private static JsonElement Element(JsonObject value) => JsonSerializer.SerializeToElement(value);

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

    private static VdoProof ResignProof(VdoProof proof, SyntheticKey exporter)
    {
        var signer = new VdoSigner();
        var unsigned = proof with
        {
            ProofHash = Base64Url.Encode(new byte[32]),
            ProofSignature = Placeholder(exporter.Public),
        };
        var withHash = unsigned with { ProofHash = Base64Url.Encode(HashBindings.ComputeProofHash(unsigned)) };
        return withHash with { ProofSignature = signer.SignProof(withHash, exporter.PrivateKey) };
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

    private static SyntheticKey CreateKey(string label)
    {
        var seed = SHA256.HashData(Encoding.ASCII.GetBytes("SYNTHETIC-TEST-ONLY:p06d:scootercoin:ed25519:" + label));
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

    private static byte[] NormalizeLf(byte[] utf8Json) =>
        Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(utf8Json).Replace("\r\n", "\n", StringComparison.Ordinal));

    private sealed record SyntheticKey(byte[] PrivateKey, KeyReference Public);

    private sealed record ScooterCoinScenario(
        VdoProof Proof,
        VdoTrustArchive Archive,
        SyntheticKey RegisterKey,
        SyntheticKey Exporter);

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
