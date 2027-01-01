// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

namespace ScooterCoinSim.Tests;

public sealed class ChainTests
{
    [Fact]
    public void SuppliedTimeMakesBlockProductionDeterministic()
    {
        SimulatedChain first = new(SimulatedChain.RequiredChainId);
        SimulatedChain second = new(SimulatedChain.RequiredChainId);
        Transaction transaction = TestTransactions.Spend(TestTransactions.GenesisOutput(first).OutPoint, 1_000_000);

        Assert.Equal(MempoolSubmissionStatus.Accepted, first.SubmitTransaction(transaction).Status);
        Assert.Equal(MempoolSubmissionStatus.Accepted, second.SubmitTransaction(transaction).Status);
        BlockProductionResult firstBlock = first.ProduceBlock(time: 123);
        BlockProductionResult secondBlock = second.ProduceBlock(time: 123);

        Assert.Equal(firstBlock.Block.Hash, secondBlock.Block.Hash);
        Assert.Equal(first.CreateSnapshot(), second.CreateSnapshot());
        Assert.Equal(123, first.Tip.Header.Time);

        SimulatedChain differentTime = new(SimulatedChain.RequiredChainId);
        differentTime.SubmitTransaction(transaction);
        Assert.NotEqual(firstBlock.Block.Hash, differentTime.ProduceBlock(time: 124).Block.Hash);
    }

    [Fact]
    public void MempoolReportsDoubleSpendAndOnlyOneTransactionConfirms()
    {
        SimulatedChain chain = new(SimulatedChain.RequiredChainId);
        OutPoint genesis = TestTransactions.GenesisOutput(chain).OutPoint;
        Transaction alice = TestTransactions.Spend(genesis, 1_000_000, "simkey:alice");
        Transaction bob = TestTransactions.Spend(genesis, 1_000_000, "simkey:bob");

        Assert.Equal(MempoolSubmissionStatus.Accepted, chain.SubmitTransaction(alice).Status);
        MempoolSubmissionResult conflict = chain.SubmitTransaction(bob);
        Assert.Equal(MempoolSubmissionStatus.Conflicting, conflict.Status);
        Assert.Equal(alice.TxId, conflict.ConflictingTransactionId);

        chain.ProduceBlock(time: 10);
        Assert.Equal(TransactionChainStatus.Confirmed, chain.GetTransactionObservation(alice.TxId).Status);
        Assert.Equal(1, chain.GetConfirmationDepth(alice.TxId));
        Assert.Equal(TransactionChainStatus.Unknown, chain.GetTransactionObservation(bob.TxId).Status);
        Assert.Single(chain.GetUnspentOutputs());
        Assert.Equal("simkey:alice", chain.GetUnspentOutputs()[0].Output.Script);

        MempoolSubmissionResult confirmedConflict = chain.SubmitTransaction(bob);
        Assert.Equal(MempoolSubmissionStatus.Conflicting, confirmedConflict.Status);
        Assert.Equal(alice.TxId, confirmedConflict.ConflictingTransactionId);
    }

    [Fact]
    public void LongerBranchReorgsAnchorRestoresUtxoAndResetsDepth()
    {
        SimulatedChain chain = new(SimulatedChain.RequiredChainId);
        UnspentOutput genesis = TestTransactions.GenesisOutput(chain);
        Transaction anchor = TestTransactions.Spend(genesis.OutPoint, genesis.Output.Value, anchoredData: [1, 2, 3, 4]);
        chain.SubmitTransaction(anchor);
        BlockProductionResult anchorBlock = chain.ProduceBlock(time: 10);
        chain.ProduceBlock(time: 11);

        Assert.Equal(2, chain.GetConfirmationDepth(anchor.TxId));
        Assert.Equal(TransactionChainStatus.Confirmed, chain.GetTransactionObservation(anchor.TxId).Status);

        BlockProductionResult side1 = chain.ProduceBlockOn(chain.GenesisHash, time: 12, []);
        Assert.False(side1.BecameActiveTip);
        BlockProductionResult side2 = chain.ProduceBlockOn(side1.Block.Hash, time: 13, []);
        Assert.False(side2.BecameActiveTip);
        Assert.Equal(2, chain.GetConfirmationDepth(anchor.TxId));

        BlockProductionResult side3 = chain.ProduceBlockOn(side2.Block.Hash, time: 14, []);
        Assert.True(side3.BecameActiveTip);
        ReorganizationReport report = side3.Reorganization!;
        Assert.NotNull(report);
        Assert.Equal(chain.GenesisHash, report.CommonAncestorHash);
        Assert.Contains(anchorBlock.Block.Hash, report.DisconnectedBlockHashes);
        Assert.Contains(anchor.TxId, report.DisconnectedTransactionIds);
        Assert.Empty(report.ConnectedTransactionIds);

        TransactionObservation observation = chain.GetTransactionObservation(anchor.TxId);
        Assert.Equal(TransactionChainStatus.Reorged, observation.Status);
        Assert.Equal(0, observation.ConfirmationDepth);
        Assert.Equal(0, chain.GetConfirmationDepth(anchor.TxId));
        UnspentOutput restored = Assert.Single(report.UnspentOutputsAfterReorganization);
        Assert.Equal(genesis.OutPoint, restored.OutPoint);
        Assert.Equal(TestTransactions.DescribeUtxo(chain), string.Join(";", report.UnspentOutputsAfterReorganization.Select(entry =>
            $"{entry.OutPoint}={entry.Output.Value}:{entry.Output.Script}:{Convert.ToHexString(entry.Output.Data.Span)}")));
        Assert.DoesNotContain(chain.GetUnspentOutputs(), entry => entry.OutPoint.TransactionId == anchor.TxId);
    }

