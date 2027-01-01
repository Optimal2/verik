// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text.Json;
using ScooterCoinSim;
using Vdo.Core;
using Vdo.Register.Abstractions;
using Vdo.Register.Conformance;

namespace Vdo.Register.ScooterCoin.Tests;

public sealed class TransferTests
{
    [Fact]
    public async Task Issue_and_transfer_have_one_object_output_and_verifiable_full_history()
    {
        using var environment = new ScooterCoinTestEnvironment();
        var fixture = environment.Fixture();
        IssueCommand issue = fixture.Issue("p09-issue-transfer");
        CommitResult issued = await environment.Register.Issue(issue);
        HeadRecord oldHead = await environment.Register.GetHead(issue.Object.ObjectId);
        KeyReference recipient = SyntheticSignatureProvider.CreateKey("synthetic-owner-b");
        TransferCommand transfer = SyntheticRegisterFixture.Transfer(issue.Object, oldHead, recipient, "p09-transfer");
        CommitResult transferred = await environment.Register.Transfer(transfer);

        Assert.Equal(FinalityStatus.Final, transferred.Status);
        Assert.Equal(ScooterCoinRegister.ProtocolVersion, transferred.Receipt.ProtocolVersion);
        Assert.Equal("authoritative", transferred.Receipt.Role);
        HistoryPage history = await environment.Register.GetHistory(issue.Object.ObjectId, -1, 10);
        VdoReceipt[] receipts = await Task.WhenAll(history.Events.Select(item =>
            environment.Register.GetReceipt(issue.Object.ObjectId, item.EventHash)));
        Assert.True(ScooterCoinReceiptVerifier.VerifyTransferHistory(
            issue.Object,
            history.Events,
            receipts,
            environment.Signatures));
        UnspentOutput objectOutput = Assert.Single(environment.Chain.GetUnspentOutputs(), item =>
            item.Output.Script.StartsWith("simkey:vdo1_", StringComparison.Ordinal));
        Assert.Equal(1, objectOutput.Output.Value);
        Assert.Contains(transfer.Event.EventHash, objectOutput.Output.Script, StringComparison.Ordinal);
        Assert.Contains(recipient.KeyId["vdo-key:".Length..], objectOutput.Output.Script, StringComparison.Ordinal);
        Assert.Equal(recipient, (await environment.Register.GetHead(issue.Object.ObjectId)).Owner);
    }

    [Fact]
    public async Task Competing_transfers_never_create_two_active_object_outputs()
    {
        using var environment = new ScooterCoinTestEnvironment();
        var fixture = environment.Fixture();
        IssueCommand issue = fixture.Issue("p09-double-spend-base");
        _ = await environment.Register.Issue(issue);
        HeadRecord head = await environment.Register.GetHead(issue.Object.ObjectId);
        TransferCommand winner = SyntheticRegisterFixture.Transfer(
            issue.Object, head, SyntheticSignatureProvider.CreateKey("synthetic-owner-b"), "p09-double-spend-winner");
        TransferCommand loser = SyntheticRegisterFixture.Transfer(
            issue.Object, head, SyntheticSignatureProvider.CreateKey("synthetic-owner-c"), "p09-double-spend-loser");
        _ = await environment.Register.Transfer(winner);

        RegisterException error = await Assert.ThrowsAsync<RegisterException>(() => environment.Register.Transfer(loser));
        Assert.Equal(RegisterErrorCodes.ConflictingTransfer, error.ErrorCode);
        Assert.Single(environment.Chain.GetUnspentOutputs(), item =>
            item.Output.Script.StartsWith("simkey:vdo1_", StringComparison.Ordinal));
        HistoryPage history = await environment.Register.GetHistory(issue.Object.ObjectId, -1, 10);
        Assert.Equal(2, history.Events.Count);
        Assert.Equal(winner.Event.EventHash, history.Events[^1].EventHash);
    }

    [Fact]
    public async Task Exact_retry_reuses_transaction_and_history()
    {
        using var environment = new ScooterCoinTestEnvironment();
        var fixture = environment.Fixture();
        IssueCommand issue = fixture.Issue("p09-retry-base");
        _ = await environment.Register.Issue(issue);
        HeadRecord head = await environment.Register.GetHead(issue.Object.ObjectId);
        TransferCommand transfer = SyntheticRegisterFixture.Transfer(
            issue.Object, head, SyntheticSignatureProvider.CreateKey("synthetic-owner-b"), "p09-retry");
        CommitResult first = await environment.Register.Transfer(transfer);
        int knownCount = environment.Chain.KnownTransactionCount;

        CommitResult second = await environment.Register.Transfer(transfer);
        Assert.Equal(first, second);
        Assert.Equal(knownCount, environment.Chain.KnownTransactionCount);
        Assert.Equal(2, (await environment.Register.GetHistory(issue.Object.ObjectId, -1, 10)).Events.Count);
    }

    [Fact]
    public async Task Invalid_transfer_signature_is_rejected_before_chain_submission()
    {
        using var environment = new ScooterCoinTestEnvironment();
        var fixture = environment.Fixture();
        IssueCommand issue = fixture.Issue("p09-invalid-signature-base");
        _ = await environment.Register.Issue(issue);
        HeadRecord head = await environment.Register.GetHead(issue.Object.ObjectId);
        TransferCommand transfer = SyntheticRegisterFixture.Transfer(
            issue.Object, head, SyntheticSignatureProvider.CreateKey("synthetic-owner-b"), "p09-invalid-signature");
        transfer = transfer with { Event = SyntheticRegisterFixture.WithInvalidActorSignature(transfer.Event) };
        int knownCount = environment.Chain.KnownTransactionCount;

        RegisterException error = await Assert.ThrowsAsync<RegisterException>(() => environment.Register.Transfer(transfer));
        Assert.Equal(RegisterErrorCodes.InvalidSignature, error.ErrorCode);
        Assert.Equal(knownCount, environment.Chain.KnownTransactionCount);
        Assert.Empty(environment.Chain.GetMempoolTransactions());
        Assert.Single((await environment.Register.GetHistory(issue.Object.ObjectId, -1, 10)).Events);
    }

    [Fact]
    public async Task Confirmation_depth_controls_pending_and_final_status()
    {
        using var environment = new ScooterCoinTestEnvironment(produceBlockOnSubmit: false, requiredConfirmationDepth: 2);
        IssueCommand issue = environment.Fixture().Issue("p09-depth");
        CommitResult pending = await environment.Register.Issue(issue);
        Assert.Equal(FinalityStatus.Pending, pending.Status);
        _ = environment.Chain.ProduceBlock(100);
        Assert.Equal(FinalityStatus.Pending, (await environment.Register.GetReceipt(issue.Object.ObjectId, issue.Event.EventHash)).Status);
        Assert.Equal(FinalityStatus.Pending, (await environment.Register.GetHead(issue.Object.ObjectId)).ReceiptStatus);

        _ = environment.Chain.ProduceBlock(101);
        VdoReceipt final = await environment.Register.GetReceipt(issue.Object.ObjectId, issue.Event.EventHash);
        Assert.Equal(FinalityStatus.Final, final.Status);
        Assert.Equal(2, final.Details.GetProperty("confirmation_depth").GetInt32());
        Assert.Equal(2, final.Details.GetProperty("required_confirmation_depth").GetInt32());
    }
}
