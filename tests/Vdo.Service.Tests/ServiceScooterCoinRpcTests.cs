// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Vdo.Core;
using Vdo.Crypto;
using Vdo.Register.Abstractions;
using Vdo.Register.ScooterCoin.Node.Tests;

namespace Vdo.Service.Tests;

public sealed class ServiceScooterCoinRpcTests
{
    private const string SyntheticUser = "synthetic-rpc-user";
    private const string SyntheticPassword = "synthetic-rpc-password";
    private const string SyntheticReference = "synthetic-service-rpc-credentials";

    [Fact]
    public async Task Rpc_backend_runs_http_issue_transfer_and_signed_export()
    {
        var node = new FakeScooterCoinNode();
        var logs = new SecretLogProvider();
        await using var fixture = new ServiceFixture(
            adapter: "scootercoin",
            configureServices: services => services.AddLogging(builder => builder.AddProvider(logs)),
            rpc: ServiceRpcTestEnvironment.Settings(node),
            rpcHandler: ServiceRpcTestEnvironment.Handler(node));

        IssueCommand issue = fixture.Issue("rpc-service-full-flow-issue");
        using (var response = await fixture.IssueAsync(issue))
        {
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            CommitResult result = await response.Content.ReadCommitAsync();
            Assert.Equal(FinalityStatus.Final, result.Status);
            Assert.Equal("regtest", result.Receipt.Network);
        }

        TransferCommand transfer = fixture.Transfer(
            issue.Object,
            await fixture.HeadAsync(issue.Object.ObjectId),
            fixture.OwnerA,
            fixture.OwnerB,
            "rpc-service-full-flow-transfer");
        using (var response = await fixture.TransferAsync(issue.Object.ObjectId, transfer))
        {
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        }

        using var healthResponse = await fixture.Client.GetAsync("/health");
        string health = await healthResponse.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, healthResponse.StatusCode);
        using (JsonDocument document = JsonDocument.Parse(health))
        {
            JsonElement healthNode = Assert.Single(document.RootElement.GetProperty("scootercoin_rpc").GetProperty("nodes").EnumerateArray());
            Assert.Equal("node-1", healthNode.GetProperty("alias").GetString());
            Assert.True(healthNode.GetProperty("reachable").GetBoolean());
            Assert.True(healthNode.GetProperty("height").GetInt64() >= 2);
            Assert.Equal(0, healthNode.GetProperty("lag").GetInt64());
            Assert.Equal("agreeing", healthNode.GetProperty("agreement_state").GetString());
        }

