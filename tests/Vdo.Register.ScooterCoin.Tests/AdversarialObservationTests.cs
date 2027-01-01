// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using Vdo.Core;
using Vdo.Register.Abstractions;
using Vdo.Register.Conformance;

namespace Vdo.Register.ScooterCoin.Tests;

public sealed class AdversarialObservationTests
{
    [Fact]
    public async Task Orphaned_fork_block_cannot_be_signed_as_final()
    {
        using var environment = new ScooterCoinTestEnvironment(produceBlockOnSubmit: false);
        var chain = new InterceptingChain(environment.Boundary);
        using var anchor = CreateAnchor(environment, chain);
        IssueCommand source = SqlIssue(environment, "p32-orphaned-fork");
        VdoReceipt submitted = await anchor.AnchorHead(source.Object, [source.Event]);
        _ = environment.Chain.ProduceBlock(110);
        _ = environment.Chain.ReorganizeTip(blockCount: 1, firstBlockTime: 200, returnTransactionsToMempool: false);
        VdoReceipt orphaned = await anchor.RefreshReceipt(submitted, source.Event);
        Assert.Equal(FinalityStatus.Reorged, orphaned.Status);

        chain.ObservationOverride = observation => observation with
        {
            Status = ChainTransactionStatus.Confirmed,
            ConfirmationDepth = 99,
        };

        RegisterException error = await Assert.ThrowsAsync<RegisterException>(() =>
            anchor.RefreshReceipt(orphaned, source.Event));

        Assert.Equal(RegisterErrorCodes.RegisterUnavailable, error.ErrorCode);
    }

    [Fact]
    public async Task Changed_raw_observation_is_rejected_instead_of_signed()
    {
        using var environment = new ScooterCoinTestEnvironment(produceBlockOnSubmit: false);
        var chain = new InterceptingChain(environment.Boundary);
        using var anchor = CreateAnchor(environment, chain);
        IssueCommand source = SqlIssue(environment, "p32-raw-observation");
        VdoReceipt submitted = await anchor.AnchorHead(source.Object, [source.Event]);
        _ = environment.Chain.ProduceBlock(110);
        chain.ObservationOverride = observation =>
        {
            byte[] changed = observation.RawTransaction.ToArray();
            changed[^1] ^= 1;
            return observation with { RawTransaction = changed };
        };

        RegisterException error = await Assert.ThrowsAsync<RegisterException>(() =>
            anchor.RefreshReceipt(submitted, source.Event));

        Assert.Equal(RegisterErrorCodes.RegisterUnavailable, error.ErrorCode);
    }

    [Fact]
    public async Task Register_refresh_rejects_a_changed_raw_observation()
    {
        using var environment = new ScooterCoinTestEnvironment();
        var chain = new InterceptingChain(environment.Boundary);
        using var register = new ScooterCoinRegister(
            chain,
            environment.Signatures,
            environment.Signatures,
            environment.Options,
            new ScooterCoinTestEnvironment.FixedTimeProvider());
        IssueCommand issue = environment.Fixture().Issue("p32-register-raw-observation");
        _ = await register.Issue(issue);
        chain.ObservationOverride = observation =>
        {
            byte[] changed = observation.RawTransaction.ToArray();
            changed[^1] ^= 1;
            return observation with { RawTransaction = changed };
        };

        RegisterException error = await Assert.ThrowsAsync<RegisterException>(() =>
            register.GetReceipt(issue.Object.ObjectId, issue.Event.EventHash));

        Assert.Equal(RegisterErrorCodes.RegisterUnavailable, error.ErrorCode);
    }

    [Fact]
    public async Task Invalid_merkle_observation_is_rejected_before_receipt_signing()
    {
        using var environment = new ScooterCoinTestEnvironment(produceBlockOnSubmit: false);
        var chain = new InterceptingChain(environment.Boundary);
        using var anchor = CreateAnchor(environment, chain);
        IssueCommand source = SqlIssue(environment, "p32-invalid-merkle");
        VdoReceipt submitted = await anchor.AnchorHead(source.Object, [source.Event]);
        _ = environment.Chain.ProduceBlock(110);
        chain.MerkleOverride = proof => new ChainMerkleProof([new string('0', 64)], proof.TransactionIndex);

        RegisterException error = await Assert.ThrowsAsync<RegisterException>(() =>
            anchor.RefreshReceipt(submitted, source.Event));

        Assert.Equal(RegisterErrorCodes.RegisterUnavailable, error.ErrorCode);
    }

