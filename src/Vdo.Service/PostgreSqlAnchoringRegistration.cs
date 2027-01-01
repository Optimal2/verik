// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Globalization;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ScooterCoinSim;
using Vdo.Core;
using Vdo.Crypto;
using Vdo.Register.Abstractions;
using Vdo.Register.PostgreSql;
using Vdo.Register.ScooterCoin;
using Vdo.Register.ScooterCoin.Node;

namespace Vdo.Service;

internal static class PostgreSqlAnchoringRegistration
{
    private const string Root = "Register:PostgreSql:Anchoring:";

    internal static void Register(
        IServiceCollection services,
        IConfiguration configuration,
        string connectionString,
        string network)
    {
        if (!Boolean(configuration, Root + "Enabled", false))
        {
            return;
        }

        var backend = configuration[Root + "Backend"] ?? "simulator";
        if (backend is not ("simulator" or "rpc"))
        {
            throw Invalid("VDO_CONFIG_POSTGRESQL_ANCHORING_BACKEND_UNKNOWN", "PostgreSQL anchoring backend must be simulator or rpc.");
        }

        ScooterCoinRpcOptions? rpcOptions = backend == "rpc"
            ? ScooterCoinRpcAdapterRegistration.ReadOptions(configuration)
            : null;
        var chainNetwork = rpcOptions?.ExpectedChainName ?? ScooterCoinChainOptions.SimnetChainId;
        var keyPath = ServiceKeyMaterial.RequiredPath(configuration, Root + "PrivateKeyPath");
        var key = ServiceKeyMaterial.ReadPrivateKey(keyPath);
        ServiceKeyMaterial.RequireExplicitHybridActivation(configuration, key.Reference);
        var archive = VdoTrustArchiveJson.Deserialize(ServiceKeyMaterial.ReadLimitedFile(
            ServiceKeyMaterial.RequiredPath(configuration, "Security:TrustArchivePath"), 1024 * 1024));
        ServiceKeyMaterial.RequireTrustedKey(
            archive, key.Reference, VdoTrustRoles.Register, "VDO_CONFIG_POSTGRESQL_ANCHORING_KEY_UNTRUSTED");
        var trusted = archive.Keys.Single(item => item.KeyId == key.Reference.KeyId);
        if (trusted.Network != chainNetwork)
        {
            throw new ServiceConfigurationException(
                "VDO_CONFIG_POSTGRESQL_ANCHORING_KEY_NETWORK_INVALID",
                "The PostgreSQL anchoring key must be trusted as register for the selected chain network.");
        }

        var signatures = new CryptoRegisterSignatures(key);
        var options = new PostgreSqlAnchoringOptions
        {
            BatchSize = Integer(configuration, Root + "BatchSize", 1_000),
            CommandTimeoutSeconds = Integer(configuration, "Register:PostgreSql:CommandTimeoutSeconds", 30),
        };
        if (options.BatchSize is < 1 or > PostgreSqlAnchorMerkle.MaxBatchSize ||
            options.CommandTimeoutSeconds is < 1 or > 300)
        {
            throw Invalid(
                "VDO_CONFIG_POSTGRESQL_ANCHORING_OPTION_INVALID",
                "Anchoring batch size and command timeout must be within the adapter's documented bounds.");
        }

        var simulator = backend == "simulator"
            ? new PostgreSqlAnchoringRuntime.SimulatorOptions(
                Boolean(configuration, Root + "ProduceBlockOnSubmit", true),
                Long(configuration, Root + "InitialBlockTime", 1),
                Integer(configuration, Root + "RequiredConfirmationDepth", 1))
            : null;
        if (simulator is not null && simulator.RequiredConfirmationDepth < 1)
        {
            throw Invalid(
                "VDO_CONFIG_POSTGRESQL_ANCHORING_OPTION_INVALID",
                "Anchoring confirmation depth must be positive.");
        }

        var pollInterval = Integer(configuration, Root + "PollIntervalMilliseconds", 1_000);
        if (pollInterval is < 100 or > 60_000)
        {
            throw Invalid("VDO_CONFIG_POSTGRESQL_ANCHORING_OPTION_INVALID", "Anchoring poll interval must be between 100 and 60,000 milliseconds.");
        }

        services.AddSingleton(signatures);
        if (rpcOptions is not null)
        {
            services.TryAddSingleton<HttpClient>(_ => new HttpClient());
        }

        services.AddSingleton(provider => new PostgreSqlAnchoringRuntime(
            connectionString,
            network,
            signatures,
            options,
            TimeSpan.FromMilliseconds(pollInterval),
            simulator,
            rpcOptions,
            provider.GetService<HttpClient>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<PostgreSqlAnchoringRuntime>>()));
        services.AddSingleton<IPostgreSqlAnchorReceiptSource>(provider =>
            provider.GetRequiredService<PostgreSqlAnchoringRuntime>());
        services.AddSingleton<IHostedService>(provider => provider.GetRequiredService<PostgreSqlAnchoringRuntime>());
    }

    private static int Integer(IConfiguration configuration, string key, int defaultValue)
    {
        var value = configuration[key];
        if (string.IsNullOrWhiteSpace(value))
        {
            return defaultValue;
        }

        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : throw Invalid("VDO_CONFIG_POSTGRESQL_ANCHORING_OPTION_INVALID", $"Configuration value {key} must be a non-negative integer.");
    }

