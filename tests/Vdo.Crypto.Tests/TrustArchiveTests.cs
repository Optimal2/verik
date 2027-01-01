// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text;
using Vdo.Core;
using Vdo.Crypto;

namespace Vdo.Crypto.Tests;

public sealed class TrustArchiveTests
{
    [Fact]
    public void HistoricalKeyAndSuccessorVerifyAtTheirOwnEventTimes()
    {
        var oldKey = SyntheticFixtures.Ed25519("historical-issuer");
        var newKey = SyntheticFixtures.Ed25519("successor-issuer");
        var rotation = VdoTime.Parse("2024-01-01T00:00:00.000Z");
        var archive = new VdoTrustArchive(2,
        [
            SyntheticFixtures.Trusted(oldKey.Public, VdoTrustRoles.Issuer, validTo: rotation, successor: newKey.Public.KeyId),
            SyntheticFixtures.Trusted(newKey.Public, VdoTrustRoles.Issuer, validFrom: rotation),
        ]);
        var trusted = new VdoTrustedVerifier();

        var oldObject = SignedObject(oldKey, VdoTime.Parse("2023-06-01T00:00:00.000Z"));
        var newObject = SignedObject(newKey, VdoTime.Parse("2024-06-01T00:00:00.000Z"));
        SyntheticFixtures.RequireValid(trusted.VerifyObject(oldObject, archive));
        SyntheticFixtures.RequireValid(trusted.VerifyObject(newObject, archive));
        SyntheticFixtures.RequireError(VdoErrorCodes.InvalidSignature, trusted.VerifyObject(SignedObject(oldKey, rotation), archive));
    }

    [Theory]
    [InlineData("2019-12-31T23:59:59.999Z")]
    [InlineData("2030-01-01T00:00:00.000Z")]
    public void KeyOutsidePolicyWindowIsRejected(string timestamp)
    {
        var key = SyntheticFixtures.Ed25519("window");
        var archive = new VdoTrustArchive(1, [SyntheticFixtures.Trusted(key.Public, VdoTrustRoles.Issuer)]);
        var value = SignedObject(key, VdoTime.Parse(timestamp));
        SyntheticFixtures.RequireError(VdoErrorCodes.InvalidSignature, new VdoTrustedVerifier().VerifyObject(value, archive));
    }

    [Fact]
    public void MathematicallyValidButUntrustedObjectKeyIsRejectedAsUntrusted()
    {
        var fixture = SignedProofFixture.Create();
        var archiveWithoutIssuer = new VdoTrustArchive(8,
            fixture.Archive.Keys.Where(key => key.KeyId != fixture.Issuer.Public.KeyId).ToArray());
        var result = new VdoTrustedVerifier().VerifyObject(fixture.Proof.Object, archiveWithoutIssuer);
        SyntheticFixtures.RequireError(VdoErrorCodes.InvalidSignature, result);
        Assert.Contains("untrusted", result.Message, StringComparison.Ordinal);
        Assert.Null(result.Head);
    }

    [Fact]
    public void TrustedKeyCannotChangeRoleOrNetwork()
    {
        var key = SyntheticFixtures.Ed25519("role-network");
        var value = SignedObject(key, VdoTime.Parse("2026-01-01T00:00:00.000Z"));
        var wrongRole = new VdoTrustArchive(1, [SyntheticFixtures.Trusted(key.Public, VdoTrustRoles.Owner)]);
        var wrongNetwork = new VdoTrustArchive(1, [SyntheticFixtures.Trusted(key.Public, VdoTrustRoles.Issuer, network: "other-network")]);
        SyntheticFixtures.RequireError(VdoErrorCodes.InvalidSignature, new VdoTrustedVerifier().VerifyObject(value, wrongRole));
        SyntheticFixtures.RequireError(VdoErrorCodes.InvalidSignature, new VdoTrustedVerifier().VerifyObject(value, wrongNetwork));
    }

    [Fact]
    public void SuccessorChainMustBePresentAndContiguous()
    {
        var first = SyntheticFixtures.Ed25519("chain-first");
        var second = SyntheticFixtures.Ed25519("chain-second");
        var rotation = VdoTime.Parse("2024-01-01T00:00:00.000Z");
        Assert.Throws<VdoFormatException>(() => new VdoTrustArchive(1,
            [SyntheticFixtures.Trusted(first.Public, VdoTrustRoles.Issuer, validTo: rotation, successor: second.Public.KeyId)]));
        Assert.Throws<VdoFormatException>(() => new VdoTrustArchive(1,
        [
            SyntheticFixtures.Trusted(first.Public, VdoTrustRoles.Issuer, validTo: rotation, successor: second.Public.KeyId),
            SyntheticFixtures.Trusted(second.Public, VdoTrustRoles.Issuer, validFrom: rotation.AddSeconds(1)),
        ]));
    }

    [Fact]
    public void TrustArchiveRollbackAndReplayAreRefused()
    {
        var fixture = SignedProofFixture.Create();
        var store = new VdoTrustArchiveStore(fixture.Archive);
        var older = new VdoTrustArchive(6, fixture.Archive.Keys);
        var replay = new VdoTrustArchive(7, fixture.Archive.Keys);
        var gap = new VdoTrustArchive(9, fixture.Archive.Keys);
        var next = new VdoTrustArchive(8, fixture.Archive.Keys);

        Assert.Equal(VdoErrorCodes.UnsupportedVersion, Assert.Throws<VdoFormatException>(() => store.Replace(older)).ErrorCode);
        Assert.Equal(VdoErrorCodes.UnsupportedVersion, Assert.Throws<VdoFormatException>(() => store.Replace(replay)).ErrorCode);
        Assert.Equal(VdoErrorCodes.InvalidObject, Assert.Throws<VdoFormatException>(() => store.Replace(gap)).ErrorCode);
        Assert.Equal(7, store.Current.Version);
        Assert.Same(next, store.Replace(next));
        Assert.Equal(8, store.Current.Version);
    }

