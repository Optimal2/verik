// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

namespace ScooterCoinSim.Tests;

public sealed class AdapterBoundaryTests
{
    [Fact]
    public void CanonicalTransactionParserAndKnownTransactionLookupSupportTheAdapter()
    {
        SimulatedChain chain = new(SimulatedChain.RequiredChainId);
        UnspentOutput genesis = TestTransactions.GenesisOutput(chain);
        Transaction transaction = TestTransactions.Spend(genesis.OutPoint, genesis.Output.Value, anchoredData: [1, 2, 3]);
        Assert.Equal(MempoolSubmissionStatus.Accepted, chain.SubmitTransaction(transaction).Status);

        Transaction parsed = Transaction.FromCanonicalBytes(transaction.ToCanonicalBytes());

        Assert.Equal(transaction.TxId, parsed.TxId);
        Assert.Equal(transaction.ToCanonicalBytes(), parsed.ToCanonicalBytes());
        Assert.Same(transaction, chain.GetTransaction(transaction.TxId));
        Assert.Null(chain.GetTransaction(new string('0', 64)));
        Assert.Throws<InvalidDataException>(() => Transaction.FromCanonicalBytes([.. transaction.ToCanonicalBytes(), 0]));
    }
}
