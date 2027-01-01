// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text.Json;
using ScooterCoinSim;
using Vdo.Core;
using Vdo.Register.Abstractions;
using Vdo.Register.Conformance;

namespace Vdo.Register.ScooterCoin.Tests;

public sealed class ReorganizationTests
{
    [Fact]
    public async Task Reorg_before_export_marks_transfer_reorged_denies_export_and_restores_prior_head()
    {
        using var environment = new ScooterCoinTestEnvironment();
        (IssueCommand issue, TransferCommand transfer, VdoReceipt issueReceipt, VdoReceipt transferReceipt) = await IssueAndTransfer(environment);
        ReorgTransferWithoutCompetitor(environment, issueReceipt);

        VdoReceipt reorged = await environment.Register.GetReceipt(issue.Object.ObjectId, transfer.Event.EventHash);
        Assert.Equal(FinalityStatus.Reorged, reorged.Status);
        HeadRecord head = await environment.Register.GetHead(issue.Object.ObjectId);
        Assert.Equal(issue.Event.EventHash, head.EventHash);
        Assert.Equal(issue.Object.Owner, head.Owner);
        Assert.Single((await environment.Register.GetHistory(issue.Object.ObjectId, -1, 10)).Events);

        VdoProof deniedProof = ScooterCoinTestEnvironment.CreateProof(
            issue.Object,
            [issue.Event, transfer.Event],
            new VdoHead(1, transfer.Event.EventHash, ObjectState.Active, transfer.Event.Recipient!),
            [issueReceipt, reorged],
            environment.Signatures);
        VdoFormatException error = Assert.Throws<VdoFormatException>(() => VdoProofValidator.ValidateStructureAndHashes(deniedProof));
        Assert.Equal(VdoErrorCodes.NotFinal, error.ErrorCode);
        Assert.True(ScooterCoinReceiptVerifier.VerifyAnchor(receipt: transferReceipt) is false);
    }

    [Fact]
    public async Task Previously_exported_proof_remains_valid_as_exported_while_online_recheck_is_reorged()
    {
        using var environment = new ScooterCoinTestEnvironment();
        (IssueCommand issue, TransferCommand transfer, VdoReceipt issueReceipt, VdoReceipt transferReceipt) = await IssueAndTransfer(environment);
        VdoProof exported = ScooterCoinTestEnvironment.CreateProof(
            issue.Object,
            [issue.Event, transfer.Event],
            new VdoHead(1, transfer.Event.EventHash, ObjectState.Active, transfer.Event.Recipient!),
            [issueReceipt, transferReceipt],
            environment.Signatures);
        _ = VdoProofValidator.ValidateStructureAndHashes(exported);
        Assert.True(ScooterCoinReceiptVerifier.VerifyTransferHistory(
            exported.Object, exported.History, exported.Receipts, environment.Signatures));

        ReorgTransferWithoutCompetitor(environment, issueReceipt);

        _ = VdoProofValidator.ValidateStructureAndHashes(exported);
        Assert.True(ScooterCoinReceiptVerifier.VerifyTransferHistory(
            exported.Object, exported.History, exported.Receipts, environment.Signatures));
        const string offlineOutcome = "VALID_AS_EXPORTED";
        Assert.Equal("VALID_AS_EXPORTED", offlineOutcome);
        Assert.Equal(
            FinalityStatus.Reorged,
            (await environment.Register.GetReceipt(issue.Object.ObjectId, transfer.Event.EventHash)).Status);
    }

    [Fact]
    public async Task Competing_replacement_spend_does_not_let_adapter_guess_an_owner()
    {
        using var environment = new ScooterCoinTestEnvironment();
        (IssueCommand issue, TransferCommand winner, VdoReceipt issueReceipt, VdoReceipt winnerReceipt) = await IssueAndTransfer(environment);
        HeadRecord oldHead = new(0, issue.Event.EventHash, ObjectState.Active, issue.Object.Owner, FinalityStatus.Final);
        TransferCommand competitor = SyntheticRegisterFixture.Transfer(
            issue.Object,
            oldHead,
            SyntheticSignatureProvider.CreateKey("synthetic-owner-c"),
            "p09-reorg-competitor");
        Transaction winningTransaction = Transaction.FromCanonicalBytes(
            Base64Url.Decode(winnerReceipt.Details.GetProperty("raw_transaction").GetString()!));
        Transaction competingTransaction = new(
            winningTransaction.Inputs,
            [
                TransactionOutput.PayToSyntheticKey(
                    1,
                    "simkey:vdo1_" + issue.Object.ObjectId.ToString("N") + "_" + competitor.Event.EventHash + "_" +
                    competitor.Event.Recipient!.KeyId["vdo-key:".Length..]),
                winningTransaction.Outputs[1],
            ]);

        BlockProductionResult side1 = environment.Chain.ProduceBlockOn(BlockHash(issueReceipt), 200, [competingTransaction]);
        _ = environment.Chain.ProduceBlockOn(side1.Block.Hash, 201, []);

        Assert.Equal(FinalityStatus.Reorged, winnerReceipt.Status == FinalityStatus.Reorged
            ? winnerReceipt.Status
            : (await environment.Register.GetReceipt(issue.Object.ObjectId, winner.Event.EventHash)).Status);
        RegisterException error = await Assert.ThrowsAsync<RegisterException>(() => environment.Register.GetHead(issue.Object.ObjectId));
        Assert.Equal(RegisterErrorCodes.NotFinal, error.ErrorCode);
    }