    [Fact]
    public void ReorgCanReplaceAConfirmedSpendWithItsCompetitor()
    {
        SimulatedChain chain = new(SimulatedChain.RequiredChainId);
        OutPoint genesis = TestTransactions.GenesisOutput(chain).OutPoint;
        Transaction alice = TestTransactions.Spend(genesis, 1_000_000, "simkey:alice");
        Transaction bob = TestTransactions.Spend(genesis, 1_000_000, "simkey:bob");
        chain.SubmitTransaction(alice);
        chain.ProduceBlock(time: 10);

        BlockProductionResult side1 = chain.ProduceBlockOn(chain.GenesisHash, time: 11, [bob]);
        BlockProductionResult side2 = chain.ProduceBlockOn(side1.Block.Hash, time: 12, []);

        Assert.True(side2.BecameActiveTip);
        Assert.Equal(TransactionChainStatus.Reorged, chain.GetTransactionObservation(alice.TxId).Status);
        Assert.Equal(TransactionChainStatus.Confirmed, chain.GetTransactionObservation(bob.TxId).Status);
        Assert.Equal(2, chain.GetConfirmationDepth(bob.TxId));
        Assert.Equal("simkey:bob", Assert.Single(chain.GetUnspentOutputs()).Output.Script);
        ReorganizationReport report = side2.Reorganization!;
        Assert.NotNull(report);
        Assert.Contains(alice.TxId, report.DisconnectedTransactionIds);
        Assert.Contains(bob.TxId, report.ConnectedTransactionIds);
    }

    [Fact]
    public void ScriptedReorgOrphansTipBlocksAndReturnsTheirTransactionsToMempool()
    {
        SimulatedChain chain = new(SimulatedChain.RequiredChainId);
        UnspentOutput genesis = TestTransactions.GenesisOutput(chain);
        Transaction anchor = TestTransactions.Spend(genesis.OutPoint, genesis.Output.Value, anchoredData: [4, 3, 2, 1]);
        chain.SubmitTransaction(anchor);
        BlockProductionResult original = chain.ProduceBlock(time: 10);
        _ = chain.ProduceBlock(time: 11);

        ScriptedReorganizationResult result = chain.ReorganizeTip(blockCount: 2, firstBlockTime: 20);

        Assert.Equal(2, result.Reorganization.DisconnectedBlockHashes.Count);
        Assert.Contains(original.Block.Hash, result.Reorganization.DisconnectedBlockHashes);
        Assert.Equal(anchor.TxId, Assert.Single(result.ReturnedTransactionIds));
        Assert.Null(result.ReminingBlock);
        Assert.Equal(3, result.CompetingBlocks.Count);
        Assert.Equal(3, chain.Height);
        TransactionObservation pending = chain.GetTransactionObservation(anchor.TxId);
        Assert.Equal(TransactionChainStatus.Pending, pending.Status);
        Assert.Equal(0, pending.ConfirmationDepth);
        Assert.Null(pending.BlockHash);
        Assert.Equal(anchor.TxId, Assert.Single(chain.GetMempoolTransactions()).TxId);

        BlockProductionResult remined = chain.ProduceBlock(time: 23);
        Assert.Contains(anchor.TxId, remined.IncludedTransactionIds);
        Assert.NotEqual(original.Block.Hash, chain.GetTransactionObservation(anchor.TxId).BlockHash);
        Assert.Equal(TransactionChainStatus.Confirmed, chain.GetTransactionObservation(anchor.TxId).Status);
    }

