// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Vdo.Core;
using Vdo.Register.Abstractions;
using Vdo.Register.ScooterCoin.Node;

namespace Vdo.Service.Tests;

public sealed class ServiceScooterCoinRpcLiveTests
{
    [ServiceLiveNodeFact]
    [Trait("KraverScooterCoinNod", "true")]
    public async Task Service_rpc_backend_reaches_depth_and_export_verifies_with_real_offline_cli()
    {
        LiveServiceNodeConfiguration configuration = LiveServiceNodeConfiguration.FromEnvironment()
            ?? throw new InvalidOperationException("The live node configuration is unavailable.");
        using var directory = new TemporaryTestDirectory();
        string genesis = await LiveServiceRpc.GetRegtestGenesis(configuration);
        await using var fixture = new ServiceFixture(
            adapter: "scootercoin",
            rpc: new ServiceRpcFixtureSettings(
                [new ServiceRpcNodeSettings(
                    configuration.Url,
                    configuration.User,
                    configuration.Password,
                    "live-regtest-credentials",
                    configuration.Wallet,
                    "regtest-node")],
                genesis),
            rpcRequiredConfirmationDepth: 2);
        IssueCommand issue = fixture.Issue("service-rpc-live-regtest-issue");

        using (var response = await fixture.IssueAsync(issue))
        {
            Assert.True(response.StatusCode is HttpStatusCode.Accepted or HttpStatusCode.Created);
        }

        var options = new ScooterCoinRpcOptions
        {
            RpcUrl = configuration.Url,
            RpcUser = configuration.User,
            Password = configuration.Password,
            ExpectedChainName = "regtest",
            ExpectedGenesisHash = genesis,
            RequiredConfirmationDepth = 2,
            WalletName = configuration.Wallet,
            MaxAnchorFee = 0.001m,
            MaxReadRetries = 1,
        };
        using (ScooterCoinRpcChain chain = await ScooterCoinRpcChain.CreateAsync(options))
        {
            await chain.MineRegtestBlocks(2);
        }

        Assert.Equal(FinalityStatus.Final, (await fixture.HeadAsync(issue.Object.ObjectId)).ReceiptStatus);
        using var proofResponse = await fixture.Client.GetAsync($"/v1/objects/{issue.Object.ObjectId:D}/proof");
        Assert.Equal(HttpStatusCode.OK, proofResponse.StatusCode);
        string proofPath = directory.File("service-rpc-live.vdo-proof.json");
        await File.WriteAllBytesAsync(proofPath, await proofResponse.Content.ReadAsByteArrayAsync());
        await fixture.StopHostAsync();

        CliProcessResult verification = await OfflineCliProcess.RunAsync(proofPath, fixture.TrustPath);
        Assert.True(verification.ExitCode == 0, verification.StandardOutput + verification.StandardError);
        Assert.Contains("VALID_AS_EXPORTED", verification.StandardOutput, StringComparison.Ordinal);
    }
}

[AttributeUsage(AttributeTargets.Method)]
public sealed class ServiceLiveNodeFactAttribute : FactAttribute
{
    public ServiceLiveNodeFactAttribute()
    {
        if (LiveServiceNodeConfiguration.FromEnvironment() is null)
        {
            Skip = "KraverScooterCoinNod: VERIK_SCOOTERCOIN_RPC_URL, VERIK_SCOOTERCOIN_RPC_USER och VERIK_SCOOTERCOIN_RPC_PASSWORD måste alla vara satta.";
        }
    }
}

internal sealed record LiveServiceNodeConfiguration(Uri Url, string User, string Password, string Wallet)
{
    internal static LiveServiceNodeConfiguration? FromEnvironment()
    {
        string? url = Environment.GetEnvironmentVariable("VERIK_SCOOTERCOIN_RPC_URL");
        string? user = Environment.GetEnvironmentVariable("VERIK_SCOOTERCOIN_RPC_USER");
        string? password = Environment.GetEnvironmentVariable("VERIK_SCOOTERCOIN_RPC_PASSWORD");
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(user) || password is null)
        {
            return null;
        }

        string wallet = Environment.GetEnvironmentVariable("VERIK_SCOOTERCOIN_RPC_WALLET") ?? "vdo-regtest";
        return new LiveServiceNodeConfiguration(new Uri(url), user, password, wallet);
    }
}

internal static class LiveServiceRpc
{
    internal static async Task<string> GetRegtestGenesis(LiveServiceNodeConfiguration configuration)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        JsonElement info = await Invoke(client, configuration, "getblockchaininfo", []);
        Assert.Equal("regtest", info.GetProperty("chain").GetString());
        JsonElement genesis = await Invoke(client, configuration, "getblockhash", [0]);
        return genesis.GetString()!;
    }

    private static async Task<JsonElement> Invoke(
        HttpClient client,
        LiveServiceNodeConfiguration configuration,
        string method,
        object?[] parameters)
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
        using HttpResponseMessage response = await client.SendAsync(request);
        _ = response.EnsureSuccessStatusCode();
        using JsonDocument document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
        Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("error").ValueKind);
        return document.RootElement.GetProperty("result").Clone();
    }
}
