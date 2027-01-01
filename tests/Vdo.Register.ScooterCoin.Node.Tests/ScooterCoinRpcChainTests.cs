// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vdo.Core;
using Vdo.Register.Abstractions;
using Vdo.Register.Conformance;

namespace Vdo.Register.ScooterCoin.Node.Tests;

public sealed class ScooterCoinRpcChainTests
{
    // Measured on ScooterCoin Core 0.20.0 regtest, block 156: coinbase plus one anchor transaction.
    private const string MeasuredTransactionId = "e0a13d6064b404ea453b98a53a774e5865be998f1500a9d8eeda8ef868d20967";
    private const string MeasuredSibling = "329a050bf26f8e2accfe3b5b5f85865448d7d15c51d63feb94fbf7d8c339e762";
    private const string MeasuredMerkleRoot = "65daf7acd4c5c0a938c26e1e37c29c6538e98d34b4dfbbb0d98012e12a66973c";

    // gettxoutproof for that transaction as the real node returned it: 117-byte header, two transactions.
    private const string MeasuredBlockHash = "a0bfb184f580728635287dda3892d382cd3d103725266c9fa0c2886a45337157";
    private const string MeasuredProofHex =
        "00000030e66ceda85ad4293fac5befc7545979943899b6d763b565eaf49529db057825b73c97662ae11280d9b0bbdfb4348de938659cc2371e6ec238a9c0c5d4acf7da653d7a186bffff7f20010000000000000000000000000000000000000000000000000000000000000000000000ffffffff00020000000262e739c3d8f7fb94eb3fd6515cd1d7485486855f5b3bfecc2a8e6ff20b059a326709d268f88edaeed8a900158f99be65584e773aa5983b45ea04b464603da1e00105";

    [Fact]
    public void Real_node_proof_with_a_non_empty_branch_round_trips_through_extract_and_verify()
    {
        ChainMerkleProof proof = BitcoinMerkleProof.Extract(
            Convert.FromHexString(MeasuredProofHex), MeasuredTransactionId, MeasuredBlockHash);

        Assert.Equal(1, proof.TransactionIndex);
        Assert.Equal([MeasuredSibling], proof.Branch);
        Assert.True(BitcoinMerkleProof.VerifyBranch(
            MeasuredTransactionId, proof.Branch, proof.TransactionIndex, MeasuredMerkleRoot));

        string tampered = "00" + MeasuredSibling[2..];
        Assert.False(BitcoinMerkleProof.VerifyBranch(MeasuredTransactionId, [tampered], proof.TransactionIndex, MeasuredMerkleRoot));
        Assert.False(BitcoinMerkleProof.VerifyBranch(MeasuredTransactionId, [null!], proof.TransactionIndex, MeasuredMerkleRoot));
        Assert.Throws<InvalidDataException>(() => BitcoinMerkleProof.Extract(
            Convert.FromHexString(MeasuredProofHex), MeasuredTransactionId, new string('0', 64)));
    }

    [Fact]
    public void Merkle_branch_from_a_real_two_transaction_block_verifies_in_node_byte_order()
    {
        Assert.True(BitcoinMerkleProof.VerifyBranch(MeasuredTransactionId, [MeasuredSibling], 1, MeasuredMerkleRoot));
        Assert.False(BitcoinMerkleProof.VerifyBranch(MeasuredTransactionId, [MeasuredSibling], 0, MeasuredMerkleRoot));
        Assert.False(BitcoinMerkleProof.VerifyBranch(MeasuredSibling, [MeasuredSibling], 1, MeasuredMerkleRoot));
        Assert.False(BitcoinMerkleProof.VerifyBranch(MeasuredTransactionId, ["not-a-hash"], 1, MeasuredMerkleRoot));
        // The simulator's big-endian convention must not accept the same real branch.
        Assert.False(ScooterCoinSim.MerkleTree.Verify(MeasuredTransactionId, [MeasuredSibling], 1, MeasuredMerkleRoot));
    }

