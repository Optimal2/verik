// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text.Json;
using ScooterCoinSim;
using Vdo.Core;
using Vdo.Register.Abstractions;
using Vdo.Register.Conformance;

namespace Vdo.Register.ScooterCoin.Tests;

public sealed class AnchorTests
{
    [Fact]
    public async Task Sql_head_anchor_has_anchor_role_and_standalone_inclusion_proof()
    {
        using var environment = new ScooterCoinTestEnvironment();
        var sqlRegister = new RegisterReference(
            "postgresql",
            "00000000-0000-0000-0000-000000000001",
            "vdo-sql-register-v1");
        IssueCommand source = new SyntheticRegisterFixture(environment.Signatures, sqlRegister).Issue("p09-sql-anchor");
        using var anchor = new ScooterCoinAnchor(
            environment.Boundary,
            environment.Signatures,
            environment.Signatures,
            environment.Options);

        VdoReceipt receipt = await anchor.AnchorHead(source.Object, [source.Event]);

        Assert.Equal(FinalityStatus.Final, receipt.Status);
        Assert.Equal("anchor", receipt.Role);
        Assert.Equal("vdo-scootercoin-anchor-v1", receipt.ProtocolVersion);
        Assert.Equal(source.Event.EventHash, receipt.EventHash);
        Assert.True(ScooterCoinReceiptVerifier.VerifyAnchor(receipt));
        Assert.Equal(1, receipt.Details.GetProperty("output_index").GetInt32());
        Assert.True(receipt.Details.GetProperty("raw_transaction").GetString()!.Length > 0);
        Assert.True(receipt.Details.GetProperty("block_header").TryGetProperty("merkle_root", out _));
        Assert.Equal("postgresql", source.Object.Register.Track);
    }

    [Fact]
    public async Task Simulator_advances_one_block_per_poll_until_the_configured_depth_and_then_stops()
    {
        var chain = new SimulatedChain(ScooterCoinChainOptions.SimnetChainId);
        var boundary = new SimulatedScooterCoinChain(
            chain, produceBlockOnSubmit: true, initialBlockTime: 100, advanceToConfirmationDepth: 3);
        var signatures = new SyntheticSignatureProvider();
        OutPoint genesis = Assert.Single(chain.GetUnspentOutputs()).OutPoint;
        var options = new ScooterCoinChainOptions
        {
            InitialFundingOutPoint = new ChainOutPoint(genesis.TransactionId, genesis.OutputIndex),
            RequiredConfirmationDepth = 3,
        };
        var batch = new ScooterCoinBatchAnchor(boundary, signatures, options);
        PreparedScooterCoinAnchor prepared = await batch.PrepareAsync(
            Base64Url.Encode(new byte[32]), options.InitialFundingOutPoint);
        await batch.BroadcastAsync(prepared);
        Assert.Equal(1, chain.GetConfirmationDepth(prepared.TransactionId));

        ChainTransactionObservation first = (await batch.ObserveAsync(prepared))!;
        ChainTransactionObservation second = (await batch.ObserveAsync(prepared))!;
        long heightAtTarget = chain.Height;
        ChainTransactionObservation third = (await batch.ObserveAsync(prepared))!;

        Assert.Equal(2, first.ConfirmationDepth);
        Assert.Equal(3, second.ConfirmationDepth);
        Assert.Equal(3, third.ConfirmationDepth);
        Assert.Equal(heightAtTarget, chain.Height);
        Assert.Equal(first.BlockHash, third.BlockHash);
        Assert.Equal(1, chain.KnownTransactionCount - 1);
    }

