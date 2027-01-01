// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Org.BouncyCastle.Crypto.Parameters;
using Vdo.Core;
using Vdo.Crypto;

namespace Vdo.Cli.Tests;

internal static class RotationVectorGenerator
{
    internal const string Network = "synthetic-p14-memory";
    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };
    internal static readonly DateTimeOffset CreatedAt = VdoTime.Parse("2024-01-01T00:00:00.000Z");
    internal static readonly DateTimeOffset IssueAt = CreatedAt.AddSeconds(1);
    internal static readonly DateTimeOffset FirstTransferAt = VdoTime.Parse("2024-06-01T00:00:00.000Z");
    internal static readonly DateTimeOffset SecondTransferAt = VdoTime.Parse("2025-01-01T00:00:00.000Z");
    internal static readonly DateTimeOffset RevokeAt = VdoTime.Parse("2025-06-01T00:00:00.000Z");
    internal static readonly DateTimeOffset FirstReceiptAt = IssueAt.AddSeconds(1);
    internal static readonly DateTimeOffset SecondReceiptAt = FirstTransferAt.AddSeconds(1);
    internal static readonly DateTimeOffset ThirdReceiptAt = SecondTransferAt.AddSeconds(1);
    internal static readonly DateTimeOffset FourthReceiptAt = RevokeAt.AddSeconds(1);
    internal static readonly DateTimeOffset LegacyExportedAt = VdoTime.Parse("2025-07-01T00:00:00.000Z");
    internal static readonly DateTimeOffset ExportedAt = VdoTime.Parse("2025-08-01T00:00:00.000Z");
    internal static readonly DateTimeOffset OldIssuerValidTo = SecondTransferAt;
    internal static readonly DateTimeOffset FirstOwnerValidTo = SecondTransferAt;
    internal static readonly DateTimeOffset OldRegisterValidTo = SecondTransferAt;
    internal static readonly DateTimeOffset OldExporterValidTo = VdoTime.Parse("2026-01-01T00:00:00.000Z");

    internal static RotationScenario Create()
    {
        var keys = new RotationKeys(
            CreateKey("issuer-old"),
            CreateKey("issuer-new"),
            CreateKey("owner-first"),
            CreateKey("owner-second"),
            CreateKey("owner-final"),
            CreateKey("register-old"),
            CreateKey("register-new"),
            CreateKey("exporter-old"),
            CreateKey("exporter-new"));
        var archive = CreateArchive(keys);
        var signer = new VdoSigner();
        var unsignedObject = new VdoObject(
            VdoConstants.ObjectFormat,
            Guid.Parse("14141414-1414-4141-8141-141414141414"),
            keys.IssuerOld.Public,
            keys.OwnerFirst.Public,
            CreatedAt,
            JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["course"] = "P14-ROTATION",
                ["synthetic"] = true,
            }),
            null,
            new RegisterReference("memory", Network, "vdo-memory-register-v1"),
            VdoConstants.HashAlgorithm,
            Placeholder(keys.IssuerOld.Public));
        var objectValue = unsignedObject with { IssuerSignature = signer.SignObject(unsignedObject, keys.IssuerOld.PrivateKey) };
        var objectHash = Base64Url.Encode(HashBindings.ComputeObjectHash(objectValue));
        var issue = SignEvent(new VdoHistoryEvent(
            1, 0, "issue", objectValue.ObjectId, objectHash, null,
            keys.IssuerOld.Public, keys.OwnerFirst.Public, IssueAt, null,
            Base64Url.Encode(new byte[32]), [Placeholder(keys.IssuerOld.Public)]), keys.IssuerOld);
        var firstTransfer = SignEvent(new VdoHistoryEvent(
            1, 1, "transfer", objectValue.ObjectId, objectHash, issue.EventHash,
            keys.OwnerFirst.Public, keys.OwnerSecond.Public, FirstTransferAt, null,
            Base64Url.Encode(new byte[32]), [Placeholder(keys.OwnerFirst.Public)]), keys.OwnerFirst);
        var secondTransfer = SignEvent(new VdoHistoryEvent(
            1, 2, "transfer", objectValue.ObjectId, objectHash, firstTransfer.EventHash,
            keys.OwnerSecond.Public, keys.OwnerFinal.Public, SecondTransferAt, null,
            Base64Url.Encode(new byte[32]), [Placeholder(keys.OwnerSecond.Public)]), keys.OwnerSecond);
        var revoke = SignEvent(new VdoHistoryEvent(
            1, 3, "revoke", objectValue.ObjectId, objectHash, secondTransfer.EventHash,
            keys.IssuerNew.Public, null, RevokeAt, new EventReason("synthetic_rotation_complete", null),
            Base64Url.Encode(new byte[32]), [Placeholder(keys.IssuerNew.Public)]), keys.IssuerNew);
        var history = new[] { issue, firstTransfer, secondTransfer, revoke };
        var receiptTimes = new[] { FirstReceiptAt, SecondReceiptAt, ThirdReceiptAt, FourthReceiptAt };
        var receiptKeys = new[] { keys.RegisterOld, keys.RegisterOld, keys.RegisterNew, keys.RegisterNew };
        var receipts = history.Select((item, index) => SignReceipt(new VdoReceipt(
            "memory",
            Network,
            "vdo-memory-register-v1",
            objectValue.ObjectId,
            item.EventHash,
            index,
            "authoritative",
            "final",
            receiptTimes[index],
            JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["register_sequence"] = index + 1,
                ["test_only"] = true,
            }),
            Base64Url.Encode(new byte[32]),
            Placeholder(receiptKeys[index].Public)), receiptKeys[index])).ToArray();
        var head = new VdoHead(3, revoke.EventHash, "revoked", keys.OwnerFinal.Public);
        var legacyProof = SignProof(new VdoProof(
            VdoConstants.ProofFormat,
            Guid.Parse("14141414-1414-4141-8141-141414141415"),
            LegacyExportedAt,
            objectValue,
            history,
            head,
            receipts,
            keys.ExporterOld.Public,
            Base64Url.Encode(new byte[32]),
            Placeholder(keys.ExporterOld.Public)), keys.ExporterOld);
        var proof = SignProof(legacyProof with
        {
            ProofId = Guid.Parse("14141414-1414-4141-8141-141414141416"),
            ExportedAt = ExportedAt,
            Exporter = keys.ExporterNew.Public,
            ProofHash = Base64Url.Encode(new byte[32]),
            ProofSignature = Placeholder(keys.ExporterNew.Public),
        }, keys.ExporterNew);
        AssertValid(VdoProofCrypto.Verify(proof, archive));
        AssertValid(VdoProofCrypto.Verify(legacyProof, archive));
        return new RotationScenario(proof, legacyProof, archive, keys);
    }

    internal static IReadOnlyDictionary<string, byte[]> Generate()
    {
        var scenario = Create();
        var proofBytes = SerializeProof(scenario.Proof, scenario.Archive);
        var compromisedOwner = scenario.WithKey(
            scenario.Keys.OwnerFirst.Public.KeyId,
            key => key with { CompromisedFrom = FirstTransferAt });
        var compromisedRegister = scenario.WithKey(
            scenario.Keys.RegisterOld.Public.KeyId,
            key => key with { CompromisedFrom = SecondReceiptAt });
        var compromisedIssuer = scenario.WithKey(
            scenario.Keys.IssuerOld.Public.KeyId,
            key => key with { CompromisedFrom = IssueAt });
        var wrongRole = scenario.WithKey(
            scenario.Keys.OwnerFirst.Public.KeyId,
            key => key with { Role = VdoTrustRoles.Issuer });
        var gap = scenario.WithKey(
            scenario.Keys.OwnerSecond.Public.KeyId,
            key => key with { ValidFrom = SecondTransferAt.AddMilliseconds(1) });
        var outsideExporter = SignProof(scenario.LegacyProof with
        {
            ExportedAt = OldExporterValidTo,
            ProofHash = Base64Url.Encode(new byte[32]),
            ProofSignature = Placeholder(scenario.Keys.ExporterOld.Public),
        }, scenario.Keys.ExporterOld);
        var archiveBytes = VdoTrustArchiveJson.Serialize(scenario.Archive, indented: true);
        return new SortedDictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["rotated-history.vdo-proof.json"] = proofBytes,
            ["rotated-history-legacy-exporter.vdo-proof.json"] = SerializeProof(scenario.LegacyProof, scenario.Archive),
            ["trust-archive-v2.json"] = archiveBytes,
            ["compromised-owner-trust-archive-v2.json"] = VdoTrustArchiveJson.Serialize(compromisedOwner, indented: true),
            ["compromised-register-trust-archive-v2.json"] = VdoTrustArchiveJson.Serialize(compromisedRegister, indented: true),
            ["compromised-issuer-trust-archive-v2.json"] = VdoTrustArchiveJson.Serialize(compromisedIssuer, indented: true),
            ["missing-owner-trust-archive-v2.json"] = VdoTrustArchiveJson.Serialize(
                scenario.WithoutKey(scenario.Keys.OwnerFirst.Public.KeyId), indented: true),
            ["missing-issuer-trust-archive-v2.json"] = VdoTrustArchiveJson.Serialize(
                scenario.WithoutKey(scenario.Keys.IssuerOld.Public.KeyId), indented: true),
            ["wrong-role-trust-archive-v2.json"] = VdoTrustArchiveJson.Serialize(wrongRole, indented: true),
            ["gap-trust-archive-v2.json"] = VdoTrustArchiveJson.Serialize(gap, indented: true),
            ["outside-validity-exporter.vdo-proof.json"] = SerializeProof(outsideExporter, scenario.Archive),
            ["duplicate-key-trust-archive-v2.json"] = DuplicateFirstKey(archiveBytes),
            ["tampered-trust-archive-v2.json"] = Tamper(archiveBytes, root =>
                root["keys"]![0]!["public_key"] = Base64Url.Encode(new byte[32])),
        };
    }

    internal static VdoHistoryEvent SignEvent(VdoHistoryEvent unsigned, RotationKey actor)
    {
        var signer = new VdoSigner();
        var withHash = unsigned with { EventHash = Base64Url.Encode(HashBindings.ComputeEventHash(unsigned)) };
        return withHash with { Signatures = [signer.SignEvent(withHash, actor.PrivateKey)] };
    }

    internal static VdoReceipt SignReceipt(VdoReceipt unsigned, RotationKey registerKey)
    {
        var signer = new VdoSigner();
        var withHash = unsigned with { ReceiptHash = Base64Url.Encode(HashBindings.ComputeReceiptHash(unsigned)) };
        return withHash with { ReceiptSignature = signer.SignReceipt(withHash, registerKey.Public, registerKey.PrivateKey) };
    }

    internal static VdoProof SignProof(VdoProof unsigned, RotationKey exporter)
    {
        var signer = new VdoSigner();
        var withHash = unsigned with { ProofHash = Base64Url.Encode(HashBindings.ComputeProofHash(unsigned)) };
        return withHash with { ProofSignature = signer.SignProof(withHash, exporter.PrivateKey) };
    }

    internal static byte[] SerializeProof(VdoProof proof, VdoTrustArchive archive) =>
        NormalizeLf(VdoJson.SerializeProof(proof, indented: true, archive.IsAuthorizedIssuerSuccessor));

    private static VdoTrustArchive CreateArchive(RotationKeys keys)
    {
        var validFrom = VdoTime.Parse("2023-01-01T00:00:00.000Z");
        var validTo = VdoTime.Parse("2027-01-01T00:00:00.000Z");
        return new VdoTrustArchive(14,
        [
            Trusted(keys.IssuerOld.Public, VdoTrustRoles.Issuer, validFrom, OldIssuerValidTo, keys.IssuerNew.Public.KeyId),
            Trusted(keys.IssuerNew.Public, VdoTrustRoles.Issuer, OldIssuerValidTo, validTo),
            Trusted(keys.OwnerFirst.Public, VdoTrustRoles.Owner, validFrom, FirstOwnerValidTo),
            Trusted(keys.OwnerSecond.Public, VdoTrustRoles.Owner, CreatedAt, OldExporterValidTo),
            Trusted(keys.OwnerFinal.Public, VdoTrustRoles.Owner, FirstTransferAt, validTo),
            Trusted(keys.RegisterOld.Public, VdoTrustRoles.Register, validFrom, OldRegisterValidTo),
            Trusted(keys.RegisterNew.Public, VdoTrustRoles.Register, FirstTransferAt, validTo),
            Trusted(keys.ExporterOld.Public, VdoTrustRoles.Exporter, validFrom, OldExporterValidTo),
            Trusted(keys.ExporterNew.Public, VdoTrustRoles.Exporter, SecondTransferAt, validTo),
        ], format: VdoTrustArchive.FormatV2);
    }

    private static VdoTrustedKey Trusted(
        KeyReference key,
        string role,
        DateTimeOffset validFrom,
        DateTimeOffset validTo,
        string? successor = null) =>
        new(key.KeyId, key.Suite, key.PublicKey, role, Network, validFrom, validTo, successor);

    private static RotationKey CreateKey(string label)
    {
        var seed = SHA256.HashData(Encoding.ASCII.GetBytes("SYNTHETIC-TEST-ONLY:p14:ed25519:" + label));
        var privateParameters = new Ed25519PrivateKeyParameters(seed);
        var publicKey = privateParameters.GeneratePublicKey().GetEncoded();
        var reference = VdoSignatureSuiteRegistry.Default.Get(VdoConstants.Ed25519).CreateKeyReference(publicKey);
        return new RotationKey(seed, reference);
    }

    private static Signature Placeholder(KeyReference key) => new(key.Suite, key.KeyId, Base64Url.Encode(new byte[64]));

    private static byte[] DuplicateFirstKey(byte[] archiveBytes) => Tamper(archiveBytes, root =>
    {
        var keys = root["keys"]!.AsArray();
        keys.Insert(1, JsonNode.Parse(keys[0]!.ToJsonString()));
    });

    private static byte[] Tamper(byte[] input, Action<JsonObject> change)
    {
        var root = JsonNode.Parse(input)!.AsObject();
        change(root);
        return NormalizeLf(JsonSerializer.SerializeToUtf8Bytes(root, IndentedJson));
    }

    private static byte[] NormalizeLf(byte[] utf8Json) =>
        Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(utf8Json).Replace("\r\n", "\n", StringComparison.Ordinal));

    private static void AssertValid(VdoVerificationResult result) => Assert.True(result.IsValid, result.Message);
}

internal sealed record RotationKey(byte[] PrivateKey, KeyReference Public);

internal sealed record RotationKeys(
    RotationKey IssuerOld,
    RotationKey IssuerNew,
    RotationKey OwnerFirst,
    RotationKey OwnerSecond,
    RotationKey OwnerFinal,
    RotationKey RegisterOld,
    RotationKey RegisterNew,
    RotationKey ExporterOld,
    RotationKey ExporterNew);

internal sealed record RotationScenario(
    VdoProof Proof,
    VdoProof LegacyProof,
    VdoTrustArchive Archive,
    RotationKeys Keys)
{
    internal VdoTrustArchive WithKey(string keyId, Func<VdoTrustedKey, VdoTrustedKey> change) =>
        new(Archive.Version, Archive.Keys.Select(key => key.KeyId == keyId ? change(key) : key), format: Archive.Format);

    internal VdoTrustArchive WithoutKey(string keyId) =>
        new(Archive.Version, Archive.Keys.Where(key => key.KeyId != keyId), format: Archive.Format);
}
