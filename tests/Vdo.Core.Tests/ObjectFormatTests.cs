// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Security.Cryptography;
using System.Text;
using Vdo.Core;

namespace Vdo.Core.Tests;

public sealed class ObjectFormatTests
{
    [Theory]
    [InlineData("minimal")]
    [InlineData("payload")]
    public void GoldenVectorsMatchCanonicalBytesAndObjectHash(string name)
    {
        var input = TestVectors.Bytes("vdo-object-v1", $"{name}.json");
        var canonical = TestVectors.Hex("vdo-object-v1", $"{name}.canonical.hex");
        var unsignedCanonical = TestVectors.Hex("vdo-object-v1", $"{name}.unsigned.canonical.hex");
        var expectedHash = TestVectors.Text("vdo-object-v1", $"{name}.object_hash").Trim();
        var value = VdoJson.DeserializeObject(input);

        Assert.Equal(canonical, JcsCanonicalizer.CanonicalizeUtf8(input));
        Assert.Equal(canonical, VdoJson.SerializeObject(value));
        Assert.Equal(expectedHash, Base64Url.Encode(HashBindings.ComputeObjectHash(value)));

        var hashInput = Encoding.ASCII.GetBytes(VdoConstants.ObjectHashDomain).Concat(unsignedCanonical).ToArray();
        Assert.Equal(expectedHash, Base64Url.Encode(SHA256.HashData(hashInput)));

        var reserialised = VdoJson.SerializeObject(value, indented: true);
        var reparsed = VdoJson.DeserializeObject(reserialised);
        Assert.Equal(HashBindings.ComputeObjectHash(value), HashBindings.ComputeObjectHash(reparsed));
    }

    [Fact]
    public void NullPayloadAndDocumentDigestAreBothValidWithoutEmbeddingDocumentBytes()
    {
        var minimal = VdoJson.DeserializeObject(TestVectors.Bytes("vdo-object-v1", "minimal.json"));
        var payload = VdoJson.DeserializeObject(TestVectors.Bytes("vdo-object-v1", "payload.json"));

        Assert.Null(minimal.Payload);
        Assert.NotNull(payload.Payload);
        Assert.Equal(24, payload.Payload.SizeBytes);
        Assert.Equal("application/pdf", payload.Payload.MediaType);
        Assert.Equal(
            Base64Url.Encode(SHA256.HashData("Synthetic document bytes"u8.ToArray())),
            payload.Payload.Digest.Value);
        Assert.DoesNotContain("Synthetic document bytes", TestVectors.Text("vdo-object-v1", "payload.json"), StringComparison.Ordinal);
    }

    [Fact]
    public void NewerObjectVersionIsRejectedBeforeAnyDowngrade()
    {
        var json = ChangedMinimal(root => root["format"] = "vdo-object-v2");
        TestVectors.Error(VdoErrorCodes.UnsupportedVersion, () => VdoJson.DeserializeObject(json));
    }

    [Fact]
    public void UnknownRequiredObjectFieldIsRejected()
    {
        var json = ChangedMinimal(root => root["future_required_field"] = true);
        TestVectors.Error(VdoErrorCodes.InvalidObject, () => VdoJson.DeserializeObject(json));
    }

    [Fact]
    public void UnknownNestedModelFieldIsRejected()
    {
        var json = ChangedMinimal(root => root["issuer"]!.AsObject()["future_required_field"] = true);
        TestVectors.Error(VdoErrorCodes.InvalidObject, () => VdoJson.DeserializeObject(json));
    }

    [Fact]
    public void MissingRequiredFieldIsRejected()
    {
        var json = ChangedMinimal(root => root.Remove("created_at"));
        TestVectors.Error(VdoErrorCodes.InvalidObject, () => VdoJson.DeserializeObject(json));
    }

    [Fact]
    public void DuplicateTopLevelPropertyIsRejected()
    {
        var json = TestVectors.Text("vdo-object-v1", "minimal.json").Replace(
            "\"format\": \"vdo-object-v1\",",
            "\"format\": \"vdo-object-v1\", \"format\": \"vdo-object-v1\",",
            StringComparison.Ordinal);
        TestVectors.Error(VdoErrorCodes.InvalidObject, () => VdoJson.DeserializeObject(json));
    }

    [Fact]
    public void DuplicatePropertyInsideClaimsIsRejected()
    {
        var json = TestVectors.Text("vdo-object-v1", "minimal.json").Replace(
            "\"course\": \"DEMO-1\",",
            "\"course\": \"DEMO-1\", \"course\": \"DEMO-2\",",
            StringComparison.Ordinal);
        TestVectors.Error(VdoErrorCodes.InvalidObject, () => VdoJson.DeserializeObject(json));
    }

