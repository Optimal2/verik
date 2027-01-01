// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Security.Cryptography;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;
using Vdo.Core;

namespace Vdo.Crypto;

public enum MLDsaParameterSet
{
    MLDsa44,
    MLDsa65,
    MLDsa87,
}

public sealed record MLDsaKeyPair(byte[] PrivateKey, byte[] PublicKey);

/// <summary>Replaceable source of FIPS 204 primitives; no ML-DSA mathematics is implemented here.</summary>
public interface IMLDsaProvider
{
    string Name { get; }
    bool IsSupported(MLDsaParameterSet parameterSet);
    int PublicKeyLength(MLDsaParameterSet parameterSet);
    int PrivateKeyLength(MLDsaParameterSet parameterSet);
    int SignatureLength(MLDsaParameterSet parameterSet);
    MLDsaKeyPair GenerateKey(MLDsaParameterSet parameterSet);
    byte[] GetPublicKey(byte[] privateKey, MLDsaParameterSet parameterSet);
    byte[] Sign(byte[] privateKey, byte[] message, MLDsaParameterSet parameterSet);
    bool Verify(byte[] publicKey, byte[] message, byte[] signature, MLDsaParameterSet parameterSet);
}

public static class MLDsaProviders
{
    public const string Auto = "auto";
    public const string DotNet = "dotnet";
    public const string BouncyCastle = "bouncycastle";

    public static IMLDsaProvider Resolve(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return name switch
        {
            Auto => AutoResolve(),
            DotNet => new DotNetMLDsaProvider(),
            BouncyCastle => new BouncyCastleMLDsaProvider(),
            _ => throw new VdoFormatException(VdoErrorCodes.UnsupportedAlgorithm, $"Unknown ML-DSA provider: {name}"),
        };
    }

    public static IMLDsaProvider AutoResolve()
    {
        var dotNet = new DotNetMLDsaProvider();
        return dotNet.IsSupported(MLDsaParameterSet.MLDsa44) ? dotNet : new BouncyCastleMLDsaProvider();
    }
}

internal static class MLDsaProviderLengths
{
    internal static int PublicKeyLength(MLDsaParameterSet parameterSet) => parameterSet switch
    {
        MLDsaParameterSet.MLDsa44 => 1312,
        MLDsaParameterSet.MLDsa65 => 1952,
        MLDsaParameterSet.MLDsa87 => 2592,
        _ => throw new ArgumentOutOfRangeException(nameof(parameterSet)),
    };

    internal static int PrivateKeyLength(MLDsaParameterSet parameterSet) => parameterSet switch
    {
        MLDsaParameterSet.MLDsa44 => 2560,
        MLDsaParameterSet.MLDsa65 => 4032,
        MLDsaParameterSet.MLDsa87 => 4896,
        _ => throw new ArgumentOutOfRangeException(nameof(parameterSet)),
    };

    internal static int SignatureLength(MLDsaParameterSet parameterSet) => parameterSet switch
    {
        MLDsaParameterSet.MLDsa44 => 2420,
        MLDsaParameterSet.MLDsa65 => 3309,
        MLDsaParameterSet.MLDsa87 => 4627,
        _ => throw new ArgumentOutOfRangeException(nameof(parameterSet)),
    };

    internal static void RequireSupported(bool supported, MLDsaParameterSet parameterSet, string provider)
    {
        if (!supported)
        {
            throw new VdoFormatException(
                VdoErrorCodes.UnsupportedAlgorithm,
                $"ML-DSA parameter set {parameterSet} is not supported by provider {provider}.");
        }
    }
}

#pragma warning disable SYSLIB5006 // The pinned .NET 10 API is evaluated here and isolated behind IMLDsaProvider.
public sealed class DotNetMLDsaProvider : IMLDsaProvider
{
    public string Name => MLDsaProviders.DotNet;

    public bool IsSupported(MLDsaParameterSet parameterSet)
    {
        _ = Algorithm(parameterSet);
        return MLDsa.IsSupported;
    }

    public int PublicKeyLength(MLDsaParameterSet parameterSet) => MLDsaProviderLengths.PublicKeyLength(parameterSet);
    public int PrivateKeyLength(MLDsaParameterSet parameterSet) => MLDsaProviderLengths.PrivateKeyLength(parameterSet);
    public int SignatureLength(MLDsaParameterSet parameterSet) => MLDsaProviderLengths.SignatureLength(parameterSet);

    public MLDsaKeyPair GenerateKey(MLDsaParameterSet parameterSet)
    {
        RequireSupported(parameterSet);
        using var key = MLDsa.GenerateKey(Algorithm(parameterSet));
        return new MLDsaKeyPair(key.ExportMLDsaPrivateKey(), key.ExportMLDsaPublicKey());
    }