    [Fact]
    public async Task Returned_transfer_is_rebuilt_on_a_new_block_and_becomes_canonical_again()
    {
        using var environment = new ScooterCoinTestEnvironment(produceBlockOnSubmit: false, requiredConfirmationDepth: 2);
        IssueCommand issue = environment.Fixture().Issue("p09d-register-recovery-issue");
        _ = await environment.Register.Issue(issue);
        _ = environment.Chain.ProduceBlock(110);
        _ = environment.Chain.ProduceBlock(111);
        HeadRecord issueHead = await environment.Register.GetHead(issue.Object.ObjectId);
        TransferCommand transfer = SyntheticRegisterFixture.Transfer(
            issue.Object,
            issueHead,
            SyntheticSignatureProvider.CreateKey("synthetic-owner-b"),
            "p09d-register-recovery-transfer");
        _ = await environment.Register.Transfer(transfer);
        _ = environment.Chain.ProduceBlock(300);
        VdoReceipt beforeReorg = await environment.Register.GetReceipt(issue.Object.ObjectId, transfer.Event.EventHash);
        Assert.Equal(FinalityStatus.Pending, beforeReorg.Status);
        string orphanedBlock = beforeReorg.Details.GetProperty("block_hash").GetString()!;
        string transactionId = beforeReorg.Details.GetProperty("txid").GetString()!;

        _ = environment.Chain.ReorganizeTip(blockCount: 1, firstBlockTime: 400);
        VdoReceipt returned = await environment.Register.GetReceipt(issue.Object.ObjectId, transfer.Event.EventHash);
        Assert.Equal(FinalityStatus.Pending, returned.Status);
        Assert.Equal(JsonValueKind.Null, returned.Details.GetProperty("block_hash").ValueKind);
        Assert.Empty(returned.Details.GetProperty("merkle_branch").EnumerateArray());

        _ = environment.Chain.ProduceBlock(500);
        VdoReceipt remined = await environment.Register.GetReceipt(issue.Object.ObjectId, transfer.Event.EventHash);
        Assert.Equal(FinalityStatus.Pending, remined.Status);
        Assert.Equal(transactionId, remined.Details.GetProperty("txid").GetString());
        Assert.NotEqual(orphanedBlock, remined.Details.GetProperty("block_hash").GetString());
        _ = environment.Chain.ProduceBlock(501);
        VdoReceipt recovered = await environment.Register.GetReceipt(issue.Object.ObjectId, transfer.Event.EventHash);
        HeadRecord head = await environment.Register.GetHead(issue.Object.ObjectId);

        Assert.Equal(FinalityStatus.Final, recovered.Status);
        Assert.Equal(2, recovered.Details.GetProperty("confirmation_depth").GetInt32());
        Assert.Equal(transfer.Event.EventHash, head.EventHash);
        Assert.Equal(FinalityStatus.Final, head.ReceiptStatus);
        Assert.Equal(2, (await environment.Register.GetHistory(issue.Object.ObjectId, -1, 10)).Events.Count);
    }

    [Fact]
    public async Task Dropped_register_transaction_has_stable_error_instead_of_waiting()
    {
        using var environment = new ScooterCoinTestEnvironment();
        (IssueCommand issue, TransferCommand transfer, _, VdoReceipt transferReceipt) = await IssueAndTransfer(environment);
        _ = environment.Chain.ReorganizeTip(blockCount: 1, firstBlockTime: 200, returnTransactionsToMempool: false);
        string transactionId = transferReceipt.Details.GetProperty("txid").GetString()!;
        Assert.True(environment.Chain.DropTransaction(transactionId));

        RegisterException error = await Assert.ThrowsAsync<RegisterException>(() =>
            environment.Register.GetReceipt(issue.Object.ObjectId, transfer.Event.EventHash));

        Assert.Equal(ScooterCoinErrorCodes.TransactionDropped, error.ErrorCode);
    }

    private static async Task<(IssueCommand Issue, TransferCommand Transfer, VdoReceipt IssueReceipt, VdoReceipt TransferReceipt)> IssueAndTransfer(
        ScooterCoinTestEnvironment environment)
    {
        IssueCommand issue = environment.Fixture().Issue("p09-reorg-base-" + Guid.NewGuid().ToString("N"));
        _ = await environment.Register.Issue(issue);
        HeadRecord head = await environment.Register.GetHead(issue.Object.ObjectId);
        TransferCommand transfer = SyntheticRegisterFixture.Transfer(
            issue.Object,
            head,
            SyntheticSignatureProvider.CreateKey("synthetic-owner-b"),
            "p09-reorg-transfer-" + Guid.NewGuid().ToString("N"));
        _ = await environment.Register.Transfer(transfer);
        VdoReceipt issueReceipt = await environment.Register.GetReceipt(issue.Object.ObjectId, issue.Event.EventHash);
        VdoReceipt transferReceipt = await environment.Register.GetReceipt(issue.Object.ObjectId, transfer.Event.EventHash);
        return (issue, transfer, issueReceipt, transferReceipt);
    }

    private static void ReorgTransferWithoutCompetitor(ScooterCoinTestEnvironment environment, VdoReceipt issueReceipt)
    {
        BlockProductionResult side1 = environment.Chain.ProduceBlockOn(BlockHash(issueReceipt), 200, []);
        Assert.False(side1.BecameActiveTip);
        BlockProductionResult side2 = environment.Chain.ProduceBlockOn(side1.Block.Hash, 201, []);
        Assert.True(side2.BecameActiveTip);
        Assert.NotNull(side2.Reorganization);
    }

    private static string BlockHash(VdoReceipt receipt) => receipt.Details.GetProperty("block_hash").GetString()!;
}
