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

namespace Vdo.Benchmarks;

internal sealed record SyntheticKey(byte[] PrivateKey, KeyReference Reference);

internal sealed class BenchmarkSignatures : ISignatureVerifier, IReceiptSigner
{
    private readonly VdoSigner _signer = new();
    private readonly VdoVerifier _verifier = new();

    internal BenchmarkSignatures(SyntheticKey registerKey) => RegisterKey = registerKey;

    internal SyntheticKey RegisterKey { get; }

    public string Suite => RegisterKey.Reference.Suite;

    public string KeyId => RegisterKey.Reference.KeyId;

    public Signature Sign(ReadOnlySpan<byte> preimage) =>
        _signer.SignPreimage(preimage.ToArray(), RegisterKey.Reference, RegisterKey.PrivateKey);

    public bool Verify(KeyReference key, Signature signature, ReadOnlySpan<byte> preimage) =>
        _verifier.VerifyPreimage(preimage.ToArray(), key, signature).IsValid;
}

internal static class SyntheticData
{
    private static readonly DateTimeOffset EventTime = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    internal static SyntheticKey Issuer { get; } = Key("issuer");

    internal static SyntheticKey Owner { get; } = Key("owner");

    internal static SyntheticKey Register { get; } = Key("register");

    internal static IssueCommand Issue(RegisterReference register, int run, int index)
    {
        var signer = new VdoSigner();
        var unsignedObject = new VdoObject(
            VdoConstants.ObjectFormat,
            ObjectId(run, index),
            Issuer.Reference,
            Owner.Reference,
            EventTime,
            JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["synthetic"] = true,
                ["benchmark_run"] = run,
                ["benchmark_index"] = index,
            }),
            null,
            register,
            VdoConstants.HashAlgorithm,
            new Signature(Issuer.Reference.Suite, Issuer.Reference.KeyId, Base64Url.Encode(new byte[64])));
        var value = unsignedObject with { IssuerSignature = signer.SignObject(unsignedObject, Issuer.PrivateKey) };
        var unsignedEvent = new VdoHistoryEvent(
            VdoConstants.EventVersion,
            0,
            "issue",
            value.ObjectId,
            Base64Url.Encode(HashBindings.ComputeObjectHash(value)),
            null,
            Issuer.Reference,
            Owner.Reference,
            EventTime.AddMilliseconds(1),
            null,
            Base64Url.Encode(new byte[32]),
            [new Signature(Issuer.Reference.Suite, Issuer.Reference.KeyId, Base64Url.Encode(new byte[64]))]);
        var withHash = unsignedEvent with { EventHash = Base64Url.Encode(HashBindings.ComputeEventHash(unsignedEvent)) };
        var signed = withHash with { Signatures = [signer.SignEvent(withHash, Issuer.PrivateKey)] };
        return new IssueCommand(value, signed, $"benchmark-{run}-{index}");
    }

    internal static MemoryRegister MemoryRegister(BenchmarkSignatures signatures, string network) =>
        new(network, signatures, signatures);

    internal static string[] EventHashes(int count)
    {
        var hashes = new string[count];
        for (var index = 0; index < count; index++)
        {
            hashes[index] = Base64Url.Encode(SHA256.HashData(Encoding.ASCII.GetBytes($"VDO-BENCHMARK-EVENT:{index}")));
        }

        return hashes;
    }

    private static SyntheticKey Key(string label)
    {
        var privateKey = SHA256.HashData(Encoding.ASCII.GetBytes("VDO-BENCHMARK-SYNTHETIC-ONLY:" + label));
        var publicKey = new Ed25519PrivateKeyParameters(privateKey).GeneratePublicKey().GetEncoded();
        var reference = VdoSignatureSuiteRegistry.Default.Get(VdoConstants.Ed25519).CreateKeyReference(publicKey);
        return new SyntheticKey(privateKey, reference);
    }

    private static Guid ObjectId(int run, int index)
    {
        var bytes = SHA256.HashData(Encoding.ASCII.GetBytes($"VDO-BENCHMARK-OBJECT:{run}:{index}"))[..16];
        return new Guid(bytes);
    }
}

internal sealed class AppendPlan
{
    private readonly IRegister _register;
    private readonly IReadOnlyList<IssueCommand> _commands;

    internal AppendPlan(IRegister register, IReadOnlyList<IssueCommand> commands)
    {
        _register = register;
        _commands = commands;
    }

    internal async Task RunAsync()
    {
        foreach (var command in _commands)
        {
            _ = await _register.Issue(command).ConfigureAwait(false);
        }
    }
}