    [Fact]
    public async Task Simulator_never_mines_on_observation_by_default_or_for_an_unconfirmed_transaction()
    {
        using var environment = new ScooterCoinTestEnvironment(requiredConfirmationDepth: 2);
        var batch = new ScooterCoinBatchAnchor(environment.Boundary, environment.Signatures, environment.Options);
        PreparedScooterCoinAnchor prepared = await batch.PrepareAsync(
            Base64Url.Encode(new byte[32]), environment.Options.InitialFundingOutPoint);
        await batch.BroadcastAsync(prepared);
        _ = await batch.ObserveAsync(prepared);
        Assert.Equal(1, (await batch.ObserveAsync(prepared))!.ConfirmationDepth);

        var idleChain = new SimulatedChain(ScooterCoinChainOptions.SimnetChainId);
        var advancing = new SimulatedScooterCoinChain(
            idleChain, produceBlockOnSubmit: false, initialBlockTime: 100, advanceToConfirmationDepth: 2);
        var idleBatch = new ScooterCoinBatchAnchor(advancing, environment.Signatures, environment.Options);
        PreparedScooterCoinAnchor unmined = await idleBatch.PrepareAsync(
            Base64Url.Encode(new byte[32]), environment.Options.InitialFundingOutPoint);
        await idleBatch.BroadcastAsync(unmined);
        Assert.Equal(ChainTransactionStatus.Pending, (await idleBatch.ObserveAsync(unmined))!.Status);
        Assert.Equal(0, idleChain.Height);
        Assert.Throws<ArgumentOutOfRangeException>(() => new SimulatedScooterCoinChain(
            idleChain, advanceToConfirmationDepth: 0));
    }

    [Fact]
    public async Task Changed_anchor_hash_fails_even_when_outer_receipt_is_resigned()
    {
        using var environment = new ScooterCoinTestEnvironment();
        var sqlRegister = new RegisterReference(
            "postgresql",
            "00000000-0000-0000-0000-000000000001",
            "vdo-sql-register-v1");
        IssueCommand source = new SyntheticRegisterFixture(environment.Signatures, sqlRegister).Issue("p09-anchor-tamper");
        using var anchor = new ScooterCoinAnchor(environment.Boundary, environment.Signatures, environment.Signatures, environment.Options);
        VdoReceipt receipt = await anchor.AnchorHead(source.Object, [source.Event]);
        VdoReceipt tampered = ScooterCoinTestEnvironment.Resign(
            receipt with { EventHash = Base64Url.Encode(new byte[32]) },
            environment.Signatures);

        Assert.False(ScooterCoinReceiptVerifier.VerifyAnchor(tampered));
        Assert.True(ScooterCoinReceiptVerifier.VerifyAnchor(receipt));
    }

    [Fact]
    public async Task Anchor_alone_cannot_authorize_a_sql_object_export()
    {
        using var environment = new ScooterCoinTestEnvironment();
        var sqlRegister = new RegisterReference(
            "postgresql",
            "00000000-0000-0000-0000-000000000001",
            "vdo-sql-register-v1");
        IssueCommand source = new SyntheticRegisterFixture(environment.Signatures, sqlRegister).Issue("p09-anchor-not-authoritative");
        using var anchor = new ScooterCoinAnchor(environment.Boundary, environment.Signatures, environment.Signatures, environment.Options);
        VdoReceipt receipt = await anchor.AnchorHead(source.Object, [source.Event]);
        VdoHead head = VdoHistory.Replay(source.Object, [source.Event]);
        VdoProof proof = ScooterCoinTestEnvironment.CreateProof(source.Object, [source.Event], head, [receipt], environment.Signatures);

        VdoFormatException error = Assert.Throws<VdoFormatException>(() => VdoProofValidator.ValidateStructureAndHashes(proof));
        Assert.Equal(VdoErrorCodes.NotFinal, error.ErrorCode);
    }

    [Fact]
    public async Task Anchor_below_required_depth_is_pending_until_depth_is_reached()
    {
        using var environment = new ScooterCoinTestEnvironment(produceBlockOnSubmit: false, requiredConfirmationDepth: 2);
        IssueCommand source = SqlIssue(environment, "p09d-depth");
        using var anchor = CreateAnchor(environment);

        VdoReceipt submitted = await anchor.AnchorHead(source.Object, [source.Event]);

        Assert.Equal(FinalityStatus.Pending, submitted.Status);
        Assert.Equal(0, submitted.Details.GetProperty("confirmation_depth").GetInt32());
        Assert.Equal(JsonValueKind.Null, submitted.Details.GetProperty("block_header").ValueKind);
        _ = environment.Chain.ProduceBlock(110);
        VdoReceipt oneConfirmation = await anchor.RefreshReceipt(submitted, source.Event);
        Assert.Equal(FinalityStatus.Pending, oneConfirmation.Status);
        Assert.Equal(1, oneConfirmation.Details.GetProperty("confirmation_depth").GetInt32());
        Assert.True(ScooterCoinReceiptVerifier.VerifyAnchor(oneConfirmation));

        _ = environment.Chain.ProduceBlock(111);
        VdoReceipt final = await anchor.RefreshReceipt(oneConfirmation, source.Event);
        Assert.Equal(FinalityStatus.Final, final.Status);
        Assert.Equal(2, final.Details.GetProperty("confirmation_depth").GetInt32());
        Assert.True(ScooterCoinReceiptVerifier.VerifyAnchor(final));
    }

