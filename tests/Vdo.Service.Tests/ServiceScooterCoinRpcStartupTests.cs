// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Runtime.ExceptionServices;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Vdo.Core;
using Vdo.Crypto;
using Vdo.Register.ScooterCoin.Node.Tests;

namespace Vdo.Service.Tests;

public sealed class ServiceScooterCoinRpcStartupTests
{
    private const string SyntheticUser = "synthetic-startup-rpc-user";
    private const string SyntheticPassword = "synthetic-startup-rpc-password";
    private const string SyntheticReference = "synthetic-startup-rpc-reference";

    [Fact]
    public void Rpc_backend_requires_an_explicit_node_list()
    {
        using var directory = new TemporaryTestDirectory();
        Dictionary<string, string?> settings = ValidSettings(directory.Path, new FakeScooterCoinNode().GenesisHash);
        RemoveNodeSettings(settings);

        ServiceConfigurationException exception = Assert.Throws<ServiceConfigurationException>(() => ServiceApplication.Create(Arguments(settings)));

        Assert.Equal("VDO_CONFIG_SCOOTERCOIN_RPC_NODES_REQUIRED", exception.Code);
    }

    [Fact]
    public void Rpc_backend_rejects_non_numeric_node_indices()
    {
        using var directory = new TemporaryTestDirectory();
        Dictionary<string, string?> settings = ValidSettings(directory.Path, new FakeScooterCoinNode().GenesisHash);
        settings["--Register:ScooterCoinRpc:Nodes:primary:Alias"] = "node-1";

        ServiceConfigurationException exception = Assert.Throws<ServiceConfigurationException>(() => ServiceApplication.Create(Arguments(settings)));

        Assert.Equal("VDO_CONFIG_SCOOTERCOIN_RPC_NODES_INVALID", exception.Code);
    }

