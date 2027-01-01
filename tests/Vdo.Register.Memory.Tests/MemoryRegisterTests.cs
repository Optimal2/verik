// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Reflection;
using Vdo.Core;
using Vdo.Register.Abstractions;
using Vdo.Register.Conformance;
using Vdo.Register.Memory;
using Xunit.Sdk;

namespace Vdo.Register.Memory.Tests;

[Trait("Adapter", "Memory")]
public sealed class MemoryRegisterTests
{
    private const string Network = "synthetic-memory-specific";

    [Fact]
    public async Task Issue_is_immediately_final_and_receipt_is_explicitly_test_only()
    {
        var register = CreateRegister();
        var signatures = new SyntheticSignatureProvider();
        var fixture = new SyntheticRegisterFixture(
            signatures,
            new RegisterReference("memory", Network, MemoryRegister.ProtocolVersion));
        var issue = fixture.Issue("memory-immediate");

        var result = await register.Issue(issue);

        Assert.Equal(FinalityStatus.Final, result.Status);
        Assert.Equal(FinalityStatus.Final, result.Receipt.Status);
        Assert.Equal("vdo-memory-register-v1", result.Receipt.ProtocolVersion);
        Assert.True(result.Receipt.Details.GetProperty("test_only").GetBoolean());
        Assert.Equal(1, result.Receipt.Details.GetProperty("register_sequence").GetInt64());
    }

    [Fact]
    public async Task Barrier_race_has_one_final_one_conflict_and_no_duplicate_sequence()
    {
        var register = CreateRegister();
        var signatures = new SyntheticSignatureProvider();
        var fixture = new SyntheticRegisterFixture(
            signatures,
            new RegisterReference("memory", Network, MemoryRegister.ProtocolVersion));
        var issue = fixture.Issue("memory-race-base");
        _ = await register.Issue(issue);
        var head = await register.GetHead(issue.Object.ObjectId);
        var first = SyntheticRegisterFixture.Transfer(issue.Object, head, SyntheticSignatureProvider.CreateKey("memory-owner-b"), "memory-race-b");
        var second = SyntheticRegisterFixture.Transfer(issue.Object, head, SyntheticSignatureProvider.CreateKey("memory-owner-c"), "memory-race-c");
        using var barrier = new Barrier(2);

        async Task<TransferOutcome> Run(TransferCommand command)
        {
            await Task.Yield();
            if (!barrier.SignalAndWait(TimeSpan.FromSeconds(30)))
            {
                throw new XunitException("The memory concurrency barrier timed out.");
            }

            try
            {
                return new TransferOutcome(await register.Transfer(command), null);
            }
            catch (RegisterException exception)
            {
                return new TransferOutcome(null, exception);
            }
        }

        var outcomes = await Task.WhenAll(Run(first), Run(second));
        var winner = Assert.Single(outcomes, item => item.Result is not null).Result!;
        var loser = Assert.Single(outcomes, item => item.Error is not null).Error!;
        Assert.Equal(FinalityStatus.Final, winner.Status);
        Assert.Equal(RegisterErrorCodes.ConflictingTransfer, loser.ErrorCode);
        var history = await register.GetHistory(issue.Object.ObjectId, -1, 10);
        Assert.Equal(2, history.Events.Count);
        Assert.Equal([0L, 1L], history.Events.Select(item => item.Sequence).ToArray());
        Assert.Equal(winner.EventHash, history.Events[^1].EventHash);
        Assert.Equal(2, (await register.Replay(null, 10)).Entries.Count);
    }