    [Fact]
    public async Task Reorg_discards_stale_anchor_proof_and_rebuilds_it_on_the_new_block()
    {
        using var environment = new ScooterCoinTestEnvironment(produceBlockOnSubmit: false, requiredConfirmationDepth: 2);
        IssueCommand source = SqlIssue(environment, "p09d-recover");
        using var anchor = CreateAnchor(environment);
        VdoReceipt submitted = await anchor.AnchorHead(source.Object, [source.Event]);
        _ = environment.Chain.ProduceBlock(110);
        VdoReceipt beforeReorg = await anchor.RefreshReceipt(submitted, source.Event);
        string transactionId = beforeReorg.Details.GetProperty("txid").GetString()!;
        string orphanedBlock = beforeReorg.Details.GetProperty("block_hash").GetString()!;
        int knownTransactions = environment.Chain.KnownTransactionCount;

        _ = environment.Chain.ReorganizeTip(blockCount: 1, firstBlockTime: 200);
        VdoReceipt returned = await anchor.RefreshReceipt(beforeReorg, source.Event);

        Assert.Equal(FinalityStatus.Pending, returned.Status);
        Assert.Equal(0, returned.Details.GetProperty("confirmation_depth").GetInt32());
        Assert.Equal(JsonValueKind.Null, returned.Details.GetProperty("block_hash").ValueKind);
        Assert.Equal(JsonValueKind.Null, returned.Details.GetProperty("block_header").ValueKind);
        Assert.Equal(JsonValueKind.Null, returned.Details.GetProperty("block_height").ValueKind);
        Assert.Equal(JsonValueKind.Null, returned.Details.GetProperty("merkle_index").ValueKind);
        Assert.Empty(returned.Details.GetProperty("merkle_branch").EnumerateArray());

        _ = environment.Chain.ProduceBlock(300);
        VdoReceipt remined = await anchor.RefreshReceipt(returned, source.Event);
        Assert.Equal(FinalityStatus.Pending, remined.Status);
        Assert.Equal(transactionId, remined.Details.GetProperty("txid").GetString());
        Assert.NotEqual(orphanedBlock, remined.Details.GetProperty("block_hash").GetString());
        _ = environment.Chain.ProduceBlock(301);
        VdoReceipt recovered = await anchor.RefreshReceipt(remined, source.Event);

        Assert.Equal(FinalityStatus.Final, recovered.Status);
        Assert.Equal(2, recovered.Details.GetProperty("confirmation_depth").GetInt32());
        Assert.True(ScooterCoinReceiptVerifier.VerifyAnchor(recovered));
        Assert.True(ScooterCoinReceiptVerifier.VerifyAnchor(recovered, ActiveHeaders(environment.Chain)));
        Assert.Equal(knownTransactions, environment.Chain.KnownTransactionCount);
    }

    [Fact]
    public async Task Dropped_anchor_transaction_has_stable_error_and_is_not_reanchored()
    {
        using var environment = new ScooterCoinTestEnvironment(produceBlockOnSubmit: false, requiredConfirmationDepth: 2);
        IssueCommand source = SqlIssue(environment, "p09d-dropped");
        using var anchor = CreateAnchor(environment);
        VdoReceipt submitted = await anchor.AnchorHead(source.Object, [source.Event]);
        _ = environment.Chain.ProduceBlock(110);
        VdoReceipt beforeReorg = await anchor.RefreshReceipt(submitted, source.Event);
        string transactionId = beforeReorg.Details.GetProperty("txid").GetString()!;
        _ = environment.Chain.ReorganizeTip(blockCount: 1, firstBlockTime: 200, returnTransactionsToMempool: false);
        VdoReceipt orphaned = await anchor.RefreshReceipt(beforeReorg, source.Event);
        Assert.Equal(FinalityStatus.Reorged, orphaned.Status);
        Assert.Equal(JsonValueKind.Null, orphaned.Details.GetProperty("block_hash").ValueKind);
        Assert.True(environment.Chain.DropTransaction(transactionId));
        int knownTransactions = environment.Chain.KnownTransactionCount;

        RegisterException error = await Assert.ThrowsAsync<RegisterException>(() => anchor.RefreshReceipt(orphaned, source.Event));
        RegisterException repeated = await Assert.ThrowsAsync<RegisterException>(() => anchor.RefreshReceipt(orphaned, source.Event));

        Assert.Equal(ScooterCoinErrorCodes.TransactionDropped, error.ErrorCode);
        Assert.Equal(ScooterCoinErrorCodes.TransactionDropped, repeated.ErrorCode);
        Assert.Equal(knownTransactions, environment.Chain.KnownTransactionCount);
        Assert.Empty(environment.Chain.GetMempoolTransactions());
    }