    [Theory]
    [InlineData("Register:ScooterCoin:Backend", "memory", "VDO_CONFIG_SCOOTERCOIN_BACKEND_UNKNOWN")]
    [InlineData("Register:ScooterCoinRpc:ExpectedChainName", "test", "VDO_CONFIG_SCOOTERCOIN_RPC_CHAIN_NOT_ALLOWED")]
    [InlineData("Register:ScooterCoinRpc:ExpectedChainName", "main", "VDO_CONFIG_SCOOTERCOIN_RPC_MAINNET_DISABLED")]
    [InlineData("Register:ScooterCoinRpc:ExpectedGenesisHash", null, "VDO_CONFIG_SCOOTERCOIN_RPC_SETTING_REQUIRED")]
    [InlineData("Register:ScooterCoinRpc:ExpectedGenesisHash", "ABC", "VDO_CONFIG_SCOOTERCOIN_RPC_SETTING_INVALID")]
    [InlineData("Register:ScooterCoinRpc:MaxAnchorFee", null, "VDO_CONFIG_SCOOTERCOIN_RPC_SETTING_REQUIRED")]
    [InlineData("Register:ScooterCoinRpc:MaxAnchorFee", "-0.1", "VDO_CONFIG_SCOOTERCOIN_RPC_OPTION_INVALID")]
    [InlineData("Register:ScooterCoinRpc:RequiredConfirmationDepth", "0", "VDO_CONFIG_SCOOTERCOIN_RPC_OPTION_INVALID")]
    [InlineData("Register:ScooterCoinRpc:RequiredAgreementNodes", "0", "VDO_CONFIG_SCOOTERCOIN_RPC_OPTION_INVALID")]
    [InlineData("Register:ScooterCoinRpc:RequiredAgreementNodes", "2", "VDO_CONFIG_SCOOTERCOIN_RPC_OPTION_INVALID")]
    [InlineData("Register:ScooterCoinRpc:RequestTimeoutMilliseconds", "0", "VDO_CONFIG_SCOOTERCOIN_RPC_OPTION_INVALID")]
    [InlineData("Register:ScooterCoinRpc:MaxReadRetries", "6", "VDO_CONFIG_SCOOTERCOIN_RPC_OPTION_INVALID")]
    [InlineData("Register:ScooterCoinRpc:AllowPublicRpcUrl", "invalid", "VDO_CONFIG_SCOOTERCOIN_RPC_OPTION_INVALID")]
    [InlineData("Register:ScooterCoinRpc:Nodes:0:Alias", null, "VDO_CONFIG_SCOOTERCOIN_RPC_SETTING_REQUIRED")]
    [InlineData("Register:ScooterCoinRpc:Nodes:0:RpcUrl", null, "VDO_CONFIG_SCOOTERCOIN_RPC_SETTING_REQUIRED")]
    [InlineData("Register:ScooterCoinRpc:Nodes:0:RpcUrl", "not-a-url", "VDO_CONFIG_SCOOTERCOIN_RPC_NODE_URL_INVALID")]
    [InlineData("Register:ScooterCoinRpc:Nodes:0:RpcUrl", "http://8.8.8.8:18443", "VDO_CONFIG_SCOOTERCOIN_RPC_ADDRESS_NOT_ALLOWED")]
    [InlineData("Register:ScooterCoinRpc:Nodes:0:RpcUser", null, "VDO_CONFIG_SCOOTERCOIN_RPC_SETTING_REQUIRED")]
    [InlineData("Register:ScooterCoinRpc:Nodes:0:Password", null, "VDO_CONFIG_SCOOTERCOIN_RPC_SETTING_REQUIRED")]
    [InlineData("Register:ScooterCoinRpc:Nodes:0:CredentialsReference", null, "VDO_CONFIG_SCOOTERCOIN_RPC_SETTING_REQUIRED")]
    [InlineData("Register:ScooterCoinRpc:Nodes:0:Wallet", null, "VDO_CONFIG_SCOOTERCOIN_RPC_SETTING_REQUIRED")]
    public void Invalid_rpc_settings_fail_fast_with_stable_safe_codes(string setting, string? value, string expectedCode)
    {
        using var directory = new TemporaryTestDirectory();
        Dictionary<string, string?> settings = ValidSettings(directory.Path, new FakeScooterCoinNode().GenesisHash);
        string argument = "--" + setting;
        if (value is null)
        {
            settings.Remove(argument);
        }
        else
        {
            settings[argument] = value;
        }

        ServiceConfigurationException exception = Assert.Throws<ServiceConfigurationException>(() => ServiceApplication.Create(Arguments(settings)));

        Assert.Equal(expectedCode, exception.Code);
        AssertSecretsAbsent(exception.ToString());
    }

    [Fact]
    public void Duplicate_rpc_node_aliases_are_rejected()
    {
        using var directory = new TemporaryTestDirectory();
        Dictionary<string, string?> settings = ValidSettings(directory.Path, new FakeScooterCoinNode().GenesisHash);
        settings["--Register:ScooterCoinRpc:Nodes:1:Alias"] = "NODE-1";
        settings["--Register:ScooterCoinRpc:Nodes:1:RpcUrl"] = "http://127.0.0.1:18444";
        settings["--Register:ScooterCoinRpc:Nodes:1:RpcUser"] = SyntheticUser;
        settings["--Register:ScooterCoinRpc:Nodes:1:Password"] = SyntheticPassword;
        settings["--Register:ScooterCoinRpc:Nodes:1:CredentialsReference"] = SyntheticReference;
        settings["--Register:ScooterCoinRpc:Nodes:1:Wallet"] = "synthetic-wallet";

        ServiceConfigurationException exception = Assert.Throws<ServiceConfigurationException>(() => ServiceApplication.Create(Arguments(settings)));

        Assert.Equal("VDO_CONFIG_SCOOTERCOIN_RPC_NODE_INVALID", exception.Code);
    }

