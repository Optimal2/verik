// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text.Json;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace Vdo.Crypto.Tests;

public sealed class MLDsaKnownAnswerTests
{
    [Fact]
    public void NistAcvpMLDsa44SignatureVerifiesInBouncyCastleAndTamperingFails()
    {
        using var document = JsonDocument.Parse(VectorBytes());
        var root = document.RootElement;
        Assert.StartsWith("NIST ACVP", root.GetProperty("source").GetString(), StringComparison.Ordinal);
        var publicKey = MLDsaPublicKeyParameters.FromEncoding(
            MLDsaParameters.ml_dsa_44,
            Hex(root, "public_key_hex"));
        var message = Hex(root, "message_hex");
        var context = Hex(root, "context_hex");
        var signature = Hex(root, "signature_hex");
        Assert.Equal(2420, signature.Length);

        Assert.True(Verify(publicKey, message, context, signature));
        signature[0] ^= 1;
        Assert.False(Verify(publicKey, message, context, signature));
    }

    private static bool Verify(MLDsaPublicKeyParameters publicKey, byte[] message, byte[] context, byte[] signature)
    {
        var verifier = new MLDsaSigner(MLDsaParameters.ml_dsa_44, deterministic: true);
        verifier.Init(false, new ParametersWithContext(publicKey, context));
        verifier.BlockUpdate(message, 0, message.Length);
        return verifier.VerifySignature(signature);
    }

    private static byte[] VectorBytes() => File.ReadAllBytes(Path.Combine(
        AppContext.BaseDirectory,
        "test-vectors",
        "crypto",
        "mldsa44-acvp-sigver.json"));

    private static byte[] Hex(JsonElement value, string name) => Convert.FromHexString(value.GetProperty(name).GetString()!);
}
