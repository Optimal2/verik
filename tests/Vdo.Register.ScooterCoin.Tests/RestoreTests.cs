// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using ScooterCoinSim;
using Vdo.Core;
using Vdo.Register.Abstractions;
using Vdo.Register.Conformance;

namespace Vdo.Register.ScooterCoin.Tests;

public sealed class RestoreTests
{
    [Fact]
    public async Task Chain_and_index_restore_twice_preserves_head_utxo_history_and_idempotency()
    {
        using var environment = new ScooterCoinTestEnvironment();
        IssueCommand issue = environment.Fixture().Issue("p09-restore-base");
        _ = await environment.Register.Issue(issue);
        HeadRecord oldHead = await environment.Register.GetHead(issue.Object.ObjectId);
        TransferCommand transfer = SyntheticRegisterFixture.Transfer(
            issue.Object,
            oldHead,
            SyntheticSignatureProvider.CreateKey("synthetic-owner-b"),
            "p09-restore-transfer");
        _ = await environment.Register.Transfer(transfer);
        ScooterCoinRegisterBackup backup = await environment.Register.CreateBackup();
        byte[] snapshot = environment.Chain.CreateSnapshot();
        int knownCount = environment.Chain.KnownTransactionCount;
        string expectedUtxo = Describe(environment.Chain);
        HeadRecord expectedHead = await environment.Register.GetHead(issue.Object.ObjectId);

        SimulatedChain firstChain = SimulatedChain.Restore(snapshot);
        SimulatedChain secondChain = SimulatedChain.Restore(snapshot);
        using ScooterCoinRegister first = await ScooterCoinRegister.Restore(
            backup, new SimulatedScooterCoinChain(firstChain), environment.Signatures, environment.Signatures, environment.Options);
        using ScooterCoinRegister second = await ScooterCoinRegister.Restore(
            backup, new SimulatedScooterCoinChain(secondChain), environment.Signatures, environment.Signatures, environment.Options);

        Assert.Equal(expectedHead, await first.GetHead(issue.Object.ObjectId));
        Assert.Equal(expectedHead, await second.GetHead(issue.Object.ObjectId));
        Assert.Equal(expectedUtxo, Describe(firstChain));
        Assert.Equal(expectedUtxo, Describe(secondChain));
        Assert.Equal(knownCount, firstChain.KnownTransactionCount);
        Assert.Equal(knownCount, secondChain.KnownTransactionCount);
        Assert.Equal(snapshot, firstChain.CreateSnapshot());
        Assert.Equal(snapshot, secondChain.CreateSnapshot());
        Assert.Equal(
            (await environment.Register.Replay(null, 10)).Entries.Select(item => item.Event.EventHash),
            (await first.Replay(null, 10)).Entries.Select(item => item.Event.EventHash));

        CommitResult repeated = await first.Transfer(transfer);
        Assert.Equal(transfer.Event.EventHash, repeated.EventHash);
        Assert.Equal(knownCount, firstChain.KnownTransactionCount);
        Assert.Equal(2, (await second.GetHistory(issue.Object.ObjectId, -1, 10)).Events.Count);
    }

    private static string Describe(SimulatedChain chain) => string.Join(";", chain.GetUnspentOutputs().Select(item =>
        $"{item.OutPoint}={item.Output.Value}:{item.Output.Script}"));
}