    [Fact]
    public async Task Mining_repeats_until_the_requested_block_count_when_the_node_returns_fewer()
    {
        using FakeNodeEnvironment environment = await FakeNodeEnvironment.Create();
        environment.Fake.MaxBlocksPerGenerateCall = 1;
        long before = environment.Fake.Chain.Height;

        // One block per round: the full permitted count must still be reached, because every round makes progress.
        await environment.Chain.MineRegtestBlocks(100);

        Assert.Equal(before + 100, environment.Fake.Chain.Height);
        Assert.Equal(100, environment.Fake.Calls.Count(call => call == "generatetoaddress"));
    }

    [Fact]
    public async Task Mining_fails_closed_when_the_node_never_produces_a_block()
    {
        using FakeNodeEnvironment environment = await FakeNodeEnvironment.Create();
        environment.Fake.MaxBlocksPerGenerateCall = 0;

        RegisterException exception = await Assert.ThrowsAsync<RegisterException>(
            () => environment.Chain.MineRegtestBlocks(1));

        Assert.Equal(RegisterErrorCodes.RegisterUnavailable, exception.ErrorCode);
    }

    [Fact]
    public async Task Anchor_uses_node_construction_and_returns_verifiable_receipt()
    {
        using FakeNodeEnvironment environment = await FakeNodeEnvironment.Create();
        IssueCommand source = environment.SqlIssue("rpc-happy-anchor");
        using ScooterCoinAnchor anchor = environment.CreateAnchor();

        VdoReceipt receipt = await anchor.AnchorHead(source.Object, [source.Event]);

        Assert.Equal(FinalityStatus.Final, receipt.Status);
        Assert.Equal("anchor", receipt.Role);
        Assert.Equal("regtest", receipt.Network);
        Assert.Equal(1, receipt.Details.GetProperty("output_index").GetInt32());
        Assert.True(BitcoinReceiptProofVerifier.Verify(receipt));
        string blockHash = receipt.Details.GetProperty("block_hash").GetString()!;
        byte[] rawHeader = await environment.Chain.GetRawBlockHeader(blockHash);
        ScooterCoinBlockHeader parsedHeader = ScooterCoinBlockHeader.Parse(rawHeader);
        Assert.Equal(117, parsedHeader.RawBytes.Length);
        Assert.Equal(blockHash, parsedHeader.BlockHash);
        Assert.Empty(parsedHeader.Signature);
        Assert.Contains("createrawtransaction", environment.Fake.Calls);
        Assert.Contains("fundrawtransaction", environment.Fake.Calls);
        Assert.Contains("signrawtransactionwithwallet", environment.Fake.Calls);
        Assert.Contains("decoderawtransaction", environment.Fake.Calls);
        Assert.Contains("sendrawtransaction", environment.Fake.Calls);
        Assert.Contains("gettxoutproof", environment.Fake.Calls);
        Assert.Contains("verifytxoutproof", environment.Fake.Calls);
    }

    [Fact]
    public async Task Fake_node_proof_writer_uses_the_real_wire_layout()
    {
        using FakeNodeEnvironment environment = await FakeNodeEnvironment.Create();
        ChainOutPoint fundingOutPoint = environment.Fake.GenesisOutPoint();
        ChainUnspentOutput funding = (await environment.Chain.GetUnspentOutput(fundingOutPoint))!;
        IssueCommand source = environment.SqlIssue("rpc-fake-wire-proof");
        BuiltScooterCoinTransaction transaction = await environment.Chain.BuildAnchor(
            fundingOutPoint, funding, source.Event.EventHash, environment.Options.FundingScript);
        _ = await environment.Chain.SubmitTransaction(transaction.RawTransaction);
        ScooterCoinSim.Block block = environment.Fake.Chain.Tip;
        Assert.Equal(transaction.TransactionId, Assert.Single(block.Transactions).TxId);

        byte[] raw = FakeBitcoinProofs.Create(block, environment.Fake.GenesisHash, transaction.TransactionId);
        string blockHash = FakeBitcoinProofs.NodeHash(raw.AsSpan(0, 117).ToArray());
        byte[] target = Convert.FromHexString(transaction.TransactionId);
        Array.Reverse(target);
        Assert.Equal(target, raw.AsSpan(36, 32).ToArray());
        Assert.Equal(target, raw.AsSpan(122, 32).ToArray());
        ChainMerkleProof proof = BitcoinMerkleProof.Extract(raw, transaction.TransactionId, blockHash);

        Assert.Equal(0, proof.TransactionIndex);
        Assert.Empty(proof.Branch);
    }

