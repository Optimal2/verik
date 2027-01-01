// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using ScooterCoinSim;

namespace Vdo.Register.ScooterCoin;

/// <summary>Adapts the in-process simulator without exposing simulator-specific calls to the register.</summary>
public sealed class SimulatedScooterCoinChain : IScooterCoinChain
{
    private readonly SimulatedChain _chain;
    private readonly bool _produceBlockOnSubmit;
    private readonly int _advanceToConfirmationDepth;
    private long _nextBlockTime;

    /// <param name="chain">The in-process simulator.</param>
    /// <param name="produceBlockOnSubmit">Mines one block for every accepted submission.</param>
    /// <param name="initialBlockTime">The first deterministic block time.</param>
    /// <param name="advanceToConfirmationDepth">
    /// With a value above 1, each observation of a transaction confirmed on the active chain below this depth mines
    /// one more block first. A host with no other block producer uses it so that a required depth above 1 can be
    /// reached; the default of 1 never mines on observation.
    /// </param>
    public SimulatedScooterCoinChain(
        SimulatedChain chain,
        bool produceBlockOnSubmit = false,
        long initialBlockTime = 1,
        int advanceToConfirmationDepth = 1)
    {
        ArgumentNullException.ThrowIfNull(chain);
        ArgumentOutOfRangeException.ThrowIfNegative(initialBlockTime);
        ArgumentOutOfRangeException.ThrowIfLessThan(advanceToConfirmationDepth, 1);

        _chain = chain;
        _produceBlockOnSubmit = produceBlockOnSubmit;
        _advanceToConfirmationDepth = advanceToConfirmationDepth;
        _nextBlockTime = initialBlockTime;
    }

    public string ChainId => _chain.ChainId;

    public string GenesisHash => _chain.GenesisHash;

    public Task<ChainSubmissionResult> SubmitTransaction(
        ReadOnlyMemory<byte> rawTransaction,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Transaction transaction = Transaction.FromCanonicalBytes(rawTransaction.ToArray());
        MempoolSubmissionResult result = _chain.SubmitTransaction(transaction);
        if (result.Status == MempoolSubmissionStatus.Accepted && _produceBlockOnSubmit)
        {
            _ = _chain.ProduceBlock(_nextBlockTime);
            _nextBlockTime = checked(_nextBlockTime + 1);
        }

        ChainSubmissionStatus status = result.Status switch
        {
            MempoolSubmissionStatus.Accepted => ChainSubmissionStatus.Accepted,
            MempoolSubmissionStatus.AlreadyKnown => ChainSubmissionStatus.AlreadyKnown,
            MempoolSubmissionStatus.Conflicting => ChainSubmissionStatus.Conflicting,
            MempoolSubmissionStatus.Invalid => ChainSubmissionStatus.Invalid,
            _ => throw new InvalidOperationException("Unknown simulator submission status."),
        };
        return Task.FromResult(new ChainSubmissionResult(status, result.ConflictingTransactionId));
    }

    public Task<ChainTransactionObservation?> GetTransaction(
        string transactionId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Transaction? transaction = _chain.GetTransaction(transactionId);
        if (transaction is null)
        {
            return Task.FromResult<ChainTransactionObservation?>(null);
        }

        TransactionObservation observation = _chain.GetTransactionObservation(transaction.TxId);
        if (observation.Status == TransactionChainStatus.Confirmed &&
            observation.ConfirmationDepth < _advanceToConfirmationDepth)
        {
            // One block per poll: the caller still sees every intermediate depth, and mining stops at the target.
            _ = MineBlock();
            observation = _chain.GetTransactionObservation(transaction.TxId);
        }

        ChainTransactionStatus status = observation.Status switch
        {
            TransactionChainStatus.Pending => ChainTransactionStatus.Pending,
            TransactionChainStatus.Confirmed => ChainTransactionStatus.Confirmed,
            TransactionChainStatus.Reorged => ChainTransactionStatus.Reorged,
            TransactionChainStatus.Unknown => ChainTransactionStatus.Unknown,
            _ => throw new InvalidOperationException("Unknown simulator transaction status."),
        };
        return Task.FromResult<ChainTransactionObservation?>(new ChainTransactionObservation(
            transaction.TxId,
            transaction.ToCanonicalBytes(),
            status,
            observation.ConfirmationDepth,
            observation.BlockHash,
            observation.BlockHeight));
    }

    public Task<ChainBlockHeader?> GetBlockHeader(
        string blockHash,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Block? block = _chain.GetBlock(blockHash);
        if (block is null)
        {
            return Task.FromResult<ChainBlockHeader?>(null);
        }

        BlockHeader header = block.Header;
        return Task.FromResult<ChainBlockHeader?>(new ChainBlockHeader(
            header.Version,
            header.PreviousBlockHash,
            header.MerkleRoot,
            header.Time,
            header.Height));
    }

    public Task<ChainMerkleProof?> GetMerkleBranch(
        string blockHash,
        string transactionId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Block? block = _chain.GetBlock(blockHash);
        if (block is null)
        {
            return Task.FromResult<ChainMerkleProof?>(null);
        }

        int index = block.Transactions.Select(transaction => transaction.TxId).ToList().IndexOf(transactionId);
        return Task.FromResult<ChainMerkleProof?>(index < 0
            ? null
            : new ChainMerkleProof(block.GetMerkleBranch(transactionId), index));
    }

    public Task<ChainUnspentOutput?> GetUnspentOutput(
        ChainOutPoint outPoint,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(outPoint);
        UnspentOutput? output = _chain.GetUnspentOutputs().SingleOrDefault(candidate =>
            candidate.OutPoint.TransactionId == outPoint.TransactionId &&
            candidate.OutPoint.OutputIndex == outPoint.OutputIndex);
        return Task.FromResult<ChainUnspentOutput?>(output is null
            ? null
            : new ChainUnspentOutput(output.Output.Value, output.Output.Script));
    }

    public Task<ChainTip> GetTip(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new ChainTip(_chain.Tip.Hash, _chain.Height));
    }

    /// <summary>Mines the current simulator mempool and returns the observed tip.</summary>
    public ChainTip MineBlock()
    {
        _ = _chain.ProduceBlock(_nextBlockTime);
        _nextBlockTime = checked(_nextBlockTime + 1);
        return new ChainTip(_chain.Tip.Hash, _chain.Height);
    }

    /// <summary>Replaces the selected number of tip blocks and returns their transactions to the mempool.</summary>
    public ChainTip ReorganizeTip(int blockCount)
    {
        _ = _chain.ReorganizeTip(blockCount, _nextBlockTime, returnTransactionsToMempool: true);
        _nextBlockTime = checked(_nextBlockTime + blockCount + 1);
        return new ChainTip(_chain.Tip.Hash, _chain.Height);
    }

    /// <summary>Returns the simulator snapshot unchanged; restoring it never submits a transaction.</summary>
    public byte[] CreateSnapshot() => _chain.CreateSnapshot();
}