    public byte[] GetPublicKey(byte[] privateKey, MLDsaParameterSet parameterSet)
    {
        ArgumentNullException.ThrowIfNull(privateKey);
        RequireSupported(parameterSet);
        using var key = MLDsa.ImportMLDsaPrivateKey(Algorithm(parameterSet), privateKey);
        return key.ExportMLDsaPublicKey();
    }

    public byte[] Sign(byte[] privateKey, byte[] message, MLDsaParameterSet parameterSet)
    {
        ArgumentNullException.ThrowIfNull(privateKey);
        ArgumentNullException.ThrowIfNull(message);
        RequireSupported(parameterSet);
        using var key = MLDsa.ImportMLDsaPrivateKey(Algorithm(parameterSet), privateKey);
        return key.SignData(message);
    }

    public bool Verify(byte[] publicKey, byte[] message, byte[] signature, MLDsaParameterSet parameterSet)
    {
        ArgumentNullException.ThrowIfNull(publicKey);
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(signature);
        RequireSupported(parameterSet);
        using var key = MLDsa.ImportMLDsaPublicKey(Algorithm(parameterSet), publicKey);
        return key.VerifyData(message, signature);
    }

    private static MLDsaAlgorithm Algorithm(MLDsaParameterSet parameterSet) => parameterSet switch
    {
        MLDsaParameterSet.MLDsa44 => MLDsaAlgorithm.MLDsa44,
        MLDsaParameterSet.MLDsa65 => MLDsaAlgorithm.MLDsa65,
        MLDsaParameterSet.MLDsa87 => MLDsaAlgorithm.MLDsa87,
        _ => throw new ArgumentOutOfRangeException(nameof(parameterSet)),
    };

    private void RequireSupported(MLDsaParameterSet parameterSet) =>
        MLDsaProviderLengths.RequireSupported(IsSupported(parameterSet), parameterSet, Name);
}
#pragma warning restore SYSLIB5006

public sealed class BouncyCastleMLDsaProvider : IMLDsaProvider
{
    public string Name => MLDsaProviders.BouncyCastle;
    public bool IsSupported(MLDsaParameterSet parameterSet)
    {
        _ = Parameters(parameterSet);
        return true;
    }

    public int PublicKeyLength(MLDsaParameterSet parameterSet) => MLDsaProviderLengths.PublicKeyLength(parameterSet);
    public int PrivateKeyLength(MLDsaParameterSet parameterSet) => MLDsaProviderLengths.PrivateKeyLength(parameterSet);
    public int SignatureLength(MLDsaParameterSet parameterSet) => MLDsaProviderLengths.SignatureLength(parameterSet);

    public MLDsaKeyPair GenerateKey(MLDsaParameterSet parameterSet)
    {
        var parameters = Parameters(parameterSet);
        var generator = new MLDsaKeyPairGenerator();
        generator.Init(new MLDsaKeyGenerationParameters(new SecureRandom(), parameters));
        var pair = generator.GenerateKeyPair();
        var privateKey = (MLDsaPrivateKeyParameters)pair.Private;
        return new MLDsaKeyPair(privateKey.GetEncoded(), privateKey.GetPublicKey().GetEncoded());
    }

    public byte[] GetPublicKey(byte[] privateKey, MLDsaParameterSet parameterSet)
    {
        ArgumentNullException.ThrowIfNull(privateKey);
        return MLDsaPrivateKeyParameters.FromEncoding(Parameters(parameterSet), privateKey).GetPublicKey().GetEncoded();
    }

    public byte[] Sign(byte[] privateKey, byte[] message, MLDsaParameterSet parameterSet)
    {
        ArgumentNullException.ThrowIfNull(privateKey);
        ArgumentNullException.ThrowIfNull(message);
        var parameters = Parameters(parameterSet);
        var signer = new MLDsaSigner(parameters, deterministic: true);
        signer.Init(true, MLDsaPrivateKeyParameters.FromEncoding(parameters, privateKey));
        signer.BlockUpdate(message, 0, message.Length);
        return signer.GenerateSignature();
    }

    public bool Verify(byte[] publicKey, byte[] message, byte[] signature, MLDsaParameterSet parameterSet)
    {
        ArgumentNullException.ThrowIfNull(publicKey);
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(signature);
        var parameters = Parameters(parameterSet);
        var verifier = new MLDsaSigner(parameters, deterministic: true);
        verifier.Init(false, MLDsaPublicKeyParameters.FromEncoding(parameters, publicKey));
        verifier.BlockUpdate(message, 0, message.Length);
        return verifier.VerifySignature(signature);
    }

    private static MLDsaParameters Parameters(MLDsaParameterSet parameterSet) => parameterSet switch
    {
        MLDsaParameterSet.MLDsa44 => MLDsaParameters.ml_dsa_44,
        MLDsaParameterSet.MLDsa65 => MLDsaParameters.ml_dsa_65,
        MLDsaParameterSet.MLDsa87 => MLDsaParameters.ml_dsa_87,
        _ => throw new ArgumentOutOfRangeException(nameof(parameterSet)),
    };
}