    private static long Long(IConfiguration configuration, string key, long defaultValue)
    {
        var value = configuration[key];
        if (string.IsNullOrWhiteSpace(value))
        {
            return defaultValue;
        }

        return long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : throw Invalid("VDO_CONFIG_POSTGRESQL_ANCHORING_OPTION_INVALID", $"Configuration value {key} must be a non-negative integer.");
    }

    private static bool Boolean(IConfiguration configuration, string key, bool defaultValue)
    {
        var value = configuration[key];
        if (string.IsNullOrWhiteSpace(value))
        {
            return defaultValue;
        }

        return bool.TryParse(value, out var parsed)
            ? parsed
            : throw Invalid("VDO_CONFIG_POSTGRESQL_ANCHORING_OPTION_INVALID", $"Configuration value {key} must be true or false.");
    }

    private static ServiceConfigurationException Invalid(string code, string message) => new(code, message);
}

internal sealed partial class PostgreSqlAnchoringRuntime : BackgroundService, IPostgreSqlAnchorReceiptSource
{
    private readonly string _connectionString;
    private readonly string _network;
    private readonly CryptoRegisterSignatures _signatures;
    private readonly PostgreSqlAnchoringOptions _options;
    private readonly TimeSpan _pollInterval;
    private readonly SimulatorOptions? _simulator;
    private readonly ScooterCoinRpcOptions? _rpcOptions;
    private readonly HttpClient? _httpClient;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<PostgreSqlAnchoringRuntime> _logger;
    private PostgreSqlScooterCoinAnchorer? _anchor;
    private ScooterCoinRpcChain? _rpcChain;

    internal PostgreSqlAnchoringRuntime(
        string connectionString,
        string network,
        CryptoRegisterSignatures signatures,
        PostgreSqlAnchoringOptions options,
        TimeSpan pollInterval,
        SimulatorOptions? simulator,
        ScooterCoinRpcOptions? rpcOptions,
        HttpClient? httpClient,
        TimeProvider timeProvider,
        ILogger<PostgreSqlAnchoringRuntime> logger)
    {
        _connectionString = connectionString;
        _network = network;
        _signatures = signatures;
        _options = options;
        _pollInterval = pollInterval;
        _simulator = simulator;
        _rpcOptions = rpcOptions;
        _httpClient = httpClient;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    internal PostgreSqlScooterCoinAnchorer Anchor => _anchor ?? throw new InvalidOperationException("PostgreSQL anchoring startup has not completed.");

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        IScooterCoinChain chain;
        ScooterCoinChainOptions chainOptions;
        if (_rpcOptions is not null)
        {
            try
            {
                _rpcChain = await ScooterCoinRpcChain.CreateAsync(
                    _rpcOptions, _httpClient ?? new HttpClient(), cancellationToken);
                var funding = await _rpcChain.GetWalletFundingOutPoint(cancellationToken);
                chain = _rpcChain;
                chainOptions = new ScooterCoinChainOptions
                {
                    InitialFundingOutPoint = funding,
                    ExpectedGenesisHash = _rpcOptions.ExpectedGenesisHash,
                    RequiredConfirmationDepth = _rpcOptions.RequiredConfirmationDepth,
                };
            }
            catch (ScooterCoinRpcStartupException exception)
            {
                throw new ServiceConfigurationException(
                    "VDO_CONFIG_POSTGRESQL_ANCHORING_RPC_STARTUP_REJECTED",
                    "The explicitly configured anchoring RPC startup was rejected with safe diagnostic code " + exception.ErrorCode + ".");
            }
        }
        else
        {
            var settings = _simulator!;
            var simulated = new SimulatedChain(ScooterCoinChainOptions.SimnetChainId);
            // Nothing else produces blocks in this in-process chain, so a confirmed anchor below the required depth
            // gains one block per poll. Without it a depth above 1 would leave the first batch pending forever.
            chain = new SimulatedScooterCoinChain(
                simulated,
                settings.ProduceBlockOnSubmit,
                settings.InitialBlockTime,
                advanceToConfirmationDepth: settings.RequiredConfirmationDepth);
            var funding = simulated.GetUnspentOutputs().Single().OutPoint;
            chainOptions = new ScooterCoinChainOptions
            {
                InitialFundingOutPoint = new ChainOutPoint(funding.TransactionId, funding.OutputIndex),
                RequiredConfirmationDepth = settings.RequiredConfirmationDepth,
            };
        }

        _anchor = new PostgreSqlScooterCoinAnchorer(
            _connectionString, _network, chain, _signatures, chainOptions, _options, _timeProvider);
        await base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        _rpcChain?.Dispose();
    }

    public Task<IReadOnlyList<VdoReceipt>> GetFinalReceiptsAsync(Guid objectId, CancellationToken cancellationToken = default) =>
        Anchor.GetFinalReceiptsAsync(objectId, cancellationToken);

    internal Task<PostgreSqlAnchorRunResult> RunOnceAsync(CancellationToken cancellationToken = default) =>
        Anchor.RunOnceAsync(cancellationToken);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                _ = await Anchor.RunOnceAsync(stoppingToken);
            }
            catch (RegisterException exception)
            {
                LogAnchoringFailure(_logger, exception.ErrorCode);
            }

            try
            {
                await Task.Delay(_pollInterval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "PostgreSQL ScooterCoin anchoring iteration failed with stable code {ErrorCode}")]
    private static partial void LogAnchoringFailure(ILogger logger, string errorCode);

    internal sealed record SimulatorOptions(
        bool ProduceBlockOnSubmit,
        long InitialBlockTime,
        int RequiredConfirmationDepth);
}
