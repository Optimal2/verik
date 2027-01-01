// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Hyperledger.Fabric.Protos;
using Org.BouncyCastle.Asn1;
using Org.BouncyCastle.Asn1.Sec;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Asn1.X9;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.X509;
using Vdo.Core;
using Vdo.Crypto;
using Vdo.Register.Abstractions;
using Vdo.Register.Fabric;

namespace Vdo.Cli.Tests;

internal static class FabricVectorGenerator
{
    internal const string ObjectId = "45454545-4545-4454-8545-454545454545";
    private const string ProofId = "46464646-4646-4464-8464-464646464646";
    private const string Channel = "vdo-synthetic-p08b";
    private const string Genesis = "2233445566778899aabbccddeeff00112233445566778899aabbccddeeff0011";
    private const string PackageId = "vdo-fabric-chaincode-v1:ffeeddccbbaa99887766554433221100ffeeddccbbaa99887766554433221100";
    private static readonly DateTimeOffset CreatedAt = VdoTime.Parse("2026-04-05T10:15:30.123Z");
    private static readonly DateTimeOffset ExportedAt = VdoTime.Parse("2026-04-05T10:20:30.123Z");
    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    internal static async Task<IReadOnlyDictionary<string, byte[]>> GenerateAsync()
    {
        var scenario = await CreateScenarioAsync();
        var validBytes = NormalizeLf(VdoJson.SerializeProof(scenario.Proof, indented: true));
        var mspBytes = MspArchiveBytes(scenario);
        var insufficient = CreateInsufficientEndorsementProof(scenario);
        Assert.False(FabricReceiptVerifier.Verify(insufficient.Receipts[0], scenario.MspArchive));
        var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["fabric.vdo-proof.json"] = validBytes,
            ["trust-archive.json"] = NormalizeLf(VdoTrustArchiveJson.Serialize(scenario.Archive, indented: true)),
            ["msp-archive.json"] = mspBytes,
            ["tampered-event.vdo-proof.json"] = Tamper(validBytes, root =>
                root["object"]!["claims"]!["course"] = "P08B-SABOTAGED"),
            ["tampered-receipt.vdo-proof.json"] = NormalizeLf(VdoJson.SerializeProof(
                ChangeReceipt(scenario, receipt => receipt with
                {
                    Details = ChangeDetails(receipt.Details, details => details["block_hash"] = new string('0', 64)),
                }), indented: true)),
            ["wrong-msp-archive.json"] = Tamper(mspBytes, root =>
                root["channel_id"] = "vdo-other-synthetic-channel"),
            ["insufficient-endorsement.vdo-proof.json"] = NormalizeLf(VdoJson.SerializeProof(insufficient, indented: true)),
        };
        return files;
    }

    private static async Task<FabricScenario> CreateScenarioAsync()
    {
        var issuer = CreateKey("issuer");
        var owner = CreateKey("owner");
        var registerKey = CreateKey("register");
        var exporter = CreateKey("exporter");
        var signer = new VdoSigner();
        var signatures = new CryptoRegisterSignatures(registerKey);
        var org1 = new DeterministicFabricIdentity("Org1MSP", "org1");
        var org2 = new DeterministicFabricIdentity("Org2MSP", "org2");
        var options = new FabricRegisterOptions
        {
            ChannelId = Channel,
            GenesisHash = Genesis,
            PackageId = PackageId,
        };
        var gateway = new DeterministicFabricGateway(options, [org1, org2]);
        var register = new FabricRegister(
            gateway,
            signatures,
            signatures,
            options,
            new FixedTimeProvider(CreatedAt.AddMinutes(2)));
        var objectId = Guid.Parse(ObjectId);
        var unsignedObject = new VdoObject(
            VdoConstants.ObjectFormat,
            objectId,
            issuer.Public,
            owner.Public,
            CreatedAt,
            JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["course"] = "P08B-FABRIC-OFFLINE",
                ["synthetic"] = true,
            }),
            null,
            new RegisterReference(FabricRegisterOptions.Track, options.Network, FabricRegisterOptions.ProtocolVersion),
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
            owner.Public,
            CreatedAt.AddSeconds(1),
            null,
            Base64Url.Encode(new byte[32]),
            [Placeholder(issuer.Public)]), issuer, signer);
        var commit = await register.Issue(new IssueCommand(objectValue, issue, "p08b-vector-issue"));
        var unsignedProof = new VdoProof(
            VdoConstants.ProofFormat,
            Guid.Parse(ProofId),
            ExportedAt,
            objectValue,
            [issue],
            new VdoHead(0, issue.EventHash, ObjectState.Active, owner.Public),
            [commit.Receipt],
            exporter.Public,
            Base64Url.Encode(new byte[32]),
            Placeholder(exporter.Public));
        var proof = ResignProof(unsignedProof, exporter, signer);
        var archive = new VdoTrustArchive(1,
        [
            Trusted(issuer.Public, VdoTrustRoles.Issuer, options.Network),
            Trusted(owner.Public, VdoTrustRoles.Owner, options.Network),
            Trusted(registerKey.Public, VdoTrustRoles.Register, options.Network),
            Trusted(exporter.Public, VdoTrustRoles.Exporter, options.Network),
        ]);
        var mspArchive = CreateMspArchive(options, [org1, org2]);
        var verification = VdoProofCrypto.Verify(proof, archive);
        Assert.True(verification.IsValid, verification.Message);
        Assert.True(FabricReceiptVerifier.Verify(commit.Receipt, mspArchive));
        return new FabricScenario(proof, archive, mspArchive, registerKey, exporter, signer, options, org1, org2, issue);
    }

    private static VdoProof CreateInsufficientEndorsementProof(FabricScenario scenario)
    {
        var source = scenario.Proof.Receipts[0];
        var transaction = DeterministicFabricGateway.CreateTransaction(
            scenario.Options,
            source.Details.GetProperty("txid").GetString()!,
            "Issue",
            [scenario.Org1],
            [scenario.Org1, scenario.Org2]);
        return ChangeReceipt(scenario, receipt => receipt with
        {
            Details = ChangeDetails(receipt.Details, details =>
            {
                details["block_hash"] = transaction.BlockHash;
                details["endorsing_organizations"] = new JsonArray(JsonValue.Create(scenario.Org1.MspId));
                details["prepared_transaction"] = Base64Url.Encode(transaction.PreparedTransaction);
                details["block"] = Base64Url.Encode(transaction.Block);
            }),
        });
    }

    private static VdoProof ChangeReceipt(FabricScenario scenario, Func<VdoReceipt, VdoReceipt> change)
    {
        var changed = change(scenario.Proof.Receipts[0]);
        var receipt = ResignReceipt(changed, scenario.RegisterKey, scenario.Signer);
        return ResignProof(scenario.Proof with { Receipts = [receipt] }, scenario.Exporter, scenario.Signer);
    }

    private static VdoReceipt ResignReceipt(VdoReceipt receipt, SyntheticKey registerKey, VdoSigner signer)
    {
        var unsigned = receipt with
        {
            ReceiptHash = Base64Url.Encode(new byte[32]),
            ReceiptSignature = Placeholder(registerKey.Public),
        };
        var withHash = unsigned with { ReceiptHash = Base64Url.Encode(HashBindings.ComputeReceiptHash(unsigned)) };
        return withHash with
        {
            ReceiptSignature = signer.SignReceipt(withHash, registerKey.Public, registerKey.PrivateKey),
        };
    }

    private static VdoProof ResignProof(VdoProof proof, SyntheticKey exporter, VdoSigner signer)
    {
        var unsigned = proof with
        {
            ProofHash = Base64Url.Encode(new byte[32]),
            ProofSignature = Placeholder(exporter.Public),
        };
        var withHash = unsigned with { ProofHash = Base64Url.Encode(HashBindings.ComputeProofHash(unsigned)) };
        return withHash with { ProofSignature = signer.SignProof(withHash, exporter.PrivateKey) };
    }

    private static JsonElement ChangeDetails(JsonElement details, Action<JsonObject> change)
    {
        var root = JsonNode.Parse(details.GetRawText())!.AsObject();
        change(root);
        return JsonSerializer.SerializeToElement(root);
    }

    private static byte[] MspArchiveBytes(FabricScenario scenario)
    {
        var options = scenario.Options;
        var value = new Dictionary<string, object?>
        {
            ["format"] = FabricMspTrustArchive.CurrentFormat,
            ["channel_id"] = options.ChannelId,
            ["genesis_hash"] = options.GenesisHash,
            ["chaincode_name"] = options.ChaincodeName,
            ["chaincode_version"] = options.ChaincodeVersion,
            ["package_id"] = options.PackageId,
            ["required_endorsing_organizations"] = options.RequiredEndorsingOrganizations,
            ["required_committing_organizations"] = new[] { scenario.Org1.MspId, scenario.Org2.MspId },
            ["anchors"] = new[]
            {
                Anchor(scenario.Org1),
                Anchor(scenario.Org2),
            },
        };
        return NormalizeLf(JsonSerializer.SerializeToUtf8Bytes(value, IndentedJson));
    }

    private static FabricMspTrustArchive CreateMspArchive(
        FabricRegisterOptions options,
        IReadOnlyList<DeterministicFabricIdentity> identities) => new(
            options.ChannelId,
            options.GenesisHash,
            options.ChaincodeName,
            options.ChaincodeVersion,
            options.PackageId,
            options.RequiredEndorsingOrganizations,
            identities.Select(identity => identity.MspId).ToArray(),
            identities.Select(identity => new FabricMspTrustAnchor(
                identity.MspId,
                identity.CertificatePem,
                VdoTime.Parse("2020-01-01T00:00:00.000Z"),
                VdoTime.Parse("2035-01-01T00:00:00.000Z"))).ToArray());

    private static Dictionary<string, object?> Anchor(DeterministicFabricIdentity identity) => new()
    {
        ["msp_id"] = identity.MspId,
        ["certificate_pem"] = identity.CertificatePem,
        ["not_before"] = "2020-01-01T00:00:00.000Z",
        ["not_after"] = "2035-01-01T00:00:00.000Z",
    };

    private static VdoHistoryEvent SignEvent(VdoHistoryEvent unsigned, SyntheticKey actor, VdoSigner signer)
    {
        var withHash = unsigned with { EventHash = Base64Url.Encode(HashBindings.ComputeEventHash(unsigned)) };
        return withHash with { Signatures = [signer.SignEvent(withHash, actor.PrivateKey)] };
    }

    private static Signature Placeholder(KeyReference key) => new(key.Suite, key.KeyId, Base64Url.Encode(new byte[64]));

    private static VdoTrustedKey Trusted(KeyReference key, string role, string network) => new(
        key.KeyId,
        key.Suite,
        key.PublicKey,
        role,
        network,
        VdoTime.Parse("2020-01-01T00:00:00.000Z"),
        VdoTime.Parse("2035-01-01T00:00:00.000Z"),
        null);

    private static SyntheticKey CreateKey(string label)
    {
        var seed = SHA256.HashData(Encoding.ASCII.GetBytes("SYNTHETIC-TEST-ONLY:p08b:ed25519:" + label));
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

    private sealed record FabricScenario(
        VdoProof Proof,
        VdoTrustArchive Archive,
        FabricMspTrustArchive MspArchive,
        SyntheticKey RegisterKey,
        SyntheticKey Exporter,
        VdoSigner Signer,
        FabricRegisterOptions Options,
        DeterministicFabricIdentity Org1,
        DeterministicFabricIdentity Org2,
        VdoHistoryEvent Issue);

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

internal sealed class DeterministicFabricGateway : IFabricGateway
{
    private readonly FabricRegisterOptions _options;
    private readonly IReadOnlyList<DeterministicFabricIdentity> _identities;
    private FabricTransaction? _transaction;

    internal DeterministicFabricGateway(
        FabricRegisterOptions options,
        IReadOnlyList<DeterministicFabricIdentity> identities)
    {
        _options = options;
        _identities = identities;
    }

    public string ChannelId => _options.ChannelId;

    public Task<FabricEvaluation> EvaluateAsync(
        FabricEvaluationRequest request,
        CancellationToken cancellationToken = default) =>
        throw new FabricGatewayException(RegisterErrorCodes.NotFound);

    public Task<FabricSubmission> SubmitAsync(
        FabricSubmissionRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var transactionId = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes("vdo-fabric-sim-tx\0" + string.Join('\0', request.Arguments)))).ToLowerInvariant();
        _transaction = CreateTransaction(_options, transactionId, request.TransactionName, _identities, _identities);
        return Task.FromResult(new FabricSubmission(
            _transaction.TransactionId,
            _transaction.BlockNumber,
            _transaction.BlockHash,
            _transaction.ValidationCode,
            _transaction.EndorsingOrganizations,
            _transaction.CommittingOrganizations,
            _transaction.PreparedTransaction,
            _transaction.Block));
    }

    public Task<FabricBlock?> GetBlockAsync(ulong blockNumber, CancellationToken cancellationToken = default) =>
        Task.FromResult(_transaction is not null && _transaction.BlockNumber == blockNumber
            ? new FabricBlock(_transaction.BlockNumber, _transaction.BlockHash, _transaction.Block, _transaction.CommittingOrganizations)
            : null);

    public Task<FabricTransaction?> GetTransactionAsync(string transactionId, CancellationToken cancellationToken = default) =>
        Task.FromResult(_transaction is not null && _transaction.TransactionId == transactionId ? _transaction : null);

    internal static FabricTransaction CreateTransaction(
        FabricRegisterOptions options,
        string transactionId,
        string operation,
        IReadOnlyList<DeterministicFabricIdentity> endorsers,
        IReadOnlyList<DeterministicFabricIdentity> committers)
    {
        var envelope = CreateEnvelope(options, transactionId, operation, endorsers);
        var data = new BlockData { Data = { envelope.ToByteString() } };
        var header = new BlockHeader
        {
            Number = 1,
            PreviousHash = ByteString.CopyFrom(Convert.FromHexString(options.GenesisHash)),
            DataHash = ByteString.CopyFrom(SHA256.HashData(data.ToByteArray())),
        };
        var metadata = new Hyperledger.Fabric.Protos.Metadata();
        foreach (var identity in committers.OrderBy(identity => identity.MspId, StringComparer.Ordinal))
        {
            var signatureHeader = new SignatureHeader
            {
                Creator = identity.Identity.ToByteString(),
                Nonce = ByteString.CopyFrom(SHA256.HashData(Encoding.UTF8.GetBytes(transactionId + identity.MspId))),
            };
            metadata.Signatures.Add(new MetadataSignature
            {
                SignatureHeader = signatureHeader.ToByteString(),
                Signature = ByteString.CopyFrom(identity.Sign([.. signatureHeader.ToByteArray(), .. header.ToByteArray()])),
            });
        }

        var block = new Block { Header = header, Data = data, Metadata = new BlockMetadata() };
        block.Metadata.Metadata.Add(metadata.ToByteString());
        block.Metadata.Metadata.Add(ByteString.Empty);
        block.Metadata.Metadata.Add(ByteString.CopyFrom([(byte)TxValidationCode.Valid]));
        var rawBlock = block.ToByteArray();
        var endorserNames = endorsers.Select(identity => identity.MspId).Order(StringComparer.Ordinal).ToArray();
        var committerNames = committers.Select(identity => identity.MspId).Order(StringComparer.Ordinal).ToArray();
        return new FabricTransaction(
            transactionId,
            1,
            BlockHash(header),
            TxValidationCode.Valid,
            endorserNames,
            committerNames,
            envelope.ToByteArray(),
            rawBlock);
    }

    private static Envelope CreateEnvelope(
        FabricRegisterOptions options,
        string transactionId,
        string operation,
        IReadOnlyList<DeterministicFabricIdentity> endorsers)
    {
        var proposal = new ChaincodeProposalPayload { Input = ByteString.CopyFromUtf8(operation) };
        var proposalResponse = ByteString.CopyFrom(SHA256.HashData(proposal.ToByteArray()));
        var endorsedAction = new ChaincodeEndorsedAction { ProposalResponsePayload = proposalResponse };
        foreach (var identity in endorsers.OrderBy(identity => identity.MspId, StringComparer.Ordinal))
        {
            var identityBytes = identity.Identity.ToByteArray();
            endorsedAction.Endorsements.Add(new Endorsement
            {
                Endorser = ByteString.CopyFrom(identityBytes),
                Signature = ByteString.CopyFrom(identity.Sign([.. proposalResponse.ToByteArray(), .. identityBytes])),
            });
        }

        var action = new ChaincodeActionPayload
        {
            ChaincodeProposalPayload = proposal.ToByteString(),
            Action = endorsedAction,
        };
        var transaction = new Transaction();
        transaction.Actions.Add(new TransactionAction { Payload = action.ToByteString() });
        var submitter = endorsers[0];
        var signatureHeader = new SignatureHeader
        {
            Creator = submitter.Identity.ToByteString(),
            Nonce = ByteString.CopyFrom(SHA256.HashData(Encoding.UTF8.GetBytes(transactionId))),
        };
        var channelHeader = new ChannelHeader
        {
            Type = 3,
            ChannelId = options.ChannelId,
            TxId = transactionId,
            Extension = new ChaincodeHeaderExtension
            {
                ChaincodeId = new ChaincodeID { Name = options.ChaincodeName },
            }.ToByteString(),
        };
        var payload = new Hyperledger.Fabric.Protos.Payload
        {
            Header = new Header
            {
                ChannelHeader = channelHeader.ToByteString(),
                SignatureHeader = signatureHeader.ToByteString(),
            },
            Data = transaction.ToByteString(),
        };
        return new Envelope
        {
            Payload = payload.ToByteString(),
            Signature = ByteString.CopyFrom(submitter.Sign(payload.ToByteArray())),
        };
    }

    private static string BlockHash(BlockHeader header)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            writer.WriteInteger(header.Number);
            writer.WriteOctetString(header.PreviousHash.ToByteArray());
            writer.WriteOctetString(header.DataHash.ToByteArray());
        }

        return Convert.ToHexString(SHA256.HashData(writer.Encode())).ToLowerInvariant();
    }
}