    [Fact]
    public void Odd_last_transaction_uses_its_duplicate_as_merkle_sibling()
    {
        ScooterCoinSim.Transaction[] transactions = Enumerable.Range(1, 3).Select(value => new ScooterCoinSim.Transaction(
            [],
            [ScooterCoinSim.TransactionOutput.PayToSyntheticKey(value, "simkey:odd-leaf")])).ToArray();
        string[] transactionIds = transactions.Select(transaction => transaction.TxId).ToArray();
        var header = new ScooterCoinSim.BlockHeader(
            1, new string('0', 64), ScooterCoinSim.MerkleTree.ComputeRoot(transactionIds), 100, 1);
        var block = new ScooterCoinSim.Block(header, transactions);

        byte[] raw = FakeBitcoinProofs.Create(block, new string('0', 64), transactionIds[2]);
        string blockHash = FakeBitcoinProofs.NodeHash(raw.AsSpan(0, 117).ToArray());
        ChainMerkleProof proof = BitcoinMerkleProof.Extract(raw, transactionIds[2], blockHash);

        Assert.Equal(2, proof.TransactionIndex);
        Assert.Equal(2, proof.Branch.Count);
        Assert.Equal(transactionIds[2], proof.Branch[0]);
        Assert.NotEqual(transactionIds[2], proof.Branch[1]);
    }

    [Fact]
    public async Task Finality_progresses_from_pending_to_configured_depth()
    {
        using FakeNodeEnvironment environment = await FakeNodeEnvironment.Create(
            produceBlockOnSend: false, requiredConfirmationDepth: 2);
        var chain = new RpcConformanceChain(environment.Chain);
        using var register = new ScooterCoinRegister(
            chain, environment.Signatures, environment.Signatures, environment.Options,
            new FakeNodeEnvironment.FixedTimeProvider());
        IssueCommand issue = new SyntheticRegisterFixture(environment.Signatures, environment.RegisterReference).Issue("rpc-depth");

        CommitResult pending = await register.Issue(issue);
        Assert.Equal(FinalityStatus.Pending, pending.Status);
        _ = environment.Fake.ProduceBlock();
        Assert.Equal(FinalityStatus.Pending, (await register.GetReceipt(issue.Object.ObjectId, issue.Event.EventHash)).Status);
        _ = environment.Fake.ProduceBlock();
        VdoReceipt final = await register.GetReceipt(issue.Object.ObjectId, issue.Event.EventHash);
        Assert.Equal(FinalityStatus.Final, final.Status);
        Assert.Equal(2, final.Details.GetProperty("confirmation_depth").GetInt32());
    }

    [Fact]
    public async Task Wrong_chain_is_refused()
    {
        var fake = new FakeScooterCoinNode { ChainName = "test" };
        using var client = new HttpClient(fake);
        ScooterCoinRpcStartupException error = await Assert.ThrowsAsync<ScooterCoinRpcStartupException>(() =>
            ScooterCoinRpcChain.CreateAsync(FakeNodeEnvironment.RpcOptions(fake), client));
        Assert.Equal(ScooterCoinRpcDiagnosticCodes.ChainMismatch, error.ErrorCode);
    }

    [Fact]
    public async Task Wrong_genesis_is_refused()
    {
        var fake = new FakeScooterCoinNode { ReportedGenesisHash = new string('1', 64) };
        using var client = new HttpClient(fake);
        ScooterCoinRpcStartupException error = await Assert.ThrowsAsync<ScooterCoinRpcStartupException>(() =>
            ScooterCoinRpcChain.CreateAsync(FakeNodeEnvironment.RpcOptions(fake), client));
        Assert.Equal(ScooterCoinRpcDiagnosticCodes.GenesisMismatch, error.ErrorCode);
    }