    [Fact]
    public async Task Reorg_of_an_already_final_anchor_has_its_own_stable_error()
    {
        using var environment = new ScooterCoinTestEnvironment();
        IssueCommand source = SqlIssue(environment, "p09d-deep-reorg");
        using var anchor = CreateAnchor(environment);
        VdoReceipt final = await anchor.AnchorHead(source.Object, [source.Event]);
        _ = environment.Chain.ProduceBlock(110);
        int knownTransactions = environment.Chain.KnownTransactionCount;
        _ = environment.Chain.ReorganizeTip(blockCount: 2, firstBlockTime: 200);

        RegisterException error = await Assert.ThrowsAsync<RegisterException>(() => anchor.RefreshReceipt(final, source.Event));

        Assert.Equal(ScooterCoinErrorCodes.Reorged, error.ErrorCode);
        Assert.Equal(knownTransactions, environment.Chain.KnownTransactionCount);
        Assert.Equal(final.Details.GetProperty("txid").GetString(), Assert.Single(environment.Chain.GetMempoolTransactions()).TxId);
    }

    [Fact]
    public async Task Offline_verifier_rejects_orphaned_block_but_accepts_receipt_deeper_than_reorg()
    {
        using var environment = new ScooterCoinTestEnvironment();
        using var anchor = CreateAnchor(environment);
        IssueCommand firstSource = SqlIssue(environment, "p09d-deep-survivor");
        VdoReceipt surviving = await anchor.AnchorHead(firstSource.Object, [firstSource.Event]);
        IssueCommand secondSource = SqlIssue(environment, "p09d-orphaned");
        VdoReceipt orphaned = await anchor.AnchorHead(secondSource.Object, [secondSource.Event]);
        Assert.NotEqual(
            surviving.Details.GetProperty("block_hash").GetString(),
            orphaned.Details.GetProperty("block_hash").GetString());
        _ = environment.Chain.ReorganizeTip(blockCount: 1, firstBlockTime: 200, returnTransactionsToMempool: false);
        ChainBlockHeader[] activeHeaders = ActiveHeaders(environment.Chain);

        Assert.True(ScooterCoinReceiptVerifier.VerifyAnchor(surviving, activeHeaders));
        Assert.True(ScooterCoinReceiptVerifier.VerifyAnchor(orphaned));
        Assert.False(ScooterCoinReceiptVerifier.VerifyAnchor(orphaned, activeHeaders));
    }

    private static IssueCommand SqlIssue(ScooterCoinTestEnvironment environment, string label)
    {
        var sqlRegister = new RegisterReference(
            "postgresql",
            "00000000-0000-0000-0000-000000000001",
            "vdo-sql-register-v1");
        return new SyntheticRegisterFixture(environment.Signatures, sqlRegister).Issue(label);
    }

    private static ScooterCoinAnchor CreateAnchor(ScooterCoinTestEnvironment environment) => new(
        environment.Boundary,
        environment.Signatures,
        environment.Signatures,
        environment.Options,
        new ScooterCoinTestEnvironment.FixedTimeProvider());

    private static ChainBlockHeader[] ActiveHeaders(SimulatedChain chain) => chain.GetActiveBlocks()
        .Select(block => new ChainBlockHeader(
            block.Header.Version,
            block.Header.PreviousBlockHash,
            block.Header.MerkleRoot,
            block.Header.Time,
            block.Header.Height))
        .ToArray();
}
