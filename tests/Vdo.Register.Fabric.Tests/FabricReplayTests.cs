// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using Vdo.Core;
using Vdo.Register.Abstractions;
using Vdo.Register.Conformance;

namespace Vdo.Register.Fabric.Tests;

[Trait("KraverFabricSim", "true")]
public sealed class FabricReplayTests
{
    [Fact]
    public async Task Reset_peer_replays_same_head_and_event_hashes_and_rejects_wrong_genesis()
    {
        using var environment = new FabricTestEnvironment();
        var issue = environment.Fixture().Issue("replay-issue");
        _ = await environment.Register.Issue(issue);
        HeadRecord head = await environment.Register.GetHead(issue.Object.ObjectId);
        var transfer = SyntheticRegisterFixture.Transfer(issue.Object, head,
            SyntheticSignatureProvider.CreateKey("synthetic-owner-b"), "replay-transfer");
        _ = await environment.Register.Transfer(transfer);
        HistoryPage originalHistory = await environment.Register.GetHistory(issue.Object.ObjectId, -1, 10);
        HeadRecord originalHead = await environment.Register.GetHead(issue.Object.ObjectId);

        FabricLedgerSimulator replayed = environment.Ledger.CreateReplayedPeer(environment.Options.GenesisHash);
        var gateway = new SimulatedFabricGateway(replayed, environment.Org1);
        var register = new FabricRegister(gateway, environment.Signatures, environment.Signatures, environment.Options);
        HeadRecord replayedHead = await register.GetHead(issue.Object.ObjectId);
        HistoryPage replayedHistory = await register.GetHistory(issue.Object.ObjectId, -1, 10);
        Assert.Equal(originalHead.EventHash, replayedHead.EventHash);
        Assert.Equal(originalHead.Sequence, replayedHead.Sequence);
        Assert.Equal(originalHistory.Events.Select(item => item.EventHash), replayedHistory.Events.Select(item => item.EventHash));
        Assert.Equal(originalHistory.Events.Select(item => VdoJson.SerializeEvent(item)), replayedHistory.Events.Select(item => VdoJson.SerializeEvent(item)));

        var error = Assert.Throws<FabricGatewayException>(() => environment.Ledger.CreateReplayedPeer(new string('f', 64)));
        Assert.Equal(RegisterErrorCodes.PolicyDenied, error.ErrorCode);
    }

    [Fact]
    public async Task Replay_never_applies_invalid_mvcc_transaction()
    {
        using var environment = new FabricTestEnvironment();
        var issue = environment.Fixture().Issue("invalid-replay-issue");
        _ = await environment.Register.Issue(issue);
        HeadRecord head = await environment.Register.GetHead(issue.Object.ObjectId);
        var first = SyntheticRegisterFixture.Transfer(issue.Object, head, SyntheticSignatureProvider.CreateKey("synthetic-owner-b"), "invalid-replay-first");
        var second = SyntheticRegisterFixture.Transfer(issue.Object, head, SyntheticSignatureProvider.CreateKey("synthetic-owner-c"), "invalid-replay-second");
        using var barrier = new Barrier(2);
        environment.Gateway.BeforeCommit = async cancellationToken =>
        {
            await Task.Yield();
            _ = barrier.SignalAndWait(TimeSpan.FromSeconds(30), cancellationToken);
        };
        Task[] writes = [environment.Register.Transfer(first), environment.Register.Transfer(second)];
        await Task.WhenAll(writes.Select(async write =>
        {
            try { await write; } catch (RegisterException exception) { Assert.Equal(RegisterErrorCodes.ConflictingTransfer, exception.ErrorCode); }
        }));

        FabricLedgerSimulator replayed = environment.Ledger.CreateReplayedPeer(environment.Options.GenesisHash);
        var register = new FabricRegister(new SimulatedFabricGateway(replayed, environment.Org1),
            environment.Signatures, environment.Signatures, environment.Options);
        Assert.Equal(2, (await register.GetHistory(issue.Object.ObjectId, -1, 10)).Events.Count);
        Assert.Contains(replayed.Blocks, item => item.ValidationCode == Hyperledger.Fabric.Protos.TxValidationCode.MvccReadConflict);
    }
}
