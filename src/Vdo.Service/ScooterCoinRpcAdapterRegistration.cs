// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Globalization;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ScooterCoinSim;
using Vdo.Core;
using Vdo.Register.Abstractions;
using Vdo.Register.ScooterCoin;
using Vdo.Register.ScooterCoin.Node;

namespace Vdo.Service;

internal sealed class ScooterCoinRpcAdapterRegistration
{
    private const string Root = "Register:ScooterCoinRpc:";

    internal static RegisterAdapterDescriptor Register(IServiceCollection services, IConfiguration configuration)
    {
        ScooterCoinRpcOptions options = ReadOptions(configuration);
        _ = services.AddConfiguredSignatures(configuration, "ScooterCoin", options.ExpectedChainName);
        services.AddSingleton(options);
        services.TryAddSingleton<HttpClient>(_ => new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }));
        services.AddSingleton<ScooterCoinRpcOwner>();
        services.AddSingleton<IHostedService>(provider => provider.GetRequiredService<ScooterCoinRpcOwner>());
        services.AddSingleton<IRegister>(provider => provider.GetRequiredService<ScooterCoinRpcOwner>().Register);
        return new RegisterAdapterDescriptor(
            "scootercoin",
            "scootercoin",
            options.ExpectedChainName,
            ScooterCoinRegister.ProtocolVersion,
            "The configured confirmation depth and node agreement rule have been reached on the explicitly configured RPC chain; service object state is in memory and finality remains operational and reorgable.",
            false);
    }

    internal static ScooterCoinRpcOptions ReadOptions(IConfiguration configuration)
    {
        bool allowPublic = Boolean(configuration, Root + "AllowPublicRpcUrl", false);
        bool allowMainNet = Boolean(configuration, Root + "AllowMainNet", false);
        string expectedChain = Required(configuration, Root + "ExpectedChainName");
        if (expectedChain == "main" && !allowMainNet)
        {
            throw Invalid("VDO_CONFIG_SCOOTERCOIN_RPC_MAINNET_DISABLED", "The separately named main-net opt-in is not enabled.");
        }

        var allowedChains = (configuration[Root + "AllowedChainNames"] ?? "regtest")
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.Ordinal);
        if (!allowedChains.Contains(expectedChain))
        {
            throw Invalid("VDO_CONFIG_SCOOTERCOIN_RPC_CHAIN_NOT_ALLOWED", "The expected chain is not in the explicit chain allow-list.");
        }

        string expectedGenesis = Required(configuration, Root + "ExpectedGenesisHash");
        if (expectedGenesis.Length != 64 || !expectedGenesis.All(Uri.IsHexDigit))
        {
            throw Invalid("VDO_CONFIG_SCOOTERCOIN_RPC_SETTING_INVALID", "The expected genesis hash must contain 32 bytes in hexadecimal form.");
        }

        ScooterCoinRpcNodeOptions[] nodes = ReadNodes(configuration, allowPublic);
        int depth = Integer(configuration, Root + "RequiredConfirmationDepth", 1);
        int? agreement = OptionalInteger(configuration, Root + "RequiredAgreementNodes");
        int requestTimeout = Integer(configuration, Root + "RequestTimeoutMilliseconds", 10_000);
        int retryDelay = Integer(configuration, Root + "RetryDelayMilliseconds", 100);
        int readRetries = Integer(configuration, Root + "MaxReadRetries", 2);
        decimal maximumFee = RequiredDecimal(configuration, Root + "MaxAnchorFee");
        if (depth < 1 || agreement is < 1 || agreement > nodes.Length || requestTimeout < 1 ||
            retryDelay < 0 || readRetries is < 0 or > 5 || maximumFee < 0)
        {
            throw Invalid("VDO_CONFIG_SCOOTERCOIN_RPC_OPTION_INVALID", "An RPC depth, agreement, fee, timeout or retry limit is outside its permitted range.");
        }

        var options = new ScooterCoinRpcOptions
        {
            Nodes = nodes,
            ExpectedChainName = expectedChain,
            ExpectedGenesisHash = expectedGenesis,
            RequiredConfirmationDepth = depth,
            RequiredAgreementNodes = agreement,
            WalletName = nodes[0].WalletName!,
            MaxAnchorFee = maximumFee,
            AllowMainNet = allowMainNet,
            AllowPublicRpcUrl = allowPublic,
            RequestTimeout = TimeSpan.FromMilliseconds(requestTimeout),
            MaxReadRetries = readRetries,
            RetryDelay = TimeSpan.FromMilliseconds(retryDelay),
        };
        try
        {
            options.Validate();
            return options;
        }
        catch (ArgumentException)
        {
            throw Invalid("VDO_CONFIG_SCOOTERCOIN_RPC_OPTIONS_INVALID", "The combined ScooterCoin RPC options are invalid.");
        }
    }

    private static ScooterCoinRpcNodeOptions[] ReadNodes(IConfiguration configuration, bool allowPublic)
    {
        IConfigurationSection[] sections = configuration.GetSection(Root + "Nodes").GetChildren().ToArray();
        if (sections.Length == 0)
        {
            throw Invalid("VDO_CONFIG_SCOOTERCOIN_RPC_NODES_REQUIRED", "An explicit ordered RPC node list is required; no default endpoint exists.");
        }

        var indexed = new List<(int Index, IConfigurationSection Section)>();
        foreach (IConfigurationSection section in sections)
        {
            if (!int.TryParse(section.Key, NumberStyles.None, CultureInfo.InvariantCulture, out int index))
            {
                throw Invalid("VDO_CONFIG_SCOOTERCOIN_RPC_NODES_INVALID", "RPC node list indices must be non-negative integers.");
            }

            indexed.Add((index, section));
        }

        indexed.Sort((left, right) => left.Index.CompareTo(right.Index));
        if (indexed.Select(item => item.Index).Distinct().Count() != indexed.Count)
        {
            throw Invalid("VDO_CONFIG_SCOOTERCOIN_RPC_NODES_INVALID", "RPC node list indices must be unique.");
        }

        var nodes = new List<ScooterCoinRpcNodeOptions>();
        var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach ((int index, IConfigurationSection section) in indexed)
        {
            string prefix = Root + "Nodes:" + index.ToString(CultureInfo.InvariantCulture) + ":";
            string alias = Required(configuration, prefix + "Alias");
            string urlText = Required(configuration, prefix + "RpcUrl");
            string user = Required(configuration, prefix + "RpcUser");
            string password = RequiredSecret(configuration, prefix + "Password");
            string reference = Required(configuration, prefix + "CredentialsReference");
            string wallet = Required(configuration, prefix + "Wallet");
            if (alias.Length > 64 || alias.Any(char.IsControl) || !aliases.Add(alias))
            {
                throw Invalid("VDO_CONFIG_SCOOTERCOIN_RPC_NODE_INVALID", "Node aliases must be unique, printable and at most 64 characters.");
            }

            if (!Uri.TryCreate(urlText, UriKind.Absolute, out Uri? url) ||
                url.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(url.UserInfo))
            {
                throw Invalid("VDO_CONFIG_SCOOTERCOIN_RPC_NODE_URL_INVALID", "A node RPC URL must be absolute HTTP(S) without user information.");
            }

            if (!allowPublic && !ScooterCoinRpcOptions.IsLoopbackOrPrivate(url))
            {
                throw Invalid("VDO_CONFIG_SCOOTERCOIN_RPC_ADDRESS_NOT_ALLOWED", "A node RPC address must be loopback or private unless public access is explicitly allowed.");
            }

            nodes.Add(new ScooterCoinRpcNodeOptions
            {
                Alias = alias,
                RpcUrl = url,
                RpcUser = user,
                Password = password,
                CredentialsReference = reference,
                WalletName = wallet,
            });
        }

        return nodes.ToArray();
    }

    private static string Required(IConfiguration configuration, string key)
    {
        string? value = configuration[key];
        return !string.IsNullOrWhiteSpace(value)
            ? value
            : throw Invalid("VDO_CONFIG_SCOOTERCOIN_RPC_SETTING_REQUIRED", $"Configuration value {key} is required for the RPC backend.");
    }

    private static string RequiredSecret(IConfiguration configuration, string key)
    {
        string? value = configuration[key];
        return !string.IsNullOrEmpty(value)
            ? value
            : throw Invalid("VDO_CONFIG_SCOOTERCOIN_RPC_SETTING_REQUIRED", $"Configuration value {key} is required for the RPC backend.");
    }

    private static int Integer(IConfiguration configuration, string key, int defaultValue)
    {
        string? value = configuration[key];
        if (string.IsNullOrWhiteSpace(value))
        {
            return defaultValue;
        }

        return int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int parsed)
            ? parsed
            : throw Invalid("VDO_CONFIG_SCOOTERCOIN_RPC_OPTION_INVALID", $"Configuration value {key} must be an integer.");
    }

    private static int? OptionalInteger(IConfiguration configuration, string key)
    {
        string? value = configuration[key];
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int parsed)
            ? parsed
            : throw Invalid("VDO_CONFIG_SCOOTERCOIN_RPC_OPTION_INVALID", $"Configuration value {key} must be an integer.");
    }

    private static decimal RequiredDecimal(IConfiguration configuration, string key)
    {
        string value = Required(configuration, key);
        return decimal.TryParse(
            value,
            NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture,
            out decimal parsed)
            ? parsed
            : throw Invalid("VDO_CONFIG_SCOOTERCOIN_RPC_OPTION_INVALID", $"Configuration value {key} must be an invariant decimal number.");
    }

    private static bool Boolean(IConfiguration configuration, string key, bool defaultValue)
    {
        string? value = configuration[key];
        if (string.IsNullOrWhiteSpace(value))
        {
            return defaultValue;
        }

        return bool.TryParse(value, out bool parsed)
            ? parsed
            : throw Invalid("VDO_CONFIG_SCOOTERCOIN_RPC_OPTION_INVALID", $"Configuration value {key} must be true or false.");
    }

    private static ServiceConfigurationException Invalid(string code, string message) => new(code, message);
}