    [Theory]
    [InlineData("AA==")]
    [InlineData("A")]
    [InlineData("A+")]
    [InlineData("AB")]
    [InlineData("")]
    public void WrongBase64UrlIsRejected(string encoded)
    {
        var json = ChangedMinimal(root => root["issuer"]!.AsObject()["public_key"] = encoded);
        TestVectors.Error(VdoErrorCodes.InvalidObject, () => VdoJson.DeserializeObject(json));
    }

    [Fact]
    public void NonFiniteNumberIsRejected()
    {
        var json = TestVectors.Text("vdo-object-v1", "minimal.json").Replace(
            "\"synthetic\": true", "\"synthetic\": NaN", StringComparison.Ordinal);
        TestVectors.Error(VdoErrorCodes.InvalidObject, () => VdoJson.DeserializeObject(json));
    }

    [Theory]
    [InlineData("2026-12-08T10:15:30Z")]
    [InlineData("2026-12-08T10:15:30.12Z")]
    [InlineData("2026-12-08T10:15:30.123+00:00")]
    [InlineData("2026-12-08 10:15:30.123Z")]
    [InlineData("2026-12-08T10:15:30.123z")]
    public void WrongTimeFormatIsRejected(string timestamp)
    {
        var json = ChangedMinimal(root => root["created_at"] = timestamp);
        TestVectors.Error(VdoErrorCodes.InvalidObject, () => VdoJson.DeserializeObject(json));
    }

    [Fact]
    public void UnknownHashAlgorithmHasStableErrorCode()
    {
        var json = ChangedMinimal(root => root["hash_algorithm"] = "sha-512");
        TestVectors.Error(VdoErrorCodes.UnsupportedAlgorithm, () => VdoJson.DeserializeObject(json));
    }

    [Fact]
    public void UnknownSignatureAlgorithmHasStableErrorCode()
    {
        var json = ChangedMinimal(root => root["issuer"]!.AsObject()["suite"] = "future-suite");
        TestVectors.Error(VdoErrorCodes.UnsupportedAlgorithm, () => VdoJson.DeserializeObject(json));
    }

    [Fact]
    public void UppercaseUuidIsRejected()
    {
        var json = ChangedMinimal(root => root["object_id"] = "00000000-0000-4000-8000-00000000000A");
        TestVectors.Error(VdoErrorCodes.InvalidObject, () => VdoJson.DeserializeObject(json));
    }

    [Fact]
    public void TrailingJsonValueIsRejected()
    {
        var json = TestVectors.Text("vdo-object-v1", "minimal.json") + "{}";
        TestVectors.Error(VdoErrorCodes.InvalidObject, () => VdoJson.DeserializeObject(json));
    }

    [Fact]
    public void JsonStringLimitIsInclusiveAndFailClosedAboveTheBoundary()
    {
        var atLimit = ChangedMinimal(root => root["claims"]!.AsObject()["long_text"] = new string('s', VdoConstants.MaxJsonStringLength));
        _ = VdoJson.DeserializeObject(atLimit);

        var aboveLimit = ChangedMinimal(root => root["claims"]!.AsObject()["long_text"] = new string('s', VdoConstants.MaxJsonStringLength + 1));
        TestVectors.Error(VdoErrorCodes.InvalidObject, () => VdoJson.DeserializeObject(aboveLimit));
    }

    [Fact]
    public void JsonArrayLimitIsInclusiveAndFailClosedAboveTheBoundary()
    {
        var atLimit = ChangedMinimal(root =>
        {
            var items = new System.Text.Json.Nodes.JsonArray();
            for (var index = 0; index < VdoConstants.MaxJsonArrayItems; index++)
            {
                items.Add(index);
            }

            root["claims"]!.AsObject()["many_items"] = items;
        });
        _ = VdoJson.DeserializeObject(atLimit);

        var aboveLimit = TestVectors.Mutate(atLimit, root =>
            root["claims"]!.AsObject()["many_items"]!.AsArray().Add(VdoConstants.MaxJsonArrayItems));
        TestVectors.Error(VdoErrorCodes.InvalidObject, () => VdoJson.DeserializeObject(aboveLimit));
    }

    [Fact]
    public void KeyIdMustBeSha256OfRawPublicKey()
    {
        var json = ChangedMinimal(root => root["issuer"]!.AsObject()["key_id"] = "vdo-key:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA");
        TestVectors.Error(VdoErrorCodes.InvalidObject, () => VdoJson.DeserializeObject(json));
    }

    private static string ChangedMinimal(Action<System.Text.Json.Nodes.JsonObject> change) =>
        TestVectors.Mutate(TestVectors.Text("vdo-object-v1", "minimal.json"), change);
}