    [Fact]
    public void TrustArchiveJsonRoundTripsAndRejectsUnknownDuplicateAndNewerFields()
    {
        var fixture = SignedProofFixture.Create();
        var bytes = VdoTrustArchiveJson.Serialize(fixture.Archive, indented: true);
        var decoded = VdoTrustArchiveJson.Deserialize(bytes);
        Assert.Equal(fixture.Archive.Version, decoded.Version);
        Assert.Equal(fixture.Archive.Keys, decoded.Keys);
        Assert.DoesNotContain((byte)'\r', bytes);
        Assert.True(bytes.Length < 3 || !bytes.AsSpan(..3).SequenceEqual(new byte[] { 0xef, 0xbb, 0xbf }));

        var json = Encoding.UTF8.GetString(bytes);
        var unknown = json.Replace("\"version\": 7", "\"version\": 7,\n  \"future_field\": true", StringComparison.Ordinal);
        Assert.Equal(VdoErrorCodes.InvalidObject, Assert.Throws<VdoFormatException>(() => VdoTrustArchiveJson.Deserialize(unknown)).ErrorCode);
        var duplicate = json.Replace("\"version\": 7", "\"version\": 7,\n  \"version\": 7", StringComparison.Ordinal);
        Assert.Equal(VdoErrorCodes.InvalidObject, Assert.Throws<VdoFormatException>(() => VdoTrustArchiveJson.Deserialize(duplicate)).ErrorCode);
        var newer = json.Replace(VdoTrustArchive.FormatV1, "vdo-trust-archive-v3", StringComparison.Ordinal);
        Assert.Equal(VdoErrorCodes.UnsupportedVersion, Assert.Throws<VdoFormatException>(() => VdoTrustArchiveJson.Deserialize(newer)).ErrorCode);
    }

    [Fact]
    public void TrustArchiveRejectsLoneSurrogatesAsInvalidObject()
    {
        var json = Encoding.UTF8.GetString(VdoTrustArchiveJson.Serialize(SignedProofFixture.Create().Archive, indented: true));
        var changed = json.Replace(
            "\"network\": \"synthetic-memory-network\"",
            "\"network\": \"\\ud800\"",
            StringComparison.Ordinal);

        var exception = Assert.Throws<VdoFormatException>(() => VdoTrustArchiveJson.Deserialize(changed));

        Assert.Equal(VdoErrorCodes.InvalidObject, exception.ErrorCode);
    }

    [Fact]
    public void TrustArchiveRejectsP256PointOffCurveAsInvalidObject()
    {
        var root = System.Text.Json.Nodes.JsonNode.Parse(
            VdoTrustArchiveJson.Serialize(SignedProofFixture.Create().Archive))!.AsObject();
        var key = root["keys"]!.AsArray()[0]!.AsObject();
        var publicKey = new byte[65];
        publicKey[0] = 4;
        key["suite"] = VdoConstants.EcdsaSecp256r1Sha256;
        key["public_key"] = Base64Url.Encode(publicKey);
        key["key_id"] = VdoKeyIds.FromPublicKey(publicKey);

        var exception = Assert.Throws<VdoFormatException>(() => VdoTrustArchiveJson.Deserialize(root.ToJsonString()));

        Assert.Equal(VdoErrorCodes.InvalidObject, exception.ErrorCode);
    }

    [Fact]
    public void TrustArchiveV2RoundTripsCompromiseAndV1CannotCarryIt()
    {
        var key = SyntheticFixtures.Ed25519("compromise-v2");
        var compromisedFrom = VdoTime.Parse("2026-06-01T00:00:00.000Z");
        var trusted = SyntheticFixtures.Trusted(key.Public, VdoTrustRoles.Issuer) with { CompromisedFrom = compromisedFrom };
        var archive = new VdoTrustArchive(8, [trusted], format: VdoTrustArchive.FormatV2);

        var bytes = VdoTrustArchiveJson.Serialize(archive, indented: true);
        var decoded = VdoTrustArchiveJson.Deserialize(bytes);

        Assert.Equal(VdoTrustArchive.FormatV2, decoded.Format);
        Assert.Equal(compromisedFrom, decoded.Keys.Single().CompromisedFrom);
        Assert.Contains("\"compromised_from\"", Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);
        Assert.Equal(
            VdoErrorCodes.InvalidObject,
            Assert.Throws<VdoFormatException>(() => new VdoTrustArchive(8, [trusted])).ErrorCode);
    }

    private static VdoObject SignedObject(SyntheticKey key, DateTimeOffset createdAt)
    {
        var fixture = SignedProofFixture.Create();
        var placeholder = new Signature(key.Public.Suite, key.Public.KeyId, Base64Url.Encode(new byte[64]));
        var unsigned = fixture.Proof.Object with
        {
            Issuer = key.Public,
            CreatedAt = createdAt,
            IssuerSignature = placeholder,
        };
        return unsigned with { IssuerSignature = new VdoSigner().SignObject(unsigned, key.PrivateKey) };
    }
}