internal sealed class DeterministicFabricIdentity
{
    private readonly ECPrivateKeyParameters _privateKey;

    internal DeterministicFabricIdentity(string mspId, string label)
    {
        MspId = mspId;
        var curve = ECNamedCurveTable.GetByName("secp256r1");
        var seed = SHA256.HashData(Encoding.ASCII.GetBytes("SYNTHETIC-TEST-ONLY:p08b:ecdsa:" + label));
        var scalar = new BigInteger(1, seed).Mod(curve.N.Subtract(BigInteger.One)).Add(BigInteger.One);
        _privateKey = new ECPrivateKeyParameters("ECDSA", scalar, SecObjectIdentifiers.SecP256r1);
        var publicKey = new ECPublicKeyParameters("ECDSA", curve.G.Multiply(scalar).Normalize(), SecObjectIdentifiers.SecP256r1);
        var name = new X509Name("CN=synthetic-p08b-" + label);
        var generator = new X509V3CertificateGenerator();
        generator.SetIssuerDN(name);
        generator.SetSubjectDN(name);
        generator.SetSerialNumber(new BigInteger(1, seed[..16]));
        generator.SetNotBefore(new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        generator.SetNotAfter(new DateTime(2035, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        generator.SetPublicKey(publicKey);
        generator.AddExtension(X509Extensions.BasicConstraints, false, new BasicConstraints(false));
        generator.AddExtension(X509Extensions.KeyUsage, false, new KeyUsage(KeyUsage.DigitalSignature));
        var certificate = generator.Generate(new DeterministicSignatureFactory(this));
        CertificatePem = CertificatePemText(certificate.GetEncoded());
        Identity = new SerializedIdentity { Mspid = mspId, IdBytes = ByteString.CopyFromUtf8(CertificatePem) };
    }

    internal string MspId { get; }

    internal string CertificatePem { get; }

    internal SerializedIdentity Identity { get; }

    internal byte[] Sign(byte[] message)
    {
        var signer = new ECDsaSigner(new HMacDsaKCalculator(new Sha256Digest()));
        signer.Init(true, _privateKey);
        var values = signer.GenerateSignature(SHA256.HashData(message));
        return new DerSequence(new DerInteger(values[0]), new DerInteger(values[1])).GetEncoded();
    }

    private static string CertificatePemText(byte[] encoded)
    {
        var base64 = Convert.ToBase64String(encoded);
        var lines = Enumerable.Range(0, (base64.Length + 63) / 64)
            .Select(index => base64.Substring(index * 64, Math.Min(64, base64.Length - index * 64)));
        return "-----BEGIN CERTIFICATE-----\n" + string.Join('\n', lines) + "\n-----END CERTIFICATE-----\n";
    }

    private sealed class DeterministicSignatureFactory(DeterministicFabricIdentity identity) : ISignatureFactory
    {
        public object AlgorithmDetails => new AlgorithmIdentifier(X9ObjectIdentifiers.ECDsaWithSha256, DerNull.Instance);

        public IStreamCalculator<IBlockResult> CreateCalculator() => new Calculator(identity);

        private sealed class Calculator(DeterministicFabricIdentity identity) : IStreamCalculator<IBlockResult>, IDisposable
        {
            private readonly MemoryStream _stream = new();

            public Stream Stream => _stream;

            public IBlockResult GetResult() => new SimpleBlockResult(identity.Sign(_stream.ToArray()));

            public void Dispose() => _stream.Dispose();
        }
    }
}
