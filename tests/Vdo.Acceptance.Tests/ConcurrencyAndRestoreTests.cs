// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using Vdo.Core;
using Vdo.Register.Abstractions;
using Vdo.Register.Memory;
using Xunit.Sdk;

namespace Vdo.Acceptance.Tests;

public sealed class ConcurrencyAndRestoreTests
{
    [Fact]
    public async Task ConcurrentConflictingTransfersHaveExactlyOneWinner()
    {
        var harness = new CoreAcceptanceHarness();
        var issue = harness.CreateIssue("core-race-issue");
        _ = await harness.Register.Issue(issue);
        var head = await harness.Register.GetHead(issue.Object.ObjectId);
        var toB = CoreAcceptanceHarness.CreateTransfer(issue.Object, head, harness.OwnerA, harness.OwnerB, "core-race-b");
        var toC = CoreAcceptanceHarness.CreateTransfer(issue.Object, head, harness.OwnerA, harness.OwnerC, "core-race-c");
        using var barrier = new Barrier(2);

        async Task<TransferOutcome> Run(TransferCommand command)
        {
            await Task.Yield();
            if (!barrier.SignalAndWait(TimeSpan.FromSeconds(30)))
            {
                throw new XunitException("The core acceptance concurrency barrier timed out.");
            }

            try
            {
                return new TransferOutcome(await harness.Register.Transfer(command), null);
            }
            catch (RegisterException exception)
            {
                return new TransferOutcome(null, exception);
            }
        }

        var outcomes = await Task.WhenAll(Run(toB), Run(toC));
        var winner = Assert.Single(outcomes, item => item.Result is not null).Result!;
        var loser = Assert.Single(outcomes, item => item.Error is not null).Error!;
        Assert.Equal(FinalityStatus.Final, winner.Status);
        Assert.Equal(RegisterErrorCodes.ConflictingTransfer, loser.ErrorCode);

        var history = await harness.Register.GetHistory(issue.Object.ObjectId, -1, 10);
        Assert.Equal(2, history.Events.Count);
        Assert.Equal(winner.EventHash, history.Events[^1].EventHash);
        var resultingHead = await harness.Register.GetHead(issue.Object.ObjectId);
        Assert.Equal(winner.EventHash, resultingHead.EventHash);
        Assert.True(
            resultingHead.Owner == harness.OwnerB.Public || resultingHead.Owner == harness.OwnerC.Public,
            "The single winner must be either B or C.");
    }

    [Fact]
    public async Task ExportedMemoryStateRestoresIdenticalHeadsEventsAndReceiptHashes()
    {
        var harness = new CoreAcceptanceHarness();
        var issue = harness.CreateIssue("core-restore-issue");
        _ = await harness.Register.Issue(issue);
        var firstHead = await harness.Register.GetHead(issue.Object.ObjectId);
        _ = await harness.Register.Transfer(
            CoreAcceptanceHarness.CreateTransfer(issue.Object, firstHead, harness.OwnerA, harness.OwnerB, "core-restore-transfer-b"));
        var secondHead = await harness.Register.GetHead(issue.Object.ObjectId);
        _ = await harness.Register.Transfer(
            CoreAcceptanceHarness.CreateTransfer(issue.Object, secondHead, harness.OwnerB, harness.OwnerC, "core-restore-transfer-c"));

        var replay = await harness.Register.Replay(null, MemoryRegister.MaxPageSize);
        Assert.Equal(3, replay.Entries.Count);
        var exported = await harness.ExportProofAsync(harness.Register, issue.Object.ObjectId);
        var exportedBytes = VdoJson.SerializeProof(exported);

        var restored = await harness.RestoreFromProofBytesAsync(exportedBytes);
        var restoredHead = await restored.GetHead(issue.Object.ObjectId);
        var restoredHistory = await restored.GetHistory(issue.Object.ObjectId, -1, MemoryRegister.MaxPageSize);

        Assert.Equal(exported.Head.Sequence, restoredHead.Sequence);
        Assert.Equal(exported.Head.EventHash, restoredHead.EventHash);
        Assert.Equal(exported.Head.State, restoredHead.State);
        Assert.Equal(exported.Head.Owner, restoredHead.Owner);
        Assert.Equal(exported.History.Select(item => item.EventHash), restoredHistory.Events.Select(item => item.EventHash));
        foreach (var historyEvent in exported.History)
        {
            var originalReceipt = await harness.Register.GetReceipt(issue.Object.ObjectId, historyEvent.EventHash);
            var restoredReceipt = await restored.GetReceipt(issue.Object.ObjectId, historyEvent.EventHash);
            Assert.Equal(originalReceipt.ReceiptHash, restoredReceipt.ReceiptHash);
        }
    }

    private sealed record TransferOutcome(CommitResult? Result, RegisterException? Error);
}
