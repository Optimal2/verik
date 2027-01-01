// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Security.Cryptography;
using System.Text.Json;
using Vdo.Core;
using Vdo.Crypto;
using Vdo.Register.ScooterCoin;

namespace Vdo.Service;

internal sealed record ServiceKeyMaterial(
    VdoTrustArchive TrustArchive,
    PrivateKeyFile Exporter,
    string? DevelopmentDirectory)
{
    internal static ServiceKeyMaterial Load(IConfiguration configuration, bool generateDevelopmentKeys)
    {
        var signingProfile = ServiceSigningProfile.Load(configuration);
        if (generateDevelopmentKeys)
        {
            return DevelopmentKeyGenerator.Generate(configuration, signingProfile);
        }

        var trustPath = RequiredPath(configuration, "Security:TrustArchivePath");
        var exporterPath = RequiredPath(configuration, "Security:ExportPrivateKeyPath");
        var archive = VdoTrustArchiveJson.Deserialize(ReadLimitedFile(trustPath, 1024 * 1024));
        var exporter = ReadPrivateKey(exporterPath);
        if (signingProfile.Hybrid)
        {
            var mlDsaPath = configuration["Security:MLDsaPrivateKeyPath"];
            if (string.IsNullOrWhiteSpace(mlDsaPath))
            {
                throw ConfigurationError(
                    "VDO_CONFIG_MLDSA_KEY_REQUIRED",
                    "Security:MLDsaPrivateKeyPath is required when the hybrid signature profile is enabled.");
            }

            if (exporter.Reference.Suite != VdoConstants.Ed25519 || exporter.PrivateKey.Length != HybridSignatureProfile.Ed25519PrivateKeyLength)
            {
                throw ConfigurationError("VDO_CONFIG_HYBRID_CLASSICAL_KEY_INVALID", "The hybrid profile requires a separate Ed25519 exporter key.");
            }

            var mlDsa = ReadMLDsaPrivateKey(mlDsaPath, signingProfile.RequireProvider());
            exporter = new PrivateKeyFile(
                HybridSignatureProfile.CreateKeyReference(
                    Base64Url.Decode(exporter.Reference.PublicKey, VdoErrorCodes.InvalidObject),
                    mlDsa.PublicKey),
                HybridSignatureProfile.CombinePrivateKeys(exporter.PrivateKey, mlDsa.PrivateKey));
        }
        else if (exporter.Reference.Suite == VdoConstants.Ed25519MLDsa44V1)
        {
            throw ConfigurationError(
                "VDO_CONFIG_HYBRID_ACTIVATION_REQUIRED",
                "A hybrid exporter key requires Security:SignatureProfile=ed25519-mldsa44-v1 and a separate ML-DSA key file.");
        }

        RequireTrustedKey(archive, exporter.Reference, VdoTrustRoles.Exporter, "VDO_CONFIG_EXPORT_KEY_UNTRUSTED");
        return new ServiceKeyMaterial(archive, exporter, null);
    }

    internal static PrivateKeyFile ReadPrivateKey(string path)
    {
        try
        {
            using var document = JsonDocument.Parse(ReadLimitedFile(path, 16 * 1024), new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 8,
            });
            var root = document.RootElement;
            var fields = new[] { "format", "suite", "key_id", "public_key", "private_key" };
            if (root.ValueKind != JsonValueKind.Object ||
                root.EnumerateObject().Select(property => property.Name).Order().SequenceEqual(fields.Order()) is false)
            {
                throw ConfigurationError("VDO_CONFIG_PRIVATE_KEY_INVALID", "A private key file has an invalid schema.");
            }

            if (String(root, "format") != "vdo-service-private-key-v1")
            {
                throw ConfigurationError("VDO_CONFIG_PRIVATE_KEY_INVALID", "A private key file has an unsupported format.");
            }

            var reference = new KeyReference(String(root, "key_id"), String(root, "suite"), String(root, "public_key"));
            var privateKey = Base64Url.Decode(String(root, "private_key"), VdoErrorCodes.InvalidObject);
            var publicKey = Base64Url.Decode(reference.PublicKey, VdoErrorCodes.InvalidObject);
            var suite = VdoSignatureSuiteRegistry.Default.Get(reference.Suite);
            if (publicKey.Length != suite.PublicKeyLength || reference.KeyId != VdoKeyIds.FromPublicKey(publicKey) || privateKey.Length == 0)
            {
                throw ConfigurationError("VDO_CONFIG_PRIVATE_KEY_INVALID", "A private key file has inconsistent key material.");
            }

            return new PrivateKeyFile(reference, privateKey);
        }
        catch (ServiceConfigurationException)
        {
            throw;
        }
        catch (Exception exception) when (exception is JsonException or VdoFormatException or FormatException or ArgumentException)
        {
            throw ConfigurationError("VDO_CONFIG_PRIVATE_KEY_INVALID", "A private key file could not be parsed.");
        }
    }

    private static MLDsaPrivateKeyFile ReadMLDsaPrivateKey(string path, IMLDsaProvider provider)
    {
        const string errorCode = "VDO_CONFIG_MLDSA_KEY_INVALID";
        try
        {
            using var document = JsonDocument.Parse(ReadLimitedFile(path, 16 * 1024), new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 8,
            });
            var root = document.RootElement;
            var fields = new[] { "format", "parameter_set", "public_key", "private_key" };
            if (root.ValueKind != JsonValueKind.Object ||
                root.EnumerateObject().Select(property => property.Name).Order().SequenceEqual(fields.Order()) is false ||
                MLDsaString(root, "format", errorCode) != "vdo-mldsa-private-key-v1" ||
                MLDsaString(root, "parameter_set", errorCode) != "ml-dsa-44")
            {
                throw ConfigurationError(errorCode, "The ML-DSA private key file has an invalid schema or parameter set.");
            }

            var publicKey = Base64Url.Decode(MLDsaString(root, "public_key", errorCode), VdoErrorCodes.InvalidObject);
            var privateKey = Base64Url.Decode(MLDsaString(root, "private_key", errorCode), VdoErrorCodes.InvalidObject);
            if (publicKey.Length != HybridSignatureProfile.MLDsa44PublicKeyLength ||
                privateKey.Length != HybridSignatureProfile.MLDsa44PrivateKeyLength ||
                !CryptographicOperations.FixedTimeEquals(
                    provider.GetPublicKey(privateKey, MLDsaParameterSet.MLDsa44), publicKey))
            {
                throw ConfigurationError(errorCode, "The ML-DSA private key file has inconsistent key material.");
            }

            return new MLDsaPrivateKeyFile(publicKey, privateKey);
        }
        catch (ServiceConfigurationException)
        {
            throw;
        }
        catch (Exception exception) when (exception is JsonException or VdoFormatException or FormatException or ArgumentException or InvalidOperationException)
        {
            throw ConfigurationError(errorCode, "The ML-DSA private key file could not be parsed or used.");
        }
    }

    private static string MLDsaString(JsonElement value, string name, string errorCode)
    {
        var element = value.GetProperty(name);
        if (element.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(element.GetString()))
        {
            throw ConfigurationError(errorCode, "The ML-DSA private key file contains an invalid string field.");
        }

        return element.GetString()!;
    }

    internal static void RequireTrustedKey(
        VdoTrustArchive archive,
        KeyReference reference,
        string role,
        string errorCode)
    {
        var trusted = archive.Keys.Any(key =>
            key.Role == role && key.KeyId == reference.KeyId && key.Suite == reference.Suite && key.PublicKey == reference.PublicKey);
        if (!trusted)
        {
            throw ConfigurationError(errorCode, $"The configured {role} key is not present in the trust archive.");
        }
    }

    internal static void RequireExplicitHybridActivation(IConfiguration configuration, KeyReference reference)
    {
        if (reference.Suite == VdoConstants.Ed25519MLDsa44V1 &&
            configuration["Security:SignatureProfile"] != VdoConstants.Ed25519MLDsa44V1)
        {
            throw ConfigurationError(
                "VDO_CONFIG_HYBRID_ACTIVATION_REQUIRED",
                "A hybrid register or anchoring key requires Security:SignatureProfile=ed25519-mldsa44-v1.");
        }
    }

    internal static string RequiredPath(IConfiguration configuration, string key)
    {
        var path = configuration[key];
        if (string.IsNullOrWhiteSpace(path))
        {
            throw ConfigurationError("VDO_CONFIG_KEY_PATH_REQUIRED", $"Configuration value {key} is required unless --dev-keys is used.");
        }

        return path;
    }

    internal static byte[] ReadLimitedFile(string path, int maximumBytes)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length is 0 || stream.Length > maximumBytes)
            {
                throw ConfigurationError("VDO_CONFIG_FILE_INVALID", "A configured key or trust file is empty or too large.");
            }

            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            return buffer.ToArray();
        }
        catch (ServiceConfigurationException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw ConfigurationError("VDO_CONFIG_FILE_UNAVAILABLE", "A configured key or trust file cannot be read.");
        }
    }

    private static string String(JsonElement value, string name)
    {
        var element = value.GetProperty(name);
        if (element.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(element.GetString()))
        {
            throw ConfigurationError("VDO_CONFIG_PRIVATE_KEY_INVALID", "A private key file contains an invalid string field.");
        }

        return element.GetString()!;
    }

    private static ServiceConfigurationException ConfigurationError(string code, string message) => new(code, message);
}