    [Fact]
    public async Task Main_net_is_refused_by_default()
    {
        var fake = new FakeScooterCoinNode { ChainName = "main" };
        using var client = new HttpClient(fake);
        ScooterCoinRpcOptions options = FakeNodeEnvironment.RpcOptions(fake) with { ExpectedChainName = "main" };
        RegisterException error = await Assert.ThrowsAsync<RegisterException>(() =>
            ScooterCoinRpcChain.CreateAsync(options, client));
        Assert.Equal(RegisterErrorCodes.PolicyDenied, error.ErrorCode);
    }

    [Fact]
    public async Task Funded_transaction_above_fee_cap_is_abandoned_before_send()
    {
        using FakeNodeEnvironment environment = await FakeNodeEnvironment.Create();
        environment.Fake.FeeOverride = 0.002m;
        IssueCommand source = environment.SqlIssue("rpc-fee-cap");
        using ScooterCoinAnchor anchor = environment.CreateAnchor();

        RegisterException error = await Assert.ThrowsAsync<RegisterException>(() => anchor.AnchorHead(source.Object, [source.Event]));
        Assert.Equal(RegisterErrorCodes.PolicyDenied, error.ErrorCode);
        Assert.DoesNotContain("sendrawtransaction", environment.Fake.Calls);
    }

