// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

namespace ScooterCoinSim.Tests;

internal static class TestTransactions
{
    internal static UnspentOutput GenesisOutput(SimulatedChain chain) =>
        Assert.Single(chain.GetUnspentOutputs());

    internal static Transaction Spend(
        OutPoint input,
        long value,
        string recipient = "simkey:alice",
        byte[]? anchoredData = null)
    {
        List<TransactionOutput> outputs = [TransactionOutput.PayToSyntheticKey(value, recipient)];
        if (anchoredData is not null)
        {
            outputs.Add(TransactionOutput.CreateDataCarrier(anchoredData));
        }

        return new Transaction([new TransactionInput(input)], outputs);
    }

    internal static Transaction SyntheticWithoutInputs(int marker) =>
        new([], [TransactionOutput.PayToSyntheticKey(marker + 1, $"simkey:marker-{marker}")]);

    internal static string DescribeUtxo(SimulatedChain chain) =>
        string.Join(";", chain.GetUnspentOutputs().Select(entry =>
            $"{entry.OutPoint}={entry.Output.Value}:{entry.Output.Script}:{Convert.ToHexString(entry.Output.Data.Span)}"));
}