internal sealed class ScooterCoinRpcOwner : IHostedService, IDisposable
{
    private readonly ScooterCoinRpcOptions _options;
    private readonly HttpClient _httpClient;
    private readonly ISignatureVerifier _signatureVerifier;
    private readonly IReceiptSigner _receiptSigner;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ScooterCoinRpcChain? _chain;
    private ScooterCoinRegister? _register;

    public ScooterCoinRpcOwner(
        ScooterCoinRpcOptions options,
        HttpClient httpClient,
        ISignatureVerifier signatureVerifier,
        IReceiptSigner receiptSigner,
        TimeProvider timeProvider)
    {
        _options = options;
        _httpClient = httpClient;
        _signatureVerifier = signatureVerifier;
        _receiptSigner = receiptSigner;
        _timeProvider = timeProvider;
    }

    internal IRegister Register => _register ?? throw new InvalidOperationException("The ScooterCoin RPC startup checks have not completed.");

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_register is not null)
            {
                return;
            }

            ScooterCoinRpcChain? chain = null;
            try
            {
                chain = await ScooterCoinRpcChain.CreateAsync(_options, _httpClient, cancellationToken);
                ChainOutPoint funding = await chain.GetWalletFundingOutPoint(cancellationToken);
                var serviceChain = new ServiceScooterCoinRpcChain(chain);
                _register = new ScooterCoinRegister(
                    serviceChain,
                    _signatureVerifier,
                    _receiptSigner,
                    new ScooterCoinChainOptions
                    {
                        InitialFundingOutPoint = funding,
                        ExpectedGenesisHash = _options.ExpectedGenesisHash,
                        RequiredConfirmationDepth = _options.RequiredConfirmationDepth,
                    },
                    _timeProvider);
                _chain = chain;
            }
            catch (ScooterCoinRpcStartupException exception)
            {
                chain?.Dispose();
                throw StartupFailure(exception.ErrorCode);
            }
            catch (RegisterException exception)
            {
                chain?.Dispose();
                throw new ServiceConfigurationException(
                    exception.ErrorCode == RegisterErrorCodes.PolicyDenied
                        ? "VDO_CONFIG_SCOOTERCOIN_RPC_WALLET_UNAVAILABLE"
                        : "VDO_CONFIG_SCOOTERCOIN_RPC_NODES_UNAVAILABLE",
                    "The ScooterCoin RPC wallet or node startup check failed without exposing node credentials.");
            }
            catch
            {
                chain?.Dispose();
                throw;
            }
        }
        finally
        {
            _ = _gate.Release();
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    internal async Task<ScooterCoinRpcHealthSnapshot> GetHealth(CancellationToken cancellationToken)
    {
        ScooterCoinRpcChain chain = _chain ?? throw new InvalidOperationException("The ScooterCoin RPC startup checks have not completed.");
        return new ScooterCoinRpcHealthSnapshot(chain.LastDiagnosticCode, await chain.RefreshNodeHealth(cancellationToken));
    }

    public void Dispose()
    {
        _register?.Dispose();
        _chain?.Dispose();
        _gate.Dispose();
    }

    private static ServiceConfigurationException StartupFailure(string diagnosticCode) => new(
        diagnosticCode switch
        {
            ScooterCoinRpcDiagnosticCodes.ChainMismatch => "VDO_CONFIG_SCOOTERCOIN_RPC_CHAIN_MISMATCH",
            ScooterCoinRpcDiagnosticCodes.GenesisMismatch => "VDO_CONFIG_SCOOTERCOIN_RPC_GENESIS_MISMATCH",
            ScooterCoinRpcDiagnosticCodes.WalletMissing => "VDO_CONFIG_SCOOTERCOIN_RPC_WALLET_MISSING",
            ScooterCoinRpcDiagnosticCodes.WalletLocked => "VDO_CONFIG_SCOOTERCOIN_RPC_WALLET_LOCKED",
            _ => "VDO_CONFIG_SCOOTERCOIN_RPC_STARTUP_REJECTED",
        },
        "The ScooterCoin RPC startup validation failed with stable diagnostic code " + diagnosticCode + ".");
}

