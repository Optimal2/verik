// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace Vdo.Register.ScooterCoin.Node.Tests;

[AttributeUsage(AttributeTargets.Method)]
[XunitTestCaseDiscoverer("Vdo.Register.ScooterCoin.Node.Tests.LiveNodeFactDiscoverer", "Vdo.Register.ScooterCoin.Node.Tests")]
public sealed class LiveNodeFactAttribute : FactAttribute
{
}

public sealed class LiveNodeFactDiscoverer : IXunitTestCaseDiscoverer
{
    private readonly IMessageSink _diagnosticMessageSink;

    public LiveNodeFactDiscoverer(IMessageSink diagnosticMessageSink)
    {
        _diagnosticMessageSink = diagnosticMessageSink;
    }

    public IEnumerable<IXunitTestCase> Discover(
        ITestFrameworkDiscoveryOptions discoveryOptions,
        ITestMethod testMethod,
        IAttributeInfo factAttribute)
    {
        yield return new LiveNodeTestCase(
            _diagnosticMessageSink,
            discoveryOptions.MethodDisplayOrDefault(),
            discoveryOptions.MethodDisplayOptionsOrDefault(),
            testMethod);
    }
}

public sealed class LiveNodeTestCase : XunitTestCase
{
    [Obsolete("Called by the xUnit deserializer.", true)]
    public LiveNodeTestCase()
    {
    }

    public LiveNodeTestCase(
        IMessageSink diagnosticMessageSink,
        TestMethodDisplay defaultMethodDisplay,
        TestMethodDisplayOptions defaultMethodDisplayOptions,
        ITestMethod testMethod)
        : base(diagnosticMessageSink, defaultMethodDisplay, defaultMethodDisplayOptions, testMethod)
    {
    }

    public override async Task<RunSummary> RunAsync(
        IMessageSink diagnosticMessageSink,
        IMessageBus messageBus,
        object[] constructorArguments,
        ExceptionAggregator aggregator,
        CancellationTokenSource cancellationTokenSource)
    {
        LiveNodeConfiguration? configuration = LiveNodeConfiguration.FromEnvironment();
        if (configuration is null)
        {
            SkipReason = "KraverScooterCoinNod: VERIK_SCOOTERCOIN_RPC_URL, VERIK_SCOOTERCOIN_RPC_USER och VERIK_SCOOTERCOIN_RPC_PASSWORD måste alla vara satta.";
        }
        else
        {
            try
            {
                LiveNodeProbe probe = await LiveNodeProbe.Query(configuration, cancellationTokenSource.Token);
                if (!string.Equals(probe.ChainName, "regtest", StringComparison.Ordinal))
                {
                    SkipReason = "KraverScooterCoinNod: noden rapporterar inte chain=regtest.";
                }
            }
            catch
            {
                // A configured but unavailable node must fail in the test body, never become a silent skip.
                SkipReason = null;
            }
        }

        return await base.RunAsync(diagnosticMessageSink, messageBus, constructorArguments, aggregator, cancellationTokenSource);
    }
}

internal sealed record LiveNodeConfiguration(Uri Url, string User, string Password)
{
    internal static LiveNodeConfiguration? FromEnvironment()
    {
        string? url = Environment.GetEnvironmentVariable("VERIK_SCOOTERCOIN_RPC_URL");
        string? user = Environment.GetEnvironmentVariable("VERIK_SCOOTERCOIN_RPC_USER");
        string? password = Environment.GetEnvironmentVariable("VERIK_SCOOTERCOIN_RPC_PASSWORD");
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(user) || password is null)
        {
            return null;
        }

        var configuration = new LiveNodeConfiguration(new Uri(url), user, password);
        string syntheticValidationPassword = configuration.Password;
        new ScooterCoinRpcOptions
        {
            RpcUrl = configuration.Url,
            RpcUser = configuration.User,
            Password = syntheticValidationPassword,
            ExpectedChainName = "regtest",
            ExpectedGenesisHash = new string('0', 64),
            MaxAnchorFee = 0,
        }.Validate();
        return configuration;
    }
}

internal sealed record LiveNodeProbe(string ChainName, string GenesisHash)
{
    internal static async Task<LiveNodeProbe> Query(LiveNodeConfiguration configuration, CancellationToken cancellationToken)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        JsonElement info = await Invoke(client, configuration, "getblockchaininfo", [], cancellationToken);
        string chain = info.GetProperty("chain").GetString()!;
        if (chain != "regtest")
        {
            return new LiveNodeProbe(chain, new string('0', 64));
        }

        JsonElement genesis = await Invoke(client, configuration, "getblockhash", [0], cancellationToken);
        return new LiveNodeProbe(chain, genesis.GetString()!);
    }

    private static async Task<JsonElement> Invoke(
        HttpClient client,
        LiveNodeConfiguration configuration,
        string method,
        object?[] parameters,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, configuration.Url);
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(configuration.User + ":" + configuration.Password)));
        request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?>
        {
            ["jsonrpc"] = "1.0",
            ["id"] = 1,
            ["method"] = method,
            ["params"] = parameters,
        }));
        using HttpResponseMessage response = await client.SendAsync(request, cancellationToken);
        _ = response.EnsureSuccessStatusCode();
        using JsonDocument document = await JsonDocument.ParseAsync(
            await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
        if (document.RootElement.GetProperty("error").ValueKind != JsonValueKind.Null)
        {
            throw new InvalidDataException("The configured live node rejected the preflight request.");
        }

        return document.RootElement.GetProperty("result").Clone();
    }
}