    [Fact]
    public async Task Rollback_hook_restores_selected_head_and_accepts_competing_signed_branch()
    {
        var signatures = new SyntheticSignatureProvider();
        var fixture = new SyntheticRegisterFixture(
            signatures,
            new RegisterReference("memory", Network, MemoryRegister.ProtocolVersion));
        var register = new MemoryRegister(Network, signatures, signatures);
        var issue = fixture.Issue("memory-rollback-issue");
        _ = await register.Issue(issue);
        var initialHead = await register.GetHead(issue.Object.ObjectId);
        var winner = SyntheticRegisterFixture.Transfer(
            issue.Object, initialHead, SyntheticSignatureProvider.CreateKey("memory-owner-b"), "memory-rollback-winner");
        _ = await register.Transfer(winner);
        var originalReceipt = await register.GetReceipt(issue.Object.ObjectId, winner.Event.EventHash);
        var originalObjectBytes = VdoJson.SerializeObject(issue.Object);
        var originalEventBytes = VdoJson.SerializeEvent(winner.Event);
        var originalReceiptBytes = VdoJson.SerializeReceipt(originalReceipt);

        register.RollbackToHeadForTest(issue.Object.ObjectId, initialHead.EventHash);

        var restoredHead = await register.GetHead(issue.Object.ObjectId);
        Assert.Equal(initialHead.EventHash, restoredHead.EventHash);
        Assert.Equal(FinalityStatus.Final, restoredHead.ReceiptStatus);
        var reorgedReceipt = await register.GetReceipt(issue.Object.ObjectId, winner.Event.EventHash);
        Assert.Equal(FinalityStatus.Reorged, reorgedReceipt.Status);
        Assert.NotEqual(originalReceipt.ReceiptHash, reorgedReceipt.ReceiptHash);
        HashBindings.ValidateReceiptHash(reorgedReceipt);
        var repeated = await register.Transfer(winner);
        Assert.Equal(FinalityStatus.Reorged, repeated.Status);
        Assert.Equal(reorgedReceipt.ReceiptHash, repeated.Receipt.ReceiptHash);
        Assert.Equal(issue.Event.EventHash, Assert.Single((await register.GetHistory(issue.Object.ObjectId, -1, 10)).Events).EventHash);
        Assert.Equal(issue.Event.EventHash, Assert.Single((await register.Replay(null, 10)).Entries).Event.EventHash);

        var competitor = SyntheticRegisterFixture.Transfer(
            issue.Object, initialHead, SyntheticSignatureProvider.CreateKey("memory-owner-c"), "memory-rollback-competitor");
        var competitorResult = await register.Transfer(competitor);

        Assert.Equal(FinalityStatus.Final, competitorResult.Status);
        Assert.Equal(competitor.Event.EventHash, (await register.GetHead(issue.Object.ObjectId)).EventHash);
        Assert.Equal(
            [issue.Event.EventHash, competitor.Event.EventHash],
            (await register.GetHistory(issue.Object.ObjectId, -1, 10)).Events.Select(item => item.EventHash).ToArray());
        Assert.Equal(FinalityStatus.Reorged, (await register.GetReceipt(issue.Object.ObjectId, winner.Event.EventHash)).Status);
        var divergent = winner with { IdempotencyKey = "memory-rollback-divergence" };
        var fork = await Assert.ThrowsAsync<RegisterException>(() => register.Transfer(divergent));
        Assert.Equal(RegisterErrorCodes.ConflictingTransfer, fork.ErrorCode);
        Assert.Equal(competitor.Event.EventHash, fork.Details["actual_head_event_hash"]);
        Assert.Equal(initialHead.EventHash, fork.Details["expected_previous_hash"]);
        Assert.Equal(originalObjectBytes, VdoJson.SerializeObject(issue.Object));
        Assert.Equal(originalEventBytes, VdoJson.SerializeEvent(winner.Event));
        Assert.Equal(originalReceiptBytes, VdoJson.SerializeReceipt(originalReceipt));
    }

    [Fact]
    public async Task Rollback_hook_rejects_unknown_head_without_changing_active_history()
    {
        var register = CreateRegister();
        var signatures = new SyntheticSignatureProvider();
        var fixture = new SyntheticRegisterFixture(
            signatures,
            new RegisterReference("memory", Network, MemoryRegister.ProtocolVersion));
        var issue = fixture.Issue("memory-rollback-unknown");
        _ = await register.Issue(issue);
        var initialHead = await register.GetHead(issue.Object.ObjectId);
        var transfer = SyntheticRegisterFixture.Transfer(
            issue.Object, initialHead, SyntheticSignatureProvider.CreateKey("memory-owner-b"), "memory-rollback-unknown-transfer");
        _ = await register.Transfer(transfer);

        var error = Assert.Throws<RegisterException>(() =>
            register.RollbackToHeadForTest(issue.Object.ObjectId, Base64Url.Encode(new byte[32])));

        Assert.Equal(RegisterErrorCodes.NotFound, error.ErrorCode);
        Assert.Equal(transfer.Event.EventHash, (await register.GetHead(issue.Object.ObjectId)).EventHash);
        Assert.Equal(2, (await register.GetHistory(issue.Object.ObjectId, -1, 10)).Events.Count);
        Assert.Equal(FinalityStatus.Final, (await register.GetReceipt(issue.Object.ObjectId, transfer.Event.EventHash)).Status);
    }

    [Fact]
    public void Rollback_hook_is_internal_and_absent_from_public_register_contract()
    {
        const string methodName = "RollbackToHeadForTest";
        Assert.Null(typeof(IRegister).GetMethod(methodName));
        Assert.Null(typeof(MemoryRegister).GetMethod(methodName, BindingFlags.Public | BindingFlags.Instance));
        var hook = typeof(MemoryRegister).GetMethod(methodName, BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(hook);
        Assert.True(hook.IsAssembly);
    }

    [Fact]
    public async Task New_instance_is_empty_and_does_not_claim_persistence()
    {
        var signatures = new SyntheticSignatureProvider();
        var fixture = new SyntheticRegisterFixture(
            signatures,
            new RegisterReference("memory", Network, MemoryRegister.ProtocolVersion));
        var first = CreateRegister();
        var issue = fixture.Issue("memory-not-persistent");
        _ = await first.Issue(issue);
        var second = CreateRegister();

        var error = await Assert.ThrowsAsync<RegisterException>(() => second.GetObject(issue.Object.ObjectId));
        Assert.Equal(RegisterErrorCodes.NotFound, error.ErrorCode);
        Assert.Empty((await second.Replay(null, 10)).Entries);
    }

    private static MemoryRegister CreateRegister()
    {
        var signatures = new SyntheticSignatureProvider();
        return new MemoryRegister(Network, signatures, signatures);
    }

    private sealed record TransferOutcome(CommitResult? Result, RegisterException? Error);
}