internal sealed record ServiceSigningProfile(bool Hybrid, IMLDsaProvider? Provider)
{
    internal IMLDsaProvider RequireProvider() =>
        Provider ?? throw new InvalidOperationException("An ML-DSA provider is available only when the hybrid profile is active.");

    internal static ServiceSigningProfile Load(IConfiguration configuration)
    {
        var name = configuration["Security:SignatureProfile"] ?? "classical";
        var hybrid = name switch
        {
            "classical" => false,
            VdoConstants.Ed25519MLDsa44V1 => true,
            _ => throw new ServiceConfigurationException(
                "VDO_CONFIG_SIGNATURE_PROFILE_UNKNOWN",
                "Security:SignatureProfile must be classical or ed25519-mldsa44-v1."),
        };
        if (!hybrid)
        {
            return new ServiceSigningProfile(false, null);
        }

        var providerName = configuration["Security:MLDsaProvider"] ?? MLDsaProviders.Auto;
        IMLDsaProvider provider;
        try
        {
            provider = MLDsaProviders.Resolve(providerName);
        }
        catch (VdoFormatException exception)
        {
            throw new ServiceConfigurationException("VDO_CONFIG_MLDSA_PROVIDER_UNKNOWN", exception.Message);
        }

        if (!provider.IsSupported(MLDsaParameterSet.MLDsa44))
        {
            throw new ServiceConfigurationException(
                "VDO_CONFIG_MLDSA_PROVIDER_UNSUPPORTED",
                $"The configured ML-DSA provider '{provider.Name}' does not support ML-DSA-44 on this platform.");
        }

        return new ServiceSigningProfile(true, provider);
    }
}

