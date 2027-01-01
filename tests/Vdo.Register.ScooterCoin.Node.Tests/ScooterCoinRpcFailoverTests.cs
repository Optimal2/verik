// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using Vdo.Core;
using Vdo.Register.Abstractions;

namespace Vdo.Register.ScooterCoin.Node.Tests;

public sealed class ScooterCoinRpcFailoverTests
{
    [Fact]
    public async Task First_node_down_uses_next_node_and_reports_only_aliases()
    {
        var first = new FakeScooterCoinNode();
        var second = new FakeScooterCoinNode();
        using var client = new HttpClient(new FakeScooterCoinNodeRouter(first, second));
        using ScooterCoinRpcChain chain = await ScooterCoinRpcChain.CreateAsync(
            FakeNodeEnvironment.MultiRpcOptions([first, second], user: "synthetic-health-user", syntheticPassword: "synthetic-health-password"), client);
        first.Unavailable = true;

        ChainTip tip = await chain.GetTip();

        Assert.Equal(second.TipHash, tip.BlockHash);
        Assert.Equal(1, first.Calls.Count(method => method == "getblockcount"));
        Assert.Equal(1, second.Calls.Count(method => method == "getblockcount"));
        ScooterCoinRpcNodeHealth unavailable = Assert.Single(chain.GetNodeHealth(), health => health.Alias == "node-1");
        Assert.Equal(ScooterCoinRpcNodeStatus.Unavailable, unavailable.Status);
        Assert.Equal(ScooterCoinRpcDiagnosticCodes.NodeUnavailable, unavailable.DiagnosticCode);
        string diagnostics = chain.LastDiagnosticCode + string.Join('\n', chain.GetNodeHealth());
        Assert.DoesNotContain("18443", diagnostics, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-health-user", diagnostics, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-health-password", diagnostics, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-credentials", diagnostics, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Warming_up_and_503_fail_over_to_next_node(bool warmingUp)
    {
        var first = new FakeScooterCoinNode();
        var second = new FakeScooterCoinNode();
        using var client = new HttpClient(new FakeScooterCoinNodeRouter(first, second));
        using ScooterCoinRpcChain chain = await ScooterCoinRpcChain.CreateAsync(
            FakeNodeEnvironment.MultiRpcOptions([first, second]), client);
        if (warmingUp)
        {
            first.RpcErrors["getblockcount"] = -28;
        }
        else
        {
            first.Http503Failures["getblockcount"] = 1;
        }

        ChainTip tip = await chain.GetTip();

        Assert.Equal(second.TipHash, tip.BlockHash);
        Assert.Equal(1, second.Calls.Count(method => method == "getblockcount"));
    }

    [Fact]
    public async Task Broadcast_failover_reuses_txid_and_lagging_node_is_excluded_from_agreement()
    {
        var first = new FakeScooterCoinNode();
        var second = new FakeScooterCoinNode();
        using var client = new HttpClient(new FakeScooterCoinNodeRouter(first, second));
        using ScooterCoinRpcChain chain = await ScooterCoinRpcChain.CreateAsync(
            FakeNodeEnvironment.MultiRpcOptions([first, second]), client);
        BuiltScooterCoinTransaction transaction = await BuildAnchor(chain, first);
        first.TransportFailures["sendrawtransaction"] = 1;

        ChainSubmissionResult submission = await chain.SubmitTransaction(transaction.RawTransaction);
        ChainTransactionObservation observation = await chain.GetTransaction(transaction.TransactionId)
            ?? throw new InvalidOperationException("The synthetic transaction was not observed.");

        Assert.Equal(ChainSubmissionStatus.Accepted, submission.Status);
        Assert.Equal(ChainTransactionStatus.Confirmed, observation.Status);
        Assert.Equal(0, first.Chain.Height);
        Assert.Equal(1, second.Chain.Height);
        Assert.Equal(1, first.Calls.Count(method => method == "sendrawtransaction"));
        Assert.Equal(1, second.Calls.Count(method => method == "sendrawtransaction"));
        Assert.Equal(ScooterCoinRpcNodeStatus.Lagging,
            Assert.Single(chain.GetNodeHealth(), health => health.Alias == "node-1").Status);
        Assert.Null(chain.LastDiagnosticCode);
    }

    [Fact]
    public async Task Fork_at_anchor_height_is_pending_until_all_reachable_nodes_converge()
    {
        var first = new FakeScooterCoinNode();
        var second = new FakeScooterCoinNode();
        using var client = new HttpClient(new FakeScooterCoinNodeRouter(first, second));
        using ScooterCoinRpcChain chain = await ScooterCoinRpcChain.CreateAsync(
            FakeNodeEnvironment.MultiRpcOptions([first, second]), client);
        BuiltScooterCoinTransaction transaction = await BuildAnchor(chain, first);
        _ = await chain.SubmitTransaction(transaction.RawTransaction);
        ChainTransactionObservation initial = await chain.GetTransaction(transaction.TransactionId)
            ?? throw new InvalidOperationException("The synthetic transaction was not observed.");
        Assert.Equal(ChainTransactionStatus.Confirmed, initial.Status);
        _ = second.ProduceBlock();
        Assert.NotEqual(first.TipHash, second.TipHash);

        ChainTransactionObservation disputed = await chain.GetTransaction(transaction.TransactionId)
            ?? throw new InvalidOperationException("The synthetic transaction was not observed.");

        Assert.Equal(ChainTransactionStatus.Pending, disputed.Status);
        Assert.Null(disputed.BlockHash);
        Assert.Equal(ScooterCoinRpcDiagnosticCodes.NodeDisagreement, chain.LastDiagnosticCode);
        Assert.Contains(chain.GetNodeHealth(), health =>
            health.Alias == "node-2" && health.Status == ScooterCoinRpcNodeStatus.Disagreeing);

        second.BlockHashOverrides[1] = initial.BlockHash!;
        ChainTransactionObservation converged = await chain.GetTransaction(transaction.TransactionId)
            ?? throw new InvalidOperationException("The synthetic transaction was not observed.");
        Assert.Equal(ChainTransactionStatus.Confirmed, converged.Status);
        Assert.Equal(initial.BlockHash, converged.BlockHash);
        Assert.Null(chain.LastDiagnosticCode);
    }

    [Fact]
    public async Task Configured_two_of_three_quorum_requires_reachability_and_matching_hashes()
    {
        var first = new FakeScooterCoinNode();
        var second = new FakeScooterCoinNode();
        var third = new FakeScooterCoinNode();
        using var client = new HttpClient(new FakeScooterCoinNodeRouter(first, second, third));
        using ScooterCoinRpcChain chain = await ScooterCoinRpcChain.CreateAsync(
            FakeNodeEnvironment.MultiRpcOptions([first, second, third], requiredAgreementNodes: 2), client);
        BuiltScooterCoinTransaction transaction = await BuildAnchor(chain, first);
        _ = await chain.SubmitTransaction(transaction.RawTransaction);

        ChainTransactionObservation insufficient = await chain.GetTransaction(transaction.TransactionId)
            ?? throw new InvalidOperationException("The synthetic transaction was not observed.");
        Assert.Equal(ChainTransactionStatus.Pending, insufficient.Status);
        Assert.Equal(ScooterCoinRpcDiagnosticCodes.AgreementQuorumUnavailable, chain.LastDiagnosticCode);

        second.BlockHashOverrides[1] = first.TipHash;
        _ = third.ProduceBlock();
        ChainTransactionObservation agreed = await chain.GetTransaction(transaction.TransactionId)
            ?? throw new InvalidOperationException("The synthetic transaction was not observed.");
        Assert.Equal(ChainTransactionStatus.Confirmed, agreed.Status);
        Assert.Null(chain.LastDiagnosticCode);
        Assert.Equal(ScooterCoinRpcNodeStatus.Disagreeing,
            Assert.Single(chain.GetNodeHealth(), health => health.Alias == "node-3").Status);
    }

    [Fact]
    public async Task All_nodes_down_is_bounded_and_returns_register_unavailable()
    {
        var first = new FakeScooterCoinNode();
        var second = new FakeScooterCoinNode();
        using var client = new HttpClient(new FakeScooterCoinNodeRouter(first, second));
        using ScooterCoinRpcChain chain = await ScooterCoinRpcChain.CreateAsync(
            FakeNodeEnvironment.MultiRpcOptions([first, second]), client);
        first.Unavailable = true;
        second.Unavailable = true;

        RegisterException error = await Assert.ThrowsAsync<RegisterException>(() => chain.GetTip());

        Assert.Equal(RegisterErrorCodes.RegisterUnavailable, error.ErrorCode);
        Assert.Equal(1, first.Calls.Count(method => method == "getblockcount"));
        Assert.Equal(1, second.Calls.Count(method => method == "getblockcount"));
        Assert.Equal(ScooterCoinRpcDiagnosticCodes.NodeUnavailable, chain.LastDiagnosticCode);
    }

    [Fact]
    public async Task Mismatching_chain_name_fails_multi_node_startup_with_stable_code()
    {
        var first = new FakeScooterCoinNode();
        var second = new FakeScooterCoinNode { ChainName = "test" };
        using var client = new HttpClient(new FakeScooterCoinNodeRouter(first, second));

        ScooterCoinRpcStartupException error = await Assert.ThrowsAsync<ScooterCoinRpcStartupException>(() =>
            ScooterCoinRpcChain.CreateAsync(FakeNodeEnvironment.MultiRpcOptions([first, second]), client));

        Assert.Equal(ScooterCoinRpcDiagnosticCodes.ChainMismatch, error.ErrorCode);
        Assert.Equal(1, first.Calls.Count(method => method == "getblockchaininfo"));
        Assert.Equal(1, second.Calls.Count(method => method == "getblockchaininfo"));
        Assert.DoesNotContain("getblockhash", second.Calls);
    }

    [Fact]
    public async Task Mismatching_genesis_fails_startup_without_exposing_any_credentials()
    {
        var first = new FakeScooterCoinNode();
        var second = new FakeScooterCoinNode { ReportedGenesisHash = new string('1', 64) };
        using var client = new HttpClient(new FakeScooterCoinNodeRouter(first, second));
        const string user = "synthetic-multi-secret-user";
        const string password = "synthetic-multi-secret-password";

        ScooterCoinRpcStartupException error = await Assert.ThrowsAsync<ScooterCoinRpcStartupException>(() =>
            ScooterCoinRpcChain.CreateAsync(FakeNodeEnvironment.MultiRpcOptions(
                [first, second], user: user, syntheticPassword: password), client));

        Assert.Equal(ScooterCoinRpcDiagnosticCodes.GenesisMismatch, error.ErrorCode);
        string captured = error + string.Join('\n', first.Logs.Concat(second.Logs));
        Assert.DoesNotContain(user, captured, StringComparison.Ordinal);
        Assert.DoesNotContain(password, captured, StringComparison.Ordinal);
        Assert.DoesNotContain("Synthetic node error", captured, StringComparison.Ordinal);
    }

    private static async Task<BuiltScooterCoinTransaction> BuildAnchor(
        ScooterCoinRpcChain chain,
        FakeScooterCoinNode fundingNode)
    {
        ChainOutPoint outPoint = fundingNode.GenesisOutPoint();
        ChainUnspentOutput funding = await chain.GetUnspentOutput(outPoint)
            ?? throw new InvalidOperationException("The synthetic genesis funding is unavailable.");
        return await chain.BuildAnchor(outPoint, funding, Base64Url.Encode(new byte[32]), "simkey:synthetic-change");
    }
}