    [Fact]
    public async Task Chain_mismatch_between_nodes_fails_startup_with_stable_code()
    {
        var first = new FakeScooterCoinNode();
        var second = new FakeScooterCoinNode { ChainName = "test" };
        using var directory = new TemporaryTestDirectory();
        await using var factory = new RpcStartupFactory(directory.Path, [first, second]);

        Exception exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Equal("VDO_CONFIG_SCOOTERCOIN_RPC_CHAIN_MISMATCH", FindConfigurationException(exception).Code);
        AssertSecretsAbsent(exception.ToString());
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Genesis_mismatch_between_nodes_fails_startup_with_stable_code()
    {
        var first = new FakeScooterCoinNode();
        var second = new FakeScooterCoinNode { ReportedGenesisHash = new string('1', 64) };
        using var directory = new TemporaryTestDirectory();
        await using var factory = new RpcStartupFactory(directory.Path, [first, second]);

        Exception exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Equal("VDO_CONFIG_SCOOTERCOIN_RPC_GENESIS_MISMATCH", FindConfigurationException(exception).Code);
        AssertSecretsAbsent(exception.ToString());
        await Task.CompletedTask;
    }

    [Theory]
    [InlineData("chain", "VDO_CONFIG_SCOOTERCOIN_RPC_CHAIN_MISMATCH")]
    [InlineData("genesis", "VDO_CONFIG_SCOOTERCOIN_RPC_GENESIS_MISMATCH")]
    [InlineData("missing-wallet", "VDO_CONFIG_SCOOTERCOIN_RPC_WALLET_MISSING")]
    [InlineData("locked-wallet", "VDO_CONFIG_SCOOTERCOIN_RPC_WALLET_LOCKED")]
    public async Task Startup_failure_code_survives_deferred_host_disposal(string scenario, string expectedCode)
    {
        var first = new FakeScooterCoinNode();
        var second = new FakeScooterCoinNode();
        switch (scenario)
        {
            case "chain":
                second.ChainName = "test";
                break;
            case "genesis":
                second.ReportedGenesisHash = new string('1', 64);
                break;
            case "missing-wallet":
                first.RpcErrors["getwalletinfo"] = -18;
                break;
            case "locked-wallet":
                first.WalletLocked = true;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario));
        }

        using var directory = new TemporaryTestDirectory();
        await using var factory = new RpcStartupFactory(directory.Path, [first, second], waitForHostDisposal: true);