    [Fact]
    public async Task Orphaned_batch_rebroadcast_returns_the_same_transaction_to_the_mempool()
    {
        using var environment = new ScooterCoinTestEnvironment(produceBlockOnSubmit: false);
        var batch = new ScooterCoinBatchAnchor(environment.Boundary, environment.Signatures, environment.Options);
        PreparedScooterCoinAnchor prepared = await batch.PrepareAsync(
            Base64Url.Encode(new byte[32]),
            environment.Options.InitialFundingOutPoint);
        await batch.BroadcastAsync(prepared);
        _ = environment.Chain.ProduceBlock(110);
        ChainTransactionObservation confirmed = await batch.ObserveAsync(prepared)
            ?? throw new InvalidOperationException("The prepared transaction is missing.");
        Assert.Equal(ChainTransactionStatus.Confirmed, confirmed.Status);
        _ = environment.Chain.ReorganizeTip(blockCount: 1, firstBlockTime: 200, returnTransactionsToMempool: false);
        int knownTransactionCount = environment.Chain.KnownTransactionCount;

        await batch.BroadcastAsync(prepared);
        ChainTransactionObservation rebroadcast = await batch.ObserveAsync(prepared)
            ?? throw new InvalidOperationException("The rebroadcast transaction is missing.");

        Assert.Equal(ChainTransactionStatus.Pending, rebroadcast.Status);
        Assert.Equal(prepared.TransactionId, Assert.Single(environment.Chain.GetMempoolTransactions()).TxId);
        Assert.Equal(knownTransactionCount, environment.Chain.KnownTransactionCount);
        _ = environment.Chain.ProduceBlock(300);
        ChainTransactionObservation remined = await batch.ObserveAsync(prepared)
            ?? throw new InvalidOperationException("The remined transaction is missing.");
        Assert.Equal(ChainTransactionStatus.Confirmed, remined.Status);
        Assert.Equal(prepared.TransactionId, remined.TransactionId);
    }

    [Fact]
    public async Task Timeout_retry_looks_up_the_same_anchor_without_another_submission()
    {
        using var environment = new ScooterCoinTestEnvironment();
        var chain = new InterceptingChain(environment.Boundary) { TimeoutNextObservation = true };
        using var anchor = CreateAnchor(environment, chain);
        IssueCommand source = SqlIssue(environment, "p32-timeout-retry");

        await Assert.ThrowsAsync<TimeoutException>(() => anchor.AnchorHead(source.Object, [source.Event]));
        VdoReceipt receipt = await anchor.AnchorHead(source.Object, [source.Event]);

        Assert.Equal(FinalityStatus.Final, receipt.Status);
        Assert.Single(chain.Submissions);
        Assert.Equal(2, environment.Chain.KnownTransactionCount);
        Assert.True(ScooterCoinReceiptVerifier.VerifyAnchor(receipt));
    }

    private static ScooterCoinAnchor CreateAnchor(ScooterCoinTestEnvironment environment, IScooterCoinChain chain) => new(
        chain,
        environment.Signatures,
        environment.Signatures,
        environment.Options,
        new ScooterCoinTestEnvironment.FixedTimeProvider());

    private static IssueCommand SqlIssue(ScooterCoinTestEnvironment environment, string label)
    {
        var sqlRegister = new RegisterReference(
            "postgresql",
            "00000000-0000-0000-0000-000000000001",
            "vdo-sql-register-v1");
        return new SyntheticRegisterFixture(environment.Signatures, sqlRegister).Issue(label);
    }

    private sealed class InterceptingChain(IScooterCoinChain inner) : IScooterCoinChain
    {
        internal Func<ChainTransactionObservation, ChainTransactionObservation>? ObservationOverride { get; set; }

        internal Func<ChainMerkleProof, ChainMerkleProof>? MerkleOverride { get; set; }

        internal bool TimeoutNextObservation { get; set; }

        internal List<byte[]> Submissions { get; } = [];

        public string ChainId => inner.ChainId;

        public string GenesisHash => inner.GenesisHash;

        public async Task<ChainSubmissionResult> SubmitTransaction(
            ReadOnlyMemory<byte> rawTransaction,
            CancellationToken cancellationToken = default)
        {
            Submissions.Add(rawTransaction.ToArray());
            return await inner.SubmitTransaction(rawTransaction, cancellationToken);
        }

        public async Task<ChainTransactionObservation?> GetTransaction(
            string transactionId,
            CancellationToken cancellationToken = default)
        {
            ChainTransactionObservation? observation = await inner.GetTransaction(transactionId, cancellationToken);
            if (TimeoutNextObservation)
            {
                TimeoutNextObservation = false;
                throw new TimeoutException("Synthetic timeout after transaction submission.");
            }

            return observation is null || ObservationOverride is null ? observation : ObservationOverride(observation);
        }

        public Task<ChainBlockHeader?> GetBlockHeader(string blockHash, CancellationToken cancellationToken = default) =>
            inner.GetBlockHeader(blockHash, cancellationToken);

        public async Task<ChainMerkleProof?> GetMerkleBranch(
            string blockHash,
            string transactionId,
            CancellationToken cancellationToken = default)
        {
            ChainMerkleProof? proof = await inner.GetMerkleBranch(blockHash, transactionId, cancellationToken);
            return proof is null || MerkleOverride is null ? proof : MerkleOverride(proof);
        }

        public Task<ChainUnspentOutput?> GetUnspentOutput(ChainOutPoint outPoint, CancellationToken cancellationToken = default) =>
            inner.GetUnspentOutput(outPoint, cancellationToken);

        public Task<ChainTip> GetTip(CancellationToken cancellationToken = default) => inner.GetTip(cancellationToken);
    }
}
