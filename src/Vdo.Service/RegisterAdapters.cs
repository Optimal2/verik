// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Globalization;
using ScooterCoinSim;
using Vdo.Core;
using Vdo.Crypto;
using Vdo.Register.Abstractions;
using Vdo.Register.Fabric;
using Vdo.Register.Memory;
using Vdo.Register.PostgreSql;
using Vdo.Register.ScooterCoin;

namespace Vdo.Service;

internal sealed record RegisterAdapterDescriptor(
    string Adapter,
    string Track,
    string Network,
    string ProtocolVersion,
    string FinalityRule,
    bool Persistent);

internal interface IRegisterAdapterRegistration
{
    string Name { get; }

    RegisterAdapterDescriptor Register(IServiceCollection services, IConfiguration configuration);
}

internal static class RegisterAdapterCatalog
{
    private static readonly IRegisterAdapterRegistration[] Registrations =
        [new MemoryAdapterRegistration(), new PostgreSqlAdapterRegistration(), new FabricAdapterRegistration(), new ScooterCoinAdapterRegistration()];

    internal static IRegisterAdapterRegistration Select(IConfiguration configuration)
    {
        var name = configuration["Register:Adapter"] ?? "memory";
        return Registrations.SingleOrDefault(item => item.Name == name) ?? throw new ServiceConfigurationException(
            "VDO_CONFIG_REGISTER_ADAPTER_UNKNOWN",
            "Register:Adapter must be exactly one of memory, postgresql, fabric or scootercoin.");
    }
}

internal sealed class MemoryAdapterRegistration : IRegisterAdapterRegistration
{
    public string Name => "memory";