internal sealed record MLDsaPrivateKeyFile(byte[] PublicKey, byte[] PrivateKey);

internal sealed record PrivateKeyFile(KeyReference Reference, byte[] PrivateKey);

internal static class DevelopmentKeyGenerator
{
    private static readonly JsonSerializerOptions PrivateKeyJson = new() { WriteIndented = true };
    private static readonly DateTimeOffset ValidFrom = VdoTime.Parse("2020-01-01T00:00:00.000Z");
    private static readonly DateTimeOffset ValidTo = VdoTime.Parse("2035-01-01T00:00:00.000Z");

    internal static ServiceKeyMaterial Generate(IConfiguration configuration, ServiceSigningProfile signingProfile)
    {
        var adapter = configuration["Register:Adapter"] ?? "memory";
        string network;
        string registerKeyConfiguration;
        switch (adapter)
        {
            case "memory":
                network = configuration["Register:Memory:Network"] ?? "synthetic-memory-local";
                registerKeyConfiguration = "Register:Memory:PrivateKeyPath";
                break;
            case "postgresql":
                network = configuration["Register:PostgreSql:Network"] ?? Guid.NewGuid().ToString("D");
                configuration["Register:PostgreSql:Network"] = network;
                registerKeyConfiguration = "Register:PostgreSql:PrivateKeyPath";
                break;
            case "fabric":
                network = FabricAdapterRegistration.ConfiguredNetwork(configuration);
                registerKeyConfiguration = "Register:Fabric:PrivateKeyPath";
                break;
            case "scootercoin":
                network = ScooterCoinChainOptions.SimnetChainId;
                registerKeyConfiguration = "Register:ScooterCoin:PrivateKeyPath";
                break;
            default:
                throw new ServiceConfigurationException("VDO_CONFIG_REGISTER_ADAPTER_UNKNOWN", "The selected adapter cannot use development keys.");
        }

        var parent = configuration["Development:KeyDirectory"];
        if (string.IsNullOrWhiteSpace(parent))
        {
            parent = Path.Combine(Path.GetTempPath(), "vdo-dev-keys");
        }

        var directory = Path.Combine(parent, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var issuer = GenerateKey(signingProfile);
        var ownerA = GenerateKey(signingProfile);
        var ownerB = GenerateKey(signingProfile);
        var ownerC = GenerateKey(signingProfile);
        var register = GenerateClassicalKey();
        var exporter = GenerateKey(signingProfile);
        var anchoringEnabled = adapter == "postgresql" &&
            bool.TryParse(configuration["Register:PostgreSql:Anchoring:Enabled"], out var enabled) && enabled;
        var anchorNetwork = configuration["Register:PostgreSql:Anchoring:Backend"] == "rpc"
            ? configuration["Register:ScooterCoinRpc:ExpectedChainName"] ?? "regtest"
            : ScooterCoinChainOptions.SimnetChainId;
        var anchor = anchoringEnabled ? GenerateClassicalKey() : null;
        WritePrivateKey(directory, "issuer", issuer);
        WritePrivateKey(directory, "owner-a", ownerA);
        WritePrivateKey(directory, "owner-b", ownerB);
        WritePrivateKey(directory, "owner-c", ownerC);
        WritePrivateKey(directory, "register", register);
        WritePrivateKey(directory, "exporter", exporter);
        var trustedKeys = new List<VdoTrustedKey>
        {
            Trusted(issuer.Reference, VdoTrustRoles.Issuer, "*"),
            Trusted(ownerA.Reference, VdoTrustRoles.Owner, "*"),
            Trusted(ownerB.Reference, VdoTrustRoles.Owner, "*"),
            Trusted(ownerC.Reference, VdoTrustRoles.Owner, "*"),
            Trusted(register.Reference, VdoTrustRoles.Register, network),
            Trusted(exporter.Reference, VdoTrustRoles.Exporter, "*"),
        };
        if (anchor is not null)
        {
            WritePrivateKey(directory, "anchor", anchor);
            trustedKeys.Add(Trusted(anchor.Reference, VdoTrustRoles.Register, anchorNetwork));
            configuration["Register:PostgreSql:Anchoring:PrivateKeyPath"] = Path.Combine(directory, "anchor.private.json");
        }

        var archive = new VdoTrustArchive(1, trustedKeys);
        File.WriteAllBytes(Path.Combine(directory, "trust-archive.json"), VdoTrustArchiveJson.Serialize(archive, indented: true));
        configuration[registerKeyConfiguration] = Path.Combine(directory, "register.private.json");
        return new ServiceKeyMaterial(archive, exporter, directory);
    }

    private static PrivateKeyFile GenerateKey(ServiceSigningProfile signingProfile)
    {
        if (!signingProfile.Hybrid)
        {
            return GenerateClassicalKey();
        }

        var ed25519Private = RandomNumberGenerator.GetBytes(HybridSignatureProfile.Ed25519PrivateKeyLength);
        var ed25519Public = new Org.BouncyCastle.Crypto.Parameters.Ed25519PrivateKeyParameters(ed25519Private)
            .GeneratePublicKey().GetEncoded();
        var mlDsa = signingProfile.RequireProvider().GenerateKey(MLDsaParameterSet.MLDsa44);
        return new PrivateKeyFile(
            HybridSignatureProfile.CreateKeyReference(ed25519Public, mlDsa.PublicKey),
            HybridSignatureProfile.CombinePrivateKeys(ed25519Private, mlDsa.PrivateKey));
    }

    private static PrivateKeyFile GenerateClassicalKey()
    {
        using var algorithm = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var parameters = algorithm.ExportParameters(includePrivateParameters: true);
        var publicKey = new byte[65];
        publicKey[0] = 4;
        parameters.Q.X!.CopyTo(publicKey, 1);
        parameters.Q.Y!.CopyTo(publicKey, 33);
        var reference = VdoSignatureSuiteRegistry.Default
            .Get(VdoConstants.EcdsaSecp256r1Sha256)
            .CreateKeyReference(publicKey);
        return new PrivateKeyFile(reference, parameters.D!);
    }

    private static VdoTrustedKey Trusted(KeyReference key, string role, string network) => new(
        key.KeyId,
        key.Suite,
        key.PublicKey,
        role,
        network,
        ValidFrom,
        ValidTo,
        null);

    private static void WritePrivateKey(string directory, string name, PrivateKeyFile key)
    {
        if (key.Reference.Suite == VdoConstants.Ed25519MLDsa44V1)
        {
            var publicParts = HybridSignatureProfile.SplitPublicKey(Base64Url.Decode(key.Reference.PublicKey));
            var privateParts = HybridSignatureProfile.SplitPrivateKey(key.PrivateKey);
            var classical = VdoSignatureSuiteRegistry.Default.Get(VdoConstants.Ed25519).CreateKeyReference(publicParts.Ed25519);
            WritePrivateKey(directory, name, new PrivateKeyFile(classical, privateParts.Ed25519));
            var mlDsaBody = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["format"] = "vdo-mldsa-private-key-v1",
                ["parameter_set"] = "ml-dsa-44",
                ["public_key"] = Base64Url.Encode(publicParts.MLDsa44),
                ["private_key"] = Base64Url.Encode(privateParts.MLDsa44),
            };
            File.WriteAllBytes(
                Path.Combine(directory, name + ".mldsa.private.json"),
                JsonSerializer.SerializeToUtf8Bytes(mlDsaBody, PrivateKeyJson));
            return;
        }

        var body = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["format"] = "vdo-service-private-key-v1",
            ["suite"] = key.Reference.Suite,
            ["key_id"] = key.Reference.KeyId,
            ["public_key"] = key.Reference.PublicKey,
            ["private_key"] = Base64Url.Encode(key.PrivateKey),
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(body, PrivateKeyJson);
        File.WriteAllBytes(Path.Combine(directory, name + ".private.json"), bytes);
    }
}