        Exception exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Equal(expectedCode, FindConfigurationException(exception).Code);
        AssertSecretsAbsent(exception.ToString());
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Missing_wallet_fails_startup_with_stable_code()
    {
        var node = new FakeScooterCoinNode();
        node.RpcErrors["getwalletinfo"] = -18;
        using var directory = new TemporaryTestDirectory();
        await using var factory = new RpcStartupFactory(directory.Path, [node]);

        Exception exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Equal("VDO_CONFIG_SCOOTERCOIN_RPC_WALLET_MISSING", FindConfigurationException(exception).Code);
        AssertSecretsAbsent(exception.ToString());
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Locked_wallet_fails_startup_with_stable_code()
    {
        var node = new FakeScooterCoinNode { WalletLocked = true };
        using var directory = new TemporaryTestDirectory();
        await using var factory = new RpcStartupFactory(directory.Path, [node]);

        Exception exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Equal("VDO_CONFIG_SCOOTERCOIN_RPC_WALLET_LOCKED", FindConfigurationException(exception).Code);
        AssertSecretsAbsent(exception.ToString());
        await Task.CompletedTask;
    }

    private static Dictionary<string, string?> ValidSettings(string directory, string genesisHash) => new()
    {
        ["--dev-keys"] = null,
        ["--environment"] = "Development",
        ["--urls"] = "http://127.0.0.1:0",
        ["--Development:KeyDirectory"] = directory,
        ["--Register:Adapter"] = "scootercoin",
        ["--Register:ScooterCoin:Backend"] = "rpc",
        ["--Register:ScooterCoinRpc:ExpectedChainName"] = "regtest",
        ["--Register:ScooterCoinRpc:ExpectedGenesisHash"] = genesisHash,
        ["--Register:ScooterCoinRpc:RequiredConfirmationDepth"] = "1",
        ["--Register:ScooterCoinRpc:MaxAnchorFee"] = "0.001",
        ["--Register:ScooterCoinRpc:RequestTimeoutMilliseconds"] = "1000",
        ["--Register:ScooterCoinRpc:MaxReadRetries"] = "0",
        ["--Register:ScooterCoinRpc:RetryDelayMilliseconds"] = "0",
        ["--Register:ScooterCoinRpc:Nodes:0:Alias"] = "node-1",
        ["--Register:ScooterCoinRpc:Nodes:0:RpcUrl"] = "http://127.0.0.1:18443",
        ["--Register:ScooterCoinRpc:Nodes:0:RpcUser"] = SyntheticUser,
        ["--Register:ScooterCoinRpc:Nodes:0:Password"] = SyntheticPassword,
        ["--Register:ScooterCoinRpc:Nodes:0:CredentialsReference"] = SyntheticReference,
        ["--Register:ScooterCoinRpc:Nodes:0:Wallet"] = "synthetic-wallet",
    };

    private static void RemoveNodeSettings(Dictionary<string, string?> settings)
    {
        foreach (string key in settings.Keys.Where(key => key.Contains(":Nodes:", StringComparison.Ordinal)).ToArray())
        {
            settings.Remove(key);
        }
    }

    private static string[] Arguments(Dictionary<string, string?> settings) => settings
        .SelectMany(pair => pair.Value is null && pair.Key == "--dev-keys" ? [pair.Key] : new[] { pair.Key, pair.Value! })
        .ToArray();

    private static ServiceConfigurationException FindConfigurationException(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is ServiceConfigurationException configuration)
            {
                return configuration;
            }
        }