internal sealed record ScooterCoinRpcHealthSnapshot(
    string? DiagnosticCode,
    IReadOnlyList<ScooterCoinRpcNodeHealth> Nodes);

/// <summary>Preserves the register's existing object-output protocol while delegating all chain observations and broadcast to RPC.</summary>
internal sealed class ServiceScooterCoinRpcChain(ScooterCoinRpcChain inner) : IScooterCoinChain, IScooterCoinTransactionBuilder
{
    public string ChainId => inner.ChainId;

    public string GenesisHash => inner.GenesisHash;

    public Task<BuiltScooterCoinTransaction> BuildAnchor(
        ChainOutPoint fundingOutPoint,
        ChainUnspentOutput funding,
        string eventHash,
        string fundingScript,
        CancellationToken cancellationToken = default) =>
        inner.BuildAnchor(fundingOutPoint, funding, eventHash, fundingScript, cancellationToken);

    public Task<BuiltScooterCoinTransaction> BuildIssue(
        ChainOutPoint fundingOutPoint,
        ChainUnspentOutput funding,
        Guid objectId,
        string eventHash,
        KeyReference recipient,
        string fundingScript,
        CancellationToken cancellationToken = default)
    {
        if (funding.Value <= 1)
        {
            throw new ArgumentException("The synthetic funding output must exceed one object unit.", nameof(funding));
        }

        Transaction transaction = new(
            [Input(fundingOutPoint)],
            [
                TransactionOutput.PayToSyntheticKey(1, ObjectScript(objectId, eventHash, recipient)),
                TransactionOutput.PayToSyntheticKey(funding.Value - 1, fundingScript),
            ]);
        return Task.FromResult(Built(transaction));
    }