        using var proofResponse = await fixture.Client.GetAsync($"/v1/objects/{issue.Object.ObjectId:D}/proof");
        Assert.Equal(HttpStatusCode.OK, proofResponse.StatusCode);
        byte[] proofBytes = await proofResponse.Content.ReadAsByteArrayAsync();
        VdoProof proof = VdoJson.DeserializeProof(proofBytes);
        Assert.Equal(2, proof.Receipts.Count);
        Assert.True(VdoProofCrypto.Verify(proof, fixture.Archive).IsValid);
        AssertSecretsAbsent(health + JsonSerializer.Serialize(proof) + logs.Text);
    }

    [Fact]
    public async Task Rpc_backend_moves_pending_anchor_to_final_at_configured_depth()
    {
        var node = new FakeScooterCoinNode(produceBlockOnSend: false);
        await using var fixture = new ServiceFixture(
            adapter: "scootercoin",
            rpc: ServiceRpcTestEnvironment.Settings(node),
            rpcHandler: ServiceRpcTestEnvironment.Handler(node),
            rpcRequiredConfirmationDepth: 2);
        IssueCommand issue = fixture.Issue("rpc-service-depth");

        using (var response = await fixture.IssueAsync(issue))
        {
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            Assert.Equal(FinalityStatus.Pending, (await response.Content.ReadCommitAsync()).Status);
        }

        _ = node.ProduceBlock();
        Assert.Equal(FinalityStatus.Pending, (await fixture.HeadAsync(issue.Object.ObjectId)).ReceiptStatus);
        _ = node.ProduceBlock();
        Assert.Equal(FinalityStatus.Final, (await fixture.HeadAsync(issue.Object.ObjectId)).ReceiptStatus);
        using var proof = await fixture.Client.GetAsync($"/v1/objects/{issue.Object.ObjectId:D}/proof");
        Assert.Equal(HttpStatusCode.OK, proof.StatusCode);
    }

    [Fact]
    public async Task Rpc_backend_fails_over_to_second_node_and_reports_alias_safe_health()
    {
        var first = new FakeScooterCoinNode();
        var second = new FakeScooterCoinNode();
        await using var fixture = new ServiceFixture(
            adapter: "scootercoin",
            rpc: ServiceRpcTestEnvironment.Settings(first, second),
            rpcHandler: ServiceRpcTestEnvironment.Handler(first, second));
        first.Unavailable = true;
        IssueCommand issue = fixture.Issue("rpc-service-failover");

        using var response = await fixture.IssueAsync(issue);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(1, second.Calls.Count(method => method == "sendrawtransaction"));
        Assert.Equal(0, first.Calls.Count(method => method == "sendrawtransaction"));
        using var healthResponse = await fixture.Client.GetAsync("/health");
        string health = await healthResponse.Content.ReadAsStringAsync();
        using JsonDocument document = JsonDocument.Parse(health);
        JsonElement[] nodes = document.RootElement.GetProperty("scootercoin_rpc").GetProperty("nodes").EnumerateArray().ToArray();
        Assert.Equal("degraded", document.RootElement.GetProperty("status").GetString());
        Assert.False(nodes[0].GetProperty("reachable").GetBoolean());
        Assert.Equal("unavailable", nodes[0].GetProperty("status").GetString());
        Assert.True(nodes[1].GetProperty("reachable").GetBoolean());
        Assert.Equal(1, nodes[1].GetProperty("height").GetInt64());
        AssertSecretsAbsent(health);
    }

    [Fact]
    public async Task Rpc_backend_keeps_disputed_anchor_pending_and_blocks_export()
    {
        var first = new FakeScooterCoinNode();
        var second = new FakeScooterCoinNode();
        second.BlockHashOverrides[1] = new string('1', 64);
        await using var fixture = new ServiceFixture(
            adapter: "scootercoin",
            rpc: ServiceRpcTestEnvironment.Settings(first, second),
            rpcHandler: ServiceRpcTestEnvironment.Handler(first, second));
        IssueCommand issue = fixture.Issue("rpc-service-disagreement");

        using var response = await fixture.IssueAsync(issue);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        CommitResult result = await response.Content.ReadCommitAsync();
        Assert.Equal(FinalityStatus.Pending, result.Status);
        Assert.Equal(0, result.Receipt.Details.GetProperty("confirmation_depth").GetInt32());
        using var proof = await fixture.Client.GetAsync($"/v1/objects/{issue.Object.ObjectId:D}/proof");
        Assert.Equal(HttpStatusCode.Conflict, proof.StatusCode);
        using var healthResponse = await fixture.Client.GetAsync("/health");
        string health = await healthResponse.Content.ReadAsStringAsync();
        Assert.Contains("VDO_SCOOTERCOIN_NODE_DISAGREEMENT", health, StringComparison.Ordinal);
        Assert.Contains("disagreeing", health, StringComparison.Ordinal);
        AssertSecretsAbsent(health);
    }

    private static void AssertSecretsAbsent(string captured)
    {
        Assert.DoesNotContain(SyntheticPassword, captured, StringComparison.Ordinal);
        Assert.DoesNotContain(SyntheticUser, captured, StringComparison.Ordinal);
        Assert.DoesNotContain(SyntheticReference, captured, StringComparison.Ordinal);
        Assert.DoesNotContain("Basic ", captured, StringComparison.Ordinal);
    }

    private sealed class SecretLogProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> _messages = new();

        internal string Text => string.Join('\n', _messages);

        public ILogger CreateLogger(string categoryName) => new Logger(_messages);

        public void Dispose()
        {
        }

        private sealed class Logger(ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                messages.Enqueue(formatter(state, exception) + exception);
        }
    }
}