    public RegisterAdapterDescriptor Register(IServiceCollection services, IConfiguration configuration)
    {
        var network = configuration["Register:Memory:Network"] ?? "synthetic-memory-local";
        if (string.IsNullOrWhiteSpace(network))
        {
            throw new ServiceConfigurationException("VDO_CONFIG_MEMORY_NETWORK_REQUIRED", "Register:Memory:Network must not be empty.");
        }

        _ = services.AddConfiguredSignatures(configuration, "Memory", network);
        services.AddSingleton<MemoryRegister>(provider => new MemoryRegister(
            network,
            provider.GetRequiredService<ISignatureVerifier>(),
            provider.GetRequiredService<IReceiptSigner>(),
            provider.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IRegister>(provider => provider.GetRequiredService<MemoryRegister>());
        return new RegisterAdapterDescriptor(
            Name,
            "memory",
            network,
            MemoryRegister.ProtocolVersion,
            "Immediate in-process commit; synthetic test guarantee only; no persistence.",
            false);
    }
}

internal sealed class PostgreSqlAdapterRegistration : IRegisterAdapterRegistration
{
    public string Name => "postgresql";

    public RegisterAdapterDescriptor Register(IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = Required(configuration, "Register:PostgreSql:ConnectionString");
        var network = Required(configuration, "Register:PostgreSql:Network");
        if (!Guid.TryParseExact(network, "D", out var networkId) || networkId.ToString("D") != network)
        {
            throw new ServiceConfigurationException(
                "VDO_CONFIG_POSTGRESQL_NETWORK_INVALID",
                "Register:PostgreSql:Network must be a lowercase canonical installation UUID.");
        }

        _ = services.AddConfiguredSignatures(configuration, "PostgreSql", network);
        var options = new PostgreSqlRegisterOptions
        {
            MaxWriteAttempts = Integer(configuration, "Register:PostgreSql:MaxWriteAttempts", 4),
            RetryBaseDelay = TimeSpan.FromMilliseconds(Integer(configuration, "Register:PostgreSql:RetryBaseDelayMilliseconds", 25)),
            CommandTimeoutSeconds = Integer(configuration, "Register:PostgreSql:CommandTimeoutSeconds", 30),
        };
        if (options.MaxWriteAttempts is < 1 or > 8 ||
            options.RetryBaseDelay < TimeSpan.Zero || options.RetryBaseDelay > TimeSpan.FromSeconds(10) ||
            options.CommandTimeoutSeconds is < 1 or > 300)
        {
            throw new ServiceConfigurationException(
                "VDO_CONFIG_POSTGRESQL_OPTION_INVALID",
                "PostgreSQL write attempts, retry delay and command timeout must be within the adapter's documented bounds.");
        }

        services.AddSingleton<PostgreSqlRegister>(provider => new PostgreSqlRegister(
            connectionString,
            network,
            provider.GetRequiredService<ISignatureVerifier>(),
            provider.GetRequiredService<IReceiptSigner>(),
            options,
            provider.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IRegister>(provider => provider.GetRequiredService<PostgreSqlRegister>());
        PostgreSqlAnchoringRegistration.Register(services, configuration, connectionString, network);
        return new RegisterAdapterDescriptor(
            Name,
            "postgresql",
            network,
            PostgreSqlRegister.ProtocolVersion,
            "A serializable transaction is committed and readable in the same authoritative database; replication and disaster recovery are separate guarantees.",
            true);
    }

    private static string Required(IConfiguration configuration, string key)
    {
        var value = configuration[key];
        return !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new ServiceConfigurationException("VDO_CONFIG_POSTGRESQL_SETTING_REQUIRED", $"Configuration value {key} is required for PostgreSQL.");
    }

    private static int Integer(IConfiguration configuration, string key, int defaultValue)
    {
        var value = configuration[key];
        if (string.IsNullOrWhiteSpace(value))
        {
            return defaultValue;
        }

        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
        {
            throw new ServiceConfigurationException("VDO_CONFIG_POSTGRESQL_OPTION_INVALID", $"Configuration value {key} must be a non-negative integer.");
        }

        return parsed;
    }
}

internal sealed class ScooterCoinAdapterRegistration : IRegisterAdapterRegistration
{
    public string Name => "scootercoin";

    public RegisterAdapterDescriptor Register(IServiceCollection services, IConfiguration configuration)
    {
        string backend = configuration["Register:ScooterCoin:Backend"] ?? "simulator";
        if (backend == "rpc")
        {
            return ScooterCoinRpcAdapterRegistration.Register(services, configuration);
        }

        if (backend != "simulator")
        {
            throw new ServiceConfigurationException(
                "VDO_CONFIG_SCOOTERCOIN_BACKEND_UNKNOWN",
                "Register:ScooterCoin:Backend must be exactly simulator or rpc.");
        }

        var network = ScooterCoinChainOptions.SimnetChainId;
        _ = services.AddConfiguredSignatures(configuration, "ScooterCoin", network);
        var confirmationDepth = Integer(configuration, "Register:ScooterCoin:RequiredConfirmationDepth", 1);
        var produceBlock = Boolean(configuration, "Register:ScooterCoin:ProduceBlockOnSubmit", true);
        var initialBlockTime = Long(configuration, "Register:ScooterCoin:InitialBlockTime", 1);
        if (confirmationDepth < 1)
        {
            throw new ServiceConfigurationException(
                "VDO_CONFIG_SCOOTERCOIN_OPTION_INVALID",
                "Register:ScooterCoin:RequiredConfirmationDepth must be positive.");
        }

        services.AddSingleton<SimulatedChain>(_ => new SimulatedChain(network));
        services.AddSingleton<SimulatedScooterCoinChain>(provider => new SimulatedScooterCoinChain(
            provider.GetRequiredService<SimulatedChain>(),
            produceBlock,
            initialBlockTime));
        services.AddSingleton<ScooterCoinRegister>(provider =>
        {
            var chain = provider.GetRequiredService<SimulatedChain>();
            var boundary = provider.GetRequiredService<SimulatedScooterCoinChain>();
            var funding = chain.GetUnspentOutputs().Single().OutPoint;
            var options = new ScooterCoinChainOptions
            {
                InitialFundingOutPoint = new ChainOutPoint(funding.TransactionId, funding.OutputIndex),
                RequiredConfirmationDepth = confirmationDepth,
            };
            return new ScooterCoinRegister(
                boundary,
                provider.GetRequiredService<ISignatureVerifier>(),
                provider.GetRequiredService<IReceiptSigner>(),
                options,
                provider.GetRequiredService<TimeProvider>());
        });
        services.AddSingleton<IRegister>(provider => provider.GetRequiredService<ScooterCoinRegister>());
        return new RegisterAdapterDescriptor(
            Name,
            "scootercoin",
            network,
            ScooterCoinRegister.ProtocolVersion,
            "The configured confirmation depth has been reached in the local simulator; finality is operational, probabilistic and reorgable, with no persistence.",
            false);
    }

    private static int Integer(IConfiguration configuration, string key, int defaultValue)
    {
        var value = configuration[key];
        if (string.IsNullOrWhiteSpace(value))
        {
            return defaultValue;
        }

        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
        {
            throw new ServiceConfigurationException("VDO_CONFIG_SCOOTERCOIN_OPTION_INVALID", $"Configuration value {key} must be a non-negative integer.");
        }

        return parsed;
    }

    private static long Long(IConfiguration configuration, string key, long defaultValue)
    {
        var value = configuration[key];
        if (string.IsNullOrWhiteSpace(value))
        {
            return defaultValue;
        }

        if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
        {
            throw new ServiceConfigurationException("VDO_CONFIG_SCOOTERCOIN_OPTION_INVALID", $"Configuration value {key} must be a non-negative integer.");
        }

        return parsed;
    }

    private static bool Boolean(IConfiguration configuration, string key, bool defaultValue)
    {
        var value = configuration[key];
        if (string.IsNullOrWhiteSpace(value))
        {
            return defaultValue;
        }

        if (!bool.TryParse(value, out var parsed))
        {
            throw new ServiceConfigurationException("VDO_CONFIG_SCOOTERCOIN_OPTION_INVALID", $"Configuration value {key} must be true or false.");
        }

        return parsed;
    }
}

internal static class AdapterRegistrationExtensions
{
    internal static PrivateKeyFile AddConfiguredSignatures(
        this IServiceCollection services,
        IConfiguration configuration,
        string adapterName,
        string network)
    {
        var keyPath = ServiceKeyMaterial.RequiredPath(configuration, $"Register:{adapterName}:PrivateKeyPath");
        var key = ServiceKeyMaterial.ReadPrivateKey(keyPath);
        ServiceKeyMaterial.RequireExplicitHybridActivation(configuration, key.Reference);
        var archive = VdoTrustArchiveJson.Deserialize(ServiceKeyMaterial.ReadLimitedFile(
            ServiceKeyMaterial.RequiredPath(configuration, "Security:TrustArchivePath"),
            1024 * 1024));
        ServiceKeyMaterial.RequireTrustedKey(archive, key.Reference, VdoTrustRoles.Register, "VDO_CONFIG_REGISTER_KEY_UNTRUSTED");
        var signatures = new CryptoRegisterSignatures(key);
        services.AddSingleton<ISignatureVerifier>(signatures);
        services.AddSingleton<IReceiptSigner>(signatures);
        return key;
    }
}

internal sealed class CryptoRegisterSignatures(PrivateKeyFile key) : ISignatureVerifier, IReceiptSigner
{
    private readonly VdoSigner _signer = new();
    private readonly VdoVerifier _verifier = new();

    public string Suite => key.Reference.Suite;

    public string KeyId => key.Reference.KeyId;

    public Signature Sign(ReadOnlySpan<byte> preimage) =>
        _signer.SignPreimage(preimage.ToArray(), key.Reference, key.PrivateKey);

    public bool Verify(KeyReference reference, Signature signature, ReadOnlySpan<byte> preimage) =>
        _verifier.VerifyPreimage(preimage.ToArray(), reference, signature).IsValid;
}