    [Fact]
    public async Task Locked_wallet_has_stable_safe_error()
    {
        using FakeNodeEnvironment environment = await FakeNodeEnvironment.Create();
        environment.Fake.RpcErrors["signrawtransactionwithwallet"] = -13;
        IssueCommand source = environment.SqlIssue("rpc-wallet-locked");
        using ScooterCoinAnchor anchor = environment.CreateAnchor();

        RegisterException error = await Assert.ThrowsAsync<RegisterException>(() => anchor.AnchorHead(source.Object, [source.Event]));
        Assert.Equal(RegisterErrorCodes.PolicyDenied, error.ErrorCode);
        Assert.DoesNotContain("wallet", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("sendrawtransaction", environment.Fake.Calls);
    }

    [Fact]
    public async Task Warming_up_node_maps_to_register_unavailable()
    {
        var fake = new FakeScooterCoinNode();
        fake.RpcErrors["getblockchaininfo"] = -28;
        using var client = new HttpClient(fake);
        RegisterException error = await Assert.ThrowsAsync<RegisterException>(() =>
            ScooterCoinRpcChain.CreateAsync(FakeNodeEnvironment.RpcOptions(fake), client));
        Assert.Equal(RegisterErrorCodes.RegisterUnavailable, error.ErrorCode);
    }

    [Fact]
    public async Task Timeout_after_acceptance_checks_txid_without_duplicate_send()
    {
        using FakeNodeEnvironment environment = await FakeNodeEnvironment.Create();
        ChainOutPoint fundingOutPoint = environment.Fake.GenesisOutPoint();
        ChainUnspentOutput funding = (await environment.Chain.GetUnspentOutput(fundingOutPoint))!;
        IssueCommand source = environment.SqlIssue("rpc-timeout");
        BuiltScooterCoinTransaction transaction = await environment.Chain.BuildAnchor(
            fundingOutPoint, funding, source.Event.EventHash, environment.Options.FundingScript);
        environment.Fake.TimeoutNextSend = true;

        ChainSubmissionResult result = await environment.Chain.SubmitTransaction(transaction.RawTransaction);

        Assert.Equal(ChainSubmissionStatus.Accepted, result.Status);
        Assert.Equal(1, environment.Fake.Calls.Count(method => method == "sendrawtransaction"));
        Assert.NotNull(await environment.Chain.GetTransaction(transaction.TransactionId));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(6)]
    public async Task Anchor_known_only_from_an_abandoned_block_is_rebroadcast_with_the_same_txid(int? staleConfirmations)
    {
        using FakeNodeEnvironment environment = await FakeNodeEnvironment.Create();
        BuiltScooterCoinTransaction transaction = await BuildAnchor(environment, "rpc-orphaned-rebroadcast");
        Assert.Equal(
            ChainSubmissionStatus.Accepted,
            (await environment.Chain.SubmitTransaction(transaction.RawTransaction)).Status);
        ChainTransactionObservation confirmed = (await environment.Chain.GetTransaction(transaction.TransactionId))!;
        Assert.Equal(ChainTransactionStatus.Confirmed, confirmed.Status);

        // The txindex still serves the transaction from the abandoned block, but the mempool entry is gone.
        environment.Fake.ReorganizeTip(blockCount: 1, returnTransactionsToMempool: false);
        Assert.Empty(environment.Fake.Chain.GetMempoolTransactions());
        ChainTransactionObservation orphaned = (await environment.Chain.GetTransaction(transaction.TransactionId))!;
        Assert.Equal(ChainTransactionStatus.Reorged, orphaned.Status);
        Assert.Equal(0, orphaned.ConfirmationDepth);
        int knownTransactionCount = environment.Fake.Chain.KnownTransactionCount;

        // A node that still claims confirmations for the stale block must not suppress the rebroadcast either.
        environment.Fake.ConfirmationsOverride = staleConfirmations;
        ChainSubmissionResult rebroadcast = await environment.Chain.SubmitTransaction(transaction.RawTransaction);
        environment.Fake.ConfirmationsOverride = null;

        Assert.Equal(ChainSubmissionStatus.Accepted, rebroadcast.Status);
        Assert.Equal(2, environment.Fake.Calls.Count(method => method == "sendrawtransaction"));
        Assert.Equal(knownTransactionCount, environment.Fake.Chain.KnownTransactionCount);
        ChainTransactionObservation remined = (await environment.Chain.GetTransaction(transaction.TransactionId))!;
        Assert.Equal(ChainTransactionStatus.Confirmed, remined.Status);
        Assert.Equal(transaction.TransactionId, remined.TransactionId);
        Assert.NotEqual(confirmed.BlockHash, remined.BlockHash);

        // Once it is back on the best chain the same bytes are known again and are never sent a third time.
        ChainSubmissionResult repeated = await environment.Chain.SubmitTransaction(transaction.RawTransaction);
        Assert.Equal(ChainSubmissionStatus.AlreadyKnown, repeated.Status);
        Assert.Equal(2, environment.Fake.Calls.Count(method => method == "sendrawtransaction"));
    }

    [Fact]
    public async Task Reorged_anchor_back_in_the_mempool_is_known_and_not_sent_again()
    {
        using FakeNodeEnvironment environment = await FakeNodeEnvironment.Create();
        BuiltScooterCoinTransaction transaction = await BuildAnchor(environment, "rpc-reorg-mempool");
        _ = await environment.Chain.SubmitTransaction(transaction.RawTransaction);
        environment.Fake.ReorganizeTip(blockCount: 1, returnTransactionsToMempool: true);

        ChainSubmissionResult result = await environment.Chain.SubmitTransaction(transaction.RawTransaction);

        Assert.Equal(ChainSubmissionStatus.AlreadyKnown, result.Status);
        Assert.Equal(1, environment.Fake.Calls.Count(method => method == "sendrawtransaction"));
        Assert.Equal(transaction.TransactionId, Assert.Single(environment.Fake.Chain.GetMempoolTransactions()).TxId);
    }

    [Fact]
    public async Task Orphaned_batch_anchor_becomes_final_again_only_after_rebroadcast_and_new_block()
    {
        using FakeNodeEnvironment environment = await FakeNodeEnvironment.Create(produceBlockOnSend: false);
        var batch = new ScooterCoinBatchAnchor(environment.Chain, environment.Signatures, environment.Options);
        PreparedScooterCoinAnchor prepared = await batch.PrepareAsync(
            Base64Url.Encode(new byte[32]), environment.Options.InitialFundingOutPoint);
        await batch.BroadcastAsync(prepared);
        _ = environment.Fake.ProduceBlock();
        Assert.Equal(ChainTransactionStatus.Confirmed, (await batch.ObserveAsync(prepared))!.Status);
        environment.Fake.ReorganizeTip(blockCount: 1, returnTransactionsToMempool: false);

        // New blocks alone never confirm an anchor that left the best chain.
        _ = environment.Fake.ProduceBlock();
        Assert.Equal(ChainTransactionStatus.Reorged, (await batch.ObserveAsync(prepared))!.Status);

        await batch.BroadcastAsync(prepared);
        Assert.Equal(ChainTransactionStatus.Pending, (await batch.ObserveAsync(prepared))!.Status);
        _ = environment.Fake.ProduceBlock();
        ChainTransactionObservation remined = (await batch.ObserveAsync(prepared))!;
        Assert.Equal(ChainTransactionStatus.Confirmed, remined.Status);
        Assert.Equal(prepared.TransactionId, remined.TransactionId);
        Assert.Equal(2, environment.Fake.Calls.Count(method => method == "sendrawtransaction"));
    }

    private static async Task<BuiltScooterCoinTransaction> BuildAnchor(FakeNodeEnvironment environment, string label)
    {
        ChainOutPoint fundingOutPoint = environment.Fake.GenesisOutPoint();
        ChainUnspentOutput funding = (await environment.Chain.GetUnspentOutput(fundingOutPoint))!;
        IssueCommand source = environment.SqlIssue(label);
        return await environment.Chain.BuildAnchor(
            fundingOutPoint, funding, source.Event.EventHash, environment.Options.FundingScript);
    }

    [Fact]
    public async Task Changed_block_hash_at_recorded_height_marks_receipt_reorged()
    {
        using FakeNodeEnvironment environment = await FakeNodeEnvironment.Create();
        var chain = new RpcConformanceChain(environment.Chain);
        using var register = new ScooterCoinRegister(
            chain, environment.Signatures, environment.Signatures, environment.Options,
            new FakeNodeEnvironment.FixedTimeProvider());
        var fixture = new SyntheticRegisterFixture(environment.Signatures, environment.RegisterReference);
        IssueCommand issue = fixture.Issue("rpc-reorg-base");
        _ = await register.Issue(issue);
        HeadRecord head = await register.GetHead(issue.Object.ObjectId);
        TransferCommand transfer = SyntheticRegisterFixture.Transfer(
            issue.Object, head, SyntheticSignatureProvider.CreateKey("synthetic-owner-b"), "rpc-reorg-transfer");
        _ = await register.Transfer(transfer);
        VdoReceipt issueReceipt = await register.GetReceipt(issue.Object.ObjectId, issue.Event.EventHash);
        string issueBlock = issueReceipt.Details.GetProperty("block_hash").GetString()!;
        string side = environment.Fake.ProduceBlockOn(issueBlock, 200);
        _ = environment.Fake.ProduceBlockOn(side, 201);

        VdoReceipt reorged = await register.GetReceipt(issue.Object.ObjectId, transfer.Event.EventHash);
        Assert.Equal(FinalityStatus.Reorged, reorged.Status);
        Assert.Equal(0, reorged.Details.GetProperty("confirmation_depth").GetInt32());
    }

    [Fact]
    public async Task Tampered_merkle_proof_does_not_verify()
    {
        using FakeNodeEnvironment environment = await FakeNodeEnvironment.Create();
        IssueCommand source = environment.SqlIssue("rpc-proof-tamper");
        using ScooterCoinAnchor anchor = environment.CreateAnchor();
        VdoReceipt receipt = await anchor.AnchorHead(source.Object, [source.Event]);
        Assert.True(BitcoinReceiptProofVerifier.Verify(receipt));

        JsonObject details = JsonNode.Parse(receipt.Details.GetRawText())!.AsObject();
        details["merkle_branch"] = new JsonArray(JsonValue.Create(new string('0', 64)));
        VdoReceipt tampered = receipt with { Details = JsonSerializer.SerializeToElement(details) };
        Assert.False(BitcoinReceiptProofVerifier.Verify(tampered));
    }

    [Fact]
    public async Task Credentials_and_rpc_text_never_reach_logs_or_public_exceptions()
    {
        var fake = new FakeScooterCoinNode();
        fake.RpcErrors["getblockchaininfo"] = -28;
        using var client = new HttpClient(fake);
        const string user = "synthetic-secret-user";
        const string password = "synthetic-secret-password";
        RegisterException error = await Assert.ThrowsAsync<RegisterException>(() =>
            ScooterCoinRpcChain.CreateAsync(FakeNodeEnvironment.RpcOptions(fake, user, password), client));
        string captured = error + string.Join('\n', fake.Logs);
        Assert.DoesNotContain(user, captured, StringComparison.Ordinal);
        Assert.DoesNotContain(password, captured, StringComparison.Ordinal);
        Assert.DoesNotContain("Synthetic node error", captured, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Public_rpc_url_is_refused_before_any_request()
    {
        var fake = new FakeScooterCoinNode();
        using var client = new HttpClient(fake);
        ScooterCoinRpcOptions options = FakeNodeEnvironment.RpcOptions(fake) with
        {
            RpcUrl = new Uri("http://8.8.8.8:18443"),
        };
        _ = await Assert.ThrowsAsync<ArgumentException>(() => ScooterCoinRpcChain.CreateAsync(options, client));
        Assert.Empty(fake.Calls);
    }

    [Fact]
    public async Task Inflated_node_confirmations_cannot_make_a_shallow_anchor_final()
    {
        using FakeNodeEnvironment environment = await FakeNodeEnvironment.Create(requiredConfirmationDepth: 2);
        environment.Fake.ConfirmationsOverride = 100;
        IssueCommand source = environment.SqlIssue("rpc-inflated-depth");
        using ScooterCoinAnchor anchor = environment.CreateAnchor();

        VdoReceipt receipt = await anchor.AnchorHead(source.Object, [source.Event]);

        Assert.Equal(FinalityStatus.Pending, receipt.Status);
        Assert.Equal(1, receipt.Details.GetProperty("confirmation_depth").GetInt32());
    }

    [Fact]
    public async Task Nonzero_data_output_is_rejected_before_send()
    {
        using FakeNodeEnvironment environment = await FakeNodeEnvironment.Create();
        environment.Fake.DataOutputValueOverride = 0.00000001m;
        IssueCommand source = environment.SqlIssue("rpc-nonzero-data-output");
        using ScooterCoinAnchor anchor = environment.CreateAnchor();

        RegisterException error = await Assert.ThrowsAsync<RegisterException>(() => anchor.AnchorHead(source.Object, [source.Event]));

        Assert.Equal(RegisterErrorCodes.InvalidEvent, error.ErrorCode);
        Assert.DoesNotContain("sendrawtransaction", environment.Fake.Calls);
    }

    [Fact]
    public async Task Idempotent_reads_retry_only_to_the_configured_bound()
    {
        var fake = new FakeScooterCoinNode();
        fake.TransportFailures["getblockchaininfo"] = 1;
        using var client = new HttpClient(fake);
        ScooterCoinRpcOptions options = FakeNodeEnvironment.RpcOptions(fake) with { MaxReadRetries = 1 };
        using ScooterCoinRpcChain chain = await ScooterCoinRpcChain.CreateAsync(options, client);
        Assert.Equal(2, fake.Calls.Count(method => method == "getblockchaininfo"));
        Assert.Equal("regtest", chain.ChainId);
    }
}

internal static class BitcoinReceiptProofVerifier
{
    internal static bool Verify(VdoReceipt receipt)
    {
        try
        {
            HashBindings.ValidateReceiptHash(receipt);
            JsonElement details = receipt.Details;
            string current = details.GetProperty("txid").GetString()!;
            int index = details.GetProperty("merkle_index").GetInt32();
            foreach (JsonElement sibling in details.GetProperty("merkle_branch").EnumerateArray())
            {
                current = Combine(index % 2 == 0 ? current : sibling.GetString()!, index % 2 == 0 ? sibling.GetString()! : current);
                index /= 2;
            }

            return current == details.GetProperty("block_header").GetProperty("merkle_root").GetString();
        }
        catch (Exception exception) when (exception is VdoFormatException or KeyNotFoundException or InvalidOperationException)
        {
            return false;
        }
    }

    private static string Combine(string left, string right)
    {
        byte[] leftBytes = Convert.FromHexString(left);
        byte[] rightBytes = Convert.FromHexString(right);
        Array.Reverse(leftBytes);
        Array.Reverse(rightBytes);
        byte[] joined = leftBytes.Concat(rightBytes).ToArray();
        byte[] hash = SHA256.HashData(SHA256.HashData(joined));
        Array.Reverse(hash);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
