// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using ScooterCoinSim;
using Vdo.Core;
using Vdo.Register.Abstractions;
using Vdo.Register.Conformance;

namespace Vdo.Register.ScooterCoin.Node.Tests;

internal sealed class FakeNodeEnvironment : IDisposable
{
    private FakeNodeEnvironment(
        FakeScooterCoinNode fake,
        HttpClient httpClient,
        ScooterCoinRpcChain chain,
        SyntheticSignatureProvider signatures)
    {
        Fake = fake;
        HttpClient = httpClient;
        Chain = chain;
        Signatures = signatures;
        Options = new ScooterCoinChainOptions
        {
            InitialFundingOutPoint = fake.GenesisOutPoint(),
            RequiredConfirmationDepth = 1,
            ExpectedGenesisHash = fake.GenesisHash,
        };
        RegisterReference = new RegisterReference("scootercoin", "regtest", ScooterCoinRegister.ProtocolVersion);
    }

    internal FakeScooterCoinNode Fake { get; }

    internal HttpClient HttpClient { get; }

    internal ScooterCoinRpcChain Chain { get; }

    internal SyntheticSignatureProvider Signatures { get; }

    internal ScooterCoinChainOptions Options { get; private set; }

    internal RegisterReference RegisterReference { get; }

    internal static async Task<FakeNodeEnvironment> Create(
        bool produceBlockOnSend = true,
        int requiredConfirmationDepth = 1)
    {
        var fake = new FakeScooterCoinNode(produceBlockOnSend);
        var httpClient = new HttpClient(fake);
        ScooterCoinRpcOptions rpcOptions = RpcOptions(fake, requiredConfirmationDepth: requiredConfirmationDepth);
        ScooterCoinRpcChain chain = await ScooterCoinRpcChain.CreateAsync(rpcOptions, httpClient);
        var environment = new FakeNodeEnvironment(fake, httpClient, chain, new SyntheticSignatureProvider());
        environment.Options = environment.Options with { RequiredConfirmationDepth = requiredConfirmationDepth };
        return environment;
    }

    internal ScooterCoinAnchor CreateAnchor() => new(Chain, Signatures, Signatures, Options, new FixedTimeProvider());

    internal ScooterCoinRegister CreateRegister() => new(Chain, Signatures, Signatures, Options, new FixedTimeProvider());

    internal IssueCommand SqlIssue(string label)
    {
        var reference = new RegisterReference(
            "postgresql",
            "00000000-0000-0000-0000-000000000001",
            "vdo-sql-register-v1");
        return new SyntheticRegisterFixture(Signatures, reference).Issue(label);
    }

    internal static ScooterCoinRpcOptions RpcOptions(
        FakeScooterCoinNode fake,
        string user = "synthetic-user",
        string syntheticPassword = "synthetic-password",
        int requiredConfirmationDepth = 1) => new()
    {
        RpcUrl = new Uri("http://127.0.0.1:18443"),
        RpcUser = user,
        Password = syntheticPassword,
        ExpectedChainName = "regtest",
        ExpectedGenesisHash = fake.GenesisHash,
        RequiredConfirmationDepth = requiredConfirmationDepth,
        WalletName = "synthetic-wallet",
        MaxAnchorFee = 0.001m,
        RequestTimeout = TimeSpan.FromSeconds(1),
        MaxReadRetries = 0,
        RetryDelay = TimeSpan.Zero,
    };

    internal static ScooterCoinRpcOptions MultiRpcOptions(
        IReadOnlyList<FakeScooterCoinNode> nodes,
        string user = "synthetic-user",
        string syntheticPassword = "synthetic-password",
        int requiredConfirmationDepth = 1,
        int? requiredAgreementNodes = null) => new()
    {
        Nodes = nodes.Select((node, index) => new ScooterCoinRpcNodeOptions
        {
            Alias = $"node-{index + 1}",
            RpcUrl = new Uri($"http://127.0.0.1:{18443 + index}"),
            RpcUser = user,
            Password = syntheticPassword,
            CredentialsReference = $"synthetic-credentials-{index + 1}",
        }).ToArray(),
        ExpectedChainName = "regtest",
        ExpectedGenesisHash = nodes[0].GenesisHash,
        RequiredConfirmationDepth = requiredConfirmationDepth,
        RequiredAgreementNodes = requiredAgreementNodes,
        WalletName = "synthetic-wallet",
        MaxAnchorFee = 0.001m,
        RequestTimeout = TimeSpan.FromSeconds(1),
        MaxReadRetries = 0,
        RetryDelay = TimeSpan.Zero,
    };

    public void Dispose()
    {
        Chain.Dispose();
        HttpClient.Dispose();
    }

    internal sealed class FixedTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 8, 13, 0, 0, TimeSpan.Zero);
    }
}

internal sealed class RpcConformanceChain : IScooterCoinChain, IScooterCoinTransactionBuilder
{
    private readonly ScooterCoinRpcChain _inner;

    internal RpcConformanceChain(ScooterCoinRpcChain inner)
    {
        _inner = inner;
    }

    public string ChainId => _inner.ChainId;

    public string GenesisHash => _inner.GenesisHash;

    public Task<BuiltScooterCoinTransaction> BuildAnchor(
        ChainOutPoint fundingOutPoint,
        ChainUnspentOutput funding,
        string eventHash,
        string fundingScript,
        CancellationToken cancellationToken = default) =>
        _inner.BuildAnchor(fundingOutPoint, funding, eventHash, fundingScript, cancellationToken);

    public Task<BuiltScooterCoinTransaction> BuildIssue(
        ChainOutPoint fundingOutPoint,
        ChainUnspentOutput funding,
        Guid objectId,
        string eventHash,
        KeyReference recipient,
        string fundingScript,
        CancellationToken cancellationToken = default)
    {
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
        _inner.SubmitTransaction(rawTransaction, cancellationToken);

    public Task<ChainTransactionObservation?> GetTransaction(string transactionId, CancellationToken cancellationToken = default) =>
        _inner.GetTransaction(transactionId, cancellationToken);

    public Task<ChainBlockHeader?> GetBlockHeader(string blockHash, CancellationToken cancellationToken = default) =>
        _inner.GetBlockHeader(blockHash, cancellationToken);

    public Task<ChainMerkleProof?> GetMerkleBranch(string blockHash, string transactionId, CancellationToken cancellationToken = default) =>
        _inner.GetMerkleBranch(blockHash, transactionId, cancellationToken);

    public Task<ChainUnspentOutput?> GetUnspentOutput(ChainOutPoint outPoint, CancellationToken cancellationToken = default) =>
        _inner.GetUnspentOutput(outPoint, cancellationToken);

    public Task<ChainTip> GetTip(CancellationToken cancellationToken = default) => _inner.GetTip(cancellationToken);

    private static TransactionInput Input(ChainOutPoint value) => new(new OutPoint(value.TransactionId, value.OutputIndex));

    private static BuiltScooterCoinTransaction Built(Transaction transaction) =>
        new(transaction.TxId, transaction.ToCanonicalBytes(), 0, 1);

    private static string ObjectScript(Guid objectId, string eventHash, KeyReference recipient) =>
        "simkey:vdo1_" + objectId.ToString("N") + "_" + eventHash + "_" + recipient.KeyId["vdo-key:".Length..];
}