        throw new Xunit.Sdk.XunitException($"No configuration exception was found in {exception.GetType().Name}: {exception}");
    }

    private static void AssertSecretsAbsent(string captured)
    {
        Assert.DoesNotContain(SyntheticPassword, captured, StringComparison.Ordinal);
        Assert.DoesNotContain(SyntheticUser, captured, StringComparison.Ordinal);
        Assert.DoesNotContain(SyntheticReference, captured, StringComparison.Ordinal);
    }

    private sealed class RpcStartupFactory : WebApplicationFactory<Program>
    {
        private readonly Dictionary<string, string?> _configuration;
        private readonly FakeScooterCoinNode[] _nodes;
        private readonly bool _waitForHostDisposal;
        private readonly TaskCompletionSource _hostDisposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<ExceptionDispatchInfo> _startupException = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal RpcStartupFactory(string directory, FakeScooterCoinNode[] nodes, bool waitForHostDisposal = false)
        {
            _nodes = nodes;
            _waitForHostDisposal = waitForHostDisposal;
            SyntheticKey register = SyntheticKey.Create();
            SyntheticKey exporter = SyntheticKey.Create();
            var archive = new VdoTrustArchive(1,
            [
                Trusted(register.Public, VdoTrustRoles.Register, "regtest"),
                Trusted(exporter.Public, VdoTrustRoles.Exporter, "*"),
            ]);
            string trustPath = Path.Combine(directory, "rpc-startup-trust.json");
            File.WriteAllBytes(trustPath, VdoTrustArchiveJson.Serialize(archive));
            string registerPath = Path.Combine(directory, "rpc-startup-register.private.json");
            string exporterPath = Path.Combine(directory, "rpc-startup-exporter.private.json");
            File.WriteAllBytes(registerPath, SyntheticJson.PrivateKey(register));
            File.WriteAllBytes(exporterPath, SyntheticJson.PrivateKey(exporter));
            _configuration = new Dictionary<string, string?>
            {
                ["Register:Adapter"] = "scootercoin",
                ["Register:ScooterCoin:Backend"] = "rpc",
                ["Register:ScooterCoin:PrivateKeyPath"] = registerPath,
                ["Security:TrustArchivePath"] = trustPath,
                ["Security:ExportPrivateKeyPath"] = exporterPath,
                ["Register:ScooterCoinRpc:ExpectedChainName"] = "regtest",
                ["Register:ScooterCoinRpc:ExpectedGenesisHash"] = nodes[0].GenesisHash,
                ["Register:ScooterCoinRpc:MaxAnchorFee"] = "0.001",
                ["Register:ScooterCoinRpc:RequestTimeoutMilliseconds"] = "1000",
                ["Register:ScooterCoinRpc:MaxReadRetries"] = "0",
                ["Register:ScooterCoinRpc:RetryDelayMilliseconds"] = "0",
            };
            for (var index = 0; index < nodes.Length; index++)
            {
                string prefix = $"Register:ScooterCoinRpc:Nodes:{index}:";
                _configuration[prefix + "Alias"] = "node-" + (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
                _configuration[prefix + "RpcUrl"] = $"http://127.0.0.1:{18443 + index}";
                _configuration[prefix + "RpcUser"] = SyntheticUser;
                _configuration[prefix + "Password"] = SyntheticPassword;
                _configuration[prefix + "CredentialsReference"] = SyntheticReference;
                _configuration[prefix + "Wallet"] = "synthetic-wallet";
            }
        }

        protected override IHost CreateHost(IHostBuilder builder)
        {
            _ = builder.Build();
            ExceptionDispatchInfo startupException = _startupException.Task.GetAwaiter().GetResult();
            if (_waitForHostDisposal)
            {
                _hostDisposed.Task.GetAwaiter().GetResult();
            }

            // Do not enter DeferredHost.StartAsync after app.Run has disposed the failed host.
            // Surface the original startup failure captured before that disposal instead.
            startupException.Throw();
            throw new InvalidOperationException("The captured startup exception was not thrown.");
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            foreach (KeyValuePair<string, string?> pair in _configuration)
            {
                builder.UseSetting(pair.Key, pair.Value);
            }

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<HttpClient>();
                services.AddSingleton(new HttpClient(new FakeScooterCoinNodeRouter(_nodes)));
                // Capture the original failure before app.Run disposes the host, then rethrow it in CreateHost.
                services.Insert(0, ServiceDescriptor.Singleton<IHostedService>(provider =>
                    new StartupFailureProbe(provider.GetRequiredService<ScooterCoinRpcOwner>(), _startupException)));
                services.AddSingleton<IHostedService>(_ => new HostDisposalProbe(_hostDisposed));
            });
        }

        private sealed class StartupFailureProbe(
            ScooterCoinRpcOwner owner,
            TaskCompletionSource<ExceptionDispatchInfo> startupException) : IHostedService
        {
            public async Task StartAsync(CancellationToken cancellationToken)
            {
                try
                {
                    await owner.StartAsync(cancellationToken);
                }
                catch (Exception exception)
                {
                    startupException.TrySetResult(ExceptionDispatchInfo.Capture(exception));
                    throw;
                }
            }

            public Task StopAsync(CancellationToken cancellationToken) => owner.StopAsync(cancellationToken);
        }

        private sealed class HostDisposalProbe(TaskCompletionSource hostDisposed) : IHostedService, IDisposable
        {
            public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

            public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

            public void Dispose() => hostDisposed.TrySetResult();
        }

        private static VdoTrustedKey Trusted(KeyReference key, string role, string network) => new(
            key.KeyId,
            key.Suite,
            key.PublicKey,
            role,
            network,
            VdoTime.Parse("2020-01-01T00:00:00.000Z"),
            VdoTime.Parse("2035-01-01T00:00:00.000Z"),
            null);
    }
}