    public Task<BuiltScooterCoinTransaction> BuildNext(
        ChainOutPoint previousObjectOutPoint,
        ChainOutPoint fundingOutPoint,
        ChainUnspentOutput funding,
        Guid objectId,
        string eventHash,
        KeyReference recipient,
        string fundingScript,
        CancellationToken cancellationToken = default)
    {
        Transaction transaction = new(
            [Input(previousObjectOutPoint), Input(fundingOutPoint)],
            [
                TransactionOutput.PayToSyntheticKey(1, ObjectScript(objectId, eventHash, recipient)),
                TransactionOutput.PayToSyntheticKey(funding.Value, fundingScript),
            ]);
        return Task.FromResult(Built(transaction));
    }

    public Task<ChainSubmissionResult> SubmitTransaction(ReadOnlyMemory<byte> rawTransaction, CancellationToken cancellationToken = default) =>
        inner.SubmitTransaction(rawTransaction, cancellationToken);

    public Task<ChainTransactionObservation?> GetTransaction(string transactionId, CancellationToken cancellationToken = default) =>
        inner.GetTransaction(transactionId, cancellationToken);

    public Task<ChainBlockHeader?> GetBlockHeader(string blockHash, CancellationToken cancellationToken = default) =>
        inner.GetBlockHeader(blockHash, cancellationToken);

    public Task<ChainMerkleProof?> GetMerkleBranch(string blockHash, string transactionId, CancellationToken cancellationToken = default) =>
        inner.GetMerkleBranch(blockHash, transactionId, cancellationToken);

    public Task<ChainUnspentOutput?> GetUnspentOutput(ChainOutPoint outPoint, CancellationToken cancellationToken = default) =>
        inner.GetUnspentOutput(outPoint, cancellationToken);

    public Task<ChainTip> GetTip(CancellationToken cancellationToken = default) => inner.GetTip(cancellationToken);

    private static TransactionInput Input(ChainOutPoint value) => new(new OutPoint(value.TransactionId, value.OutputIndex));

    private static BuiltScooterCoinTransaction Built(Transaction transaction) =>
        new(transaction.TxId, transaction.ToCanonicalBytes(), 0, 1);

    private static string ObjectScript(Guid objectId, string eventHash, KeyReference recipient)
    {
        _ = Base64Url.DecodeHash(eventHash);
        const string prefix = "vdo-key:";
        if (!recipient.KeyId.StartsWith(prefix, StringComparison.Ordinal))
        {
            throw new ArgumentException("The recipient key id is invalid.", nameof(recipient));
        }

        return "simkey:vdo1_" + objectId.ToString("N") + "_" + eventHash + "_" + recipient.KeyId[prefix.Length..];
    }
}