    [Fact]
    public void ScriptedReorgCanRemineReturnedTransactionInANewBlock()
    {
        SimulatedChain chain = new(SimulatedChain.RequiredChainId);
        UnspentOutput genesis = TestTransactions.GenesisOutput(chain);
        Transaction anchor = TestTransactions.Spend(genesis.OutPoint, genesis.Output.Value, anchoredData: [5, 6, 7]);
        chain.SubmitTransaction(anchor);
        _ = chain.ProduceBlock(time: 10);

        ScriptedReorganizationResult result = chain.ReorganizeTip(
            blockCount: 1,
            firstBlockTime: 20,
            returnTransactionsToMempool: true,
            remineReturnedTransactions: true);

        Assert.NotNull(result.ReminingBlock);
        Assert.Contains(anchor.TxId, result.ReminingBlock.Transactions.Select(transaction => transaction.TxId));
        Assert.Empty(chain.GetMempoolTransactions());
        TransactionObservation observation = chain.GetTransactionObservation(anchor.TxId);
        Assert.Equal(TransactionChainStatus.Confirmed, observation.Status);
        Assert.Equal(result.ReminingBlock.Hash, observation.BlockHash);
        Assert.Equal(1, observation.ConfirmationDepth);
    }

    [Fact]
    public void DroppedTransactionBecomesUnknownWithoutDeletingItsOrphanedBlock()
    {
        SimulatedChain chain = new(SimulatedChain.RequiredChainId);
        UnspentOutput genesis = TestTransactions.GenesisOutput(chain);
        Transaction anchor = TestTransactions.Spend(genesis.OutPoint, genesis.Output.Value, anchoredData: [8]);
        chain.SubmitTransaction(anchor);
        string orphanedBlock = chain.ProduceBlock(time: 10).Block.Hash;
        _ = chain.ReorganizeTip(blockCount: 1, firstBlockTime: 20, returnTransactionsToMempool: false);

        Assert.True(chain.DropTransaction(anchor.TxId));

        Assert.Null(chain.GetTransaction(anchor.TxId));
        Assert.Equal(TransactionChainStatus.Unknown, chain.GetTransactionObservation(anchor.TxId).Status);
        Assert.NotNull(chain.GetBlock(orphanedBlock));
        Assert.False(chain.DropTransaction(anchor.TxId));
    }

    [Fact]
    public void SnapshotRestoresTwiceWithoutCreatingTransactions()
    {
        SimulatedChain original = new(SimulatedChain.RequiredChainId);
        UnspentOutput genesis = TestTransactions.GenesisOutput(original);
        Transaction anchor = TestTransactions.Spend(genesis.OutPoint, genesis.Output.Value, anchoredData: [9, 8, 7]);
        original.SubmitTransaction(anchor);
        original.ProduceBlock(time: 20);
        _ = original.ProduceBlockOn(original.GenesisHash, time: 21, []);

        UnspentOutput active = Assert.Single(original.GetUnspentOutputs());
        Transaction pending = TestTransactions.Spend(active.OutPoint, active.Output.Value, "simkey:after-restore");
        Assert.Equal(MempoolSubmissionStatus.Accepted, original.SubmitTransaction(pending).Status);
        byte[] snapshot = original.CreateSnapshot();
        int knownCount = original.KnownTransactionCount;

        SimulatedChain first = SimulatedChain.Restore(snapshot);
        SimulatedChain second = SimulatedChain.Restore(snapshot);

        Assert.Equal(original.Tip.Hash, first.Tip.Hash);
        Assert.Equal(original.Tip.Hash, second.Tip.Hash);
        Assert.Equal(TestTransactions.DescribeUtxo(original), TestTransactions.DescribeUtxo(first));
        Assert.Equal(TestTransactions.DescribeUtxo(original), TestTransactions.DescribeUtxo(second));
        Assert.Equal(snapshot, first.CreateSnapshot());
        Assert.Equal(snapshot, second.CreateSnapshot());
        Assert.Equal(knownCount, first.KnownTransactionCount);
        Assert.Equal(knownCount, second.KnownTransactionCount);
        Assert.Equal(TransactionChainStatus.Pending, first.GetTransactionObservation(pending.TxId).Status);
        Assert.NotNull(first.GetBlock(original.GetActiveBlocks()[0].Hash));

        BlockProductionResult firstMined = first.ProduceBlock(time: 30);
        BlockProductionResult secondMined = second.ProduceBlock(time: 30);
        Assert.Equal(firstMined.Block.Hash, secondMined.Block.Hash);
        Assert.Equal(knownCount, first.KnownTransactionCount);
        Assert.Equal(1, first.GetConfirmationDepth(pending.TxId));
        Assert.Equal(1, second.GetConfirmationDepth(pending.TxId));
    }

    [Fact]
    public void SnapshotRejectsTrailingBytes()
    {
        SimulatedChain chain = new(SimulatedChain.RequiredChainId);
        byte[] snapshot = chain.CreateSnapshot();
        byte[] tampered = [.. snapshot, (byte)0];

        Assert.Throws<InvalidDataException>(() => SimulatedChain.Restore(tampered));
    }
}
