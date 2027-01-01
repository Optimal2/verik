// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

namespace ScooterCoinSim.Tests;

public sealed class LedgerTests
{
    [Fact]
    public void DataCarrierIsBoundedAndExcludedFromUtxo()
    {
        SimulatedChain chain = new(SimulatedChain.RequiredChainId);
        UnspentOutput genesis = TestTransactions.GenesisOutput(chain);
        byte[] payload = new byte[80];
        payload[0] = 42;
        Transaction anchor = TestTransactions.Spend(genesis.OutPoint, genesis.Output.Value, anchoredData: payload);

        Assert.Equal(MempoolSubmissionStatus.Accepted, chain.SubmitTransaction(anchor).Status);
        chain.ProduceBlock(time: 10);

        Assert.Equal(0, anchor.Outputs[1].Value);
        Assert.Equal(TransactionOutput.DataCarrierScript, anchor.Outputs[1].Script);
        Assert.DoesNotContain(chain.GetUnspentOutputs(), entry => entry.OutPoint.OutputIndex == 1);
        Assert.Contains(chain.GetUnspentOutputs(), entry => entry.OutPoint.TransactionId == anchor.TxId && entry.OutPoint.OutputIndex == 0);

        Transaction spendData = TestTransactions.Spend(new OutPoint(anchor.TxId, 1), 1);
        MempoolSubmissionResult result = chain.SubmitTransaction(spendData);
        Assert.Equal(MempoolSubmissionStatus.Invalid, result.Status);
    }

    [Fact]
    public void DataCarrierLimitDefaultsToEightyAndCanBeConfigured()
    {
        SimulatedChain defaultChain = new(SimulatedChain.RequiredChainId);
        UnspentOutput defaultGenesis = TestTransactions.GenesisOutput(defaultChain);
        Transaction oversized = TestTransactions.Spend(defaultGenesis.OutPoint, defaultGenesis.Output.Value, anchoredData: new byte[81]);
        Assert.Equal(MempoolSubmissionStatus.Invalid, defaultChain.SubmitTransaction(oversized).Status);

        SimulatedChain smallChain = new(SimulatedChain.RequiredChainId, dataCarrierSizeLimit: 4);
        UnspentOutput smallGenesis = TestTransactions.GenesisOutput(smallChain);
        Transaction fiveBytes = TestTransactions.Spend(smallGenesis.OutPoint, smallGenesis.Output.Value, anchoredData: new byte[5]);
        Transaction fourBytes = TestTransactions.Spend(smallGenesis.OutPoint, smallGenesis.Output.Value, anchoredData: new byte[4]);

        Assert.Equal(MempoolSubmissionStatus.Invalid, smallChain.SubmitTransaction(fiveBytes).Status);
        Assert.Equal(MempoolSubmissionStatus.Accepted, smallChain.SubmitTransaction(fourBytes).Status);
        Assert.Throws<ArgumentOutOfRangeException>(() => new SimulatedChain(SimulatedChain.RequiredChainId, -1));
    }

    [Fact]
    public void OnlyObviouslySyntheticKeyScriptsAreAvailable()
    {
        TransactionOutput output = TransactionOutput.PayToSyntheticKey(25, "simkey:object-A_1");
        Assert.Equal("simkey:object-A_1", output.Script);
        Assert.Throws<ArgumentException>(() => TransactionOutput.PayToSyntheticKey(25, "1BoatSLRHtKNngkdXEeobR76b53LETtpyT"));
        Assert.Throws<ArgumentException>(() => TransactionOutput.PayToSyntheticKey(25, "simkey:"));
        Assert.Throws<ArgumentOutOfRangeException>(() => TransactionOutput.PayToSyntheticKey(0, "simkey:alice"));
    }

    [Fact]
    public void TransactionValuesMustBalanceWithoutAFeeModel()
    {
        SimulatedChain chain = new(SimulatedChain.RequiredChainId);
        UnspentOutput genesis = TestTransactions.GenesisOutput(chain);
        Transaction transaction = TestTransactions.Spend(genesis.OutPoint, genesis.Output.Value - 1);

        MempoolSubmissionResult result = chain.SubmitTransaction(transaction);
        Assert.Equal(MempoolSubmissionStatus.Invalid, result.Status);
        Assert.Contains("balance", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void ForeignChainIdIsRejectedAndGenesisIsDeterministic()
    {
        SimulatedChain first = new("scootercoin-simnet");
        SimulatedChain second = new("scootercoin-simnet");

        Assert.Equal(first.GenesisHash, second.GenesisHash);
        Assert.Equal("scootercoin-simnet", first.ChainId);
        Assert.Throws<ArgumentException>(() => new SimulatedChain("scootercoin-mainnet"));
        Assert.Throws<ArgumentException>(() => new SimulatedChain("ScooterCoin-SimNet"));
    }
}
