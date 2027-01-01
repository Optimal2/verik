// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Security.Cryptography;
using System.Text.Json;
using Vdo.Core;
using Vdo.Crypto;

namespace Vdo.Crypto.Tests;

public sealed class GoldenVectorTests
{
    [Fact]
    public void DomainPreimageGoldenVectorsVerifyAndEd25519IsByteDeterministic()
    {
        using var document = JsonDocument.Parse(VectorBytes("domain-preimages.json"));
        foreach (var suite in document.RootElement.GetProperty("suites").EnumerateArray())
        {
            Assert.Equal("SYNTHETIC-TEST-ONLY", suite.GetProperty("private_key_label").GetString());
            var privateKey = Hex(suite, "private_key_hex");
            var publicKey = Hex(suite, "public_key_hex");
            var suiteId = suite.GetProperty("suite").GetString()!;
            var key = VdoSignatureSuiteRegistry.Default.Get(suiteId).CreateKeyReference(publicKey);
            Assert.Equal(suite.GetProperty("key_id").GetString(), key.KeyId);
            Assert.Equal(suite.GetProperty("public_key").GetString(), key.PublicKey);
            foreach (var vector in suite.GetProperty("vectors").EnumerateArray())
            {
                var expectedPreimage = ExpectedPreimage(vector.GetProperty("name").GetString()!);
                Assert.Equal(Convert.ToHexString(expectedPreimage).ToLowerInvariant(), vector.GetProperty("preimage_hex").GetString());
                var golden = new Signature(suiteId, key.KeyId, vector.GetProperty("signature").GetString()!);
                SyntheticFixtures.RequireValid(new VdoVerifier().VerifyPreimage(expectedPreimage, key, golden));
                var generated = new VdoSigner().SignPreimage(expectedPreimage, key, privateKey);
                SyntheticFixtures.RequireValid(new VdoVerifier().VerifyPreimage(expectedPreimage, key, generated));
                if (suiteId == VdoConstants.Ed25519)
                {
                    Assert.Equal(golden.Value, generated.Value);
                }
            }
        }
    }

    [Fact]
    public void GoldenTrustArchiveRoundTripsAndAllVectorFilesAreLfUtf8WithoutBom()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "test-vectors", "crypto");
        foreach (var file in Directory.EnumerateFiles(root, "*.json", SearchOption.TopDirectoryOnly))
        {
            var bytes = File.ReadAllBytes(file);
            Assert.DoesNotContain((byte)'\r', bytes);
            Assert.True(bytes.Length < 3 || !bytes.AsSpan(..3).SequenceEqual(new byte[] { 0xef, 0xbb, 0xbf }));
            Assert.Equal((byte)'\n', bytes[^1]);
        }

        var archiveBytes = VectorBytes("trust-archive-v1.json");
        var archive = VdoTrustArchiveJson.Deserialize(archiveBytes);
        Assert.Equal(3, archive.Version);
        Assert.Equal(archive.Keys[1].KeyId, archive.Keys[0].Successor);
        var serialised = VdoTrustArchiveJson.Serialize(archive, indented: true);
        Assert.Equal(System.Text.Encoding.UTF8.GetString(archiveBytes).TrimEnd('\n'), System.Text.Encoding.UTF8.GetString(serialised));
    }

    private static byte[] ExpectedPreimage(string name)
    {
        var hash = SHA256.HashData(System.Text.Encoding.ASCII.GetBytes($"synthetic-{name}-v1"));
        return name switch
        {
            "object" => HashBindings.ObjectSignaturePreimage(hash),
            "event" => HashBindings.EventSignaturePreimage(hash),
            "receipt" => HashBindings.ReceiptSignaturePreimage(hash),
            "proof" => HashBindings.ProofSignaturePreimage(hash),
            _ => throw new ArgumentOutOfRangeException(nameof(name)),
        };
    }

    private static byte[] VectorBytes(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "test-vectors", "crypto", name));
    private static byte[] Hex(JsonElement value, string name) => Convert.FromHexString(value.GetProperty(name).GetString()!);
}
