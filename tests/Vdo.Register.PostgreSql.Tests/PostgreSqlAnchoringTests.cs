// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Security.Cryptography;
using NpgsqlTypes;
using ScooterCoinSim;
using Vdo.Core;
using Vdo.Register.Abstractions;
using Vdo.Register.Conformance;
using Vdo.Register.ScooterCoin;

namespace Vdo.Register.PostgreSql.Tests;

// Pure computation: these tests need no database and run even when PostgreSQL binaries are missing.
[Trait("UtanPostgres", "true")]
public sealed class PostgreSqlAnchorMerkleTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(17)]
    [InlineData(257)]
    [InlineData(10_000)]
    public void Every_branch_recomputes_the_root_in_register_order(int count)
    {
        var hashes = Enumerable.Range(0, count)
            .Select(index => Base64Url.Encode(SHA256.HashData(BitConverter.GetBytes(index))))
            .ToArray();
        var root = PostgreSqlAnchorMerkle.ComputeRoot(hashes);
        var indexes = count > 257 ? [0, 1, count - 2, count - 1] : Enumerable.Range(0, count).ToArray();
        foreach (var index in indexes)
        {
            var branch = PostgreSqlAnchorMerkle.CreateBranch(hashes, index);
            Assert.True(PostgreSqlAnchorMerkle.Verify(hashes[index], branch, index, count, root));
            if (branch.Count > 0)
            {
                var tampered = branch.ToArray();
                tampered[^1] = Base64Url.Encode(SHA256.HashData([0xff, 0x56, 0x44, 0x4f]));
                Assert.False(PostgreSqlAnchorMerkle.Verify(hashes[index], tampered, index, count, root));
            }
        }

    }

    [Fact]
    public void A_single_event_batch_has_an_empty_branch_and_root_equal_to_the_event_hash()
    {
        var hash = Base64Url.Encode(SHA256.HashData([1, 2, 3]));
        Assert.Equal(hash, PostgreSqlAnchorMerkle.ComputeRoot([hash]));
        Assert.Empty(PostgreSqlAnchorMerkle.CreateBranch([hash], 0));
        Assert.True(PostgreSqlAnchorMerkle.Verify(hash, [], 0, 1, hash));
        Assert.False(PostgreSqlAnchorMerkle.Verify(hash, [], 1, 1, hash));
    }
}

[Collection(PostgreSqlClusterFixture.CollectionName)]
[Trait("KraverScooterCoinSim", "true")]
public sealed class PostgreSqlAnchoringTests(PostgreSqlClusterFixture cluster)
{
    [Fact]
    public async Task Final_batch_has_one_transaction_and_one_signed_receipt_per_event()
    {
        await using var database = await PostgreSqlTestDatabase.CreateAsync(cluster);
        var network = Guid.NewGuid().ToString("D");
        var register = PostgreSqlAdapterTestData.CreateRegister(database, network);
        var fixture = new SyntheticRegisterFixture(new SyntheticSignatureProvider(), PostgreSqlAdapterTestData.Register(network));
        var issue = fixture.Issue("anchor-final-issue");
        _ = await register.Issue(issue);
        var transfer = SyntheticRegisterFixture.Transfer(
            issue.Object, await register.GetHead(issue.Object.ObjectId),
            SyntheticSignatureProvider.CreateKey("anchor-final-owner"), "anchor-final-transfer");
        _ = await register.Transfer(transfer);
        var context = CreateAnchorer(database, network);

        var first = await context.Anchorer.RunOnceAsync();
        var receipts = await context.Anchorer.GetFinalReceiptsAsync(issue.Object.ObjectId);
        var restarted = CreateAnchorer(database, network, context.Chain, context.Boundary);
        var second = await restarted.Anchorer.RunOnceAsync();

        Assert.Equal(FinalityStatus.Final, first.State);
        Assert.Equal(2, first.EventCount);
        Assert.Equal(first.TransactionId, second.TransactionId);
        Assert.Equal(2, receipts.Count);
        Assert.All(receipts, receipt =>
        {
            Assert.Equal(ScooterCoinBatchAnchor.PostgreSqlReceiptProtocol, receipt.ProtocolVersion);
            Assert.Equal(FinalityStatus.Final, receipt.Status);
            HashBindings.ValidateReceiptHash(receipt);
            Assert.Equal(first.BatchId!.Value.ToString("D"), receipt.Details.GetProperty("batch_id").GetString());
        });
        Assert.Equal(1, context.Chain.KnownTransactionCount - 1);
        Assert.Equal(1, await ScalarInt(database, "SELECT count(*) FROM vdo.vdo_anchor_batches;"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Crash_around_first_broadcast_resumes_the_same_persisted_transaction(bool afterSubmit)
    {
        await using var database = await PostgreSqlTestDatabase.CreateAsync(cluster);
        var network = Guid.NewGuid().ToString("D");
        var register = PostgreSqlAdapterTestData.CreateRegister(database, network);
        var issue = new SyntheticRegisterFixture(
            new SyntheticSignatureProvider(), PostgreSqlAdapterTestData.Register(network)).Issue("anchor-crash-" + afterSubmit);
        _ = await register.Issue(issue);
        var context = CreateAnchorer(database, network, failAfterSubmit: afterSubmit, failBeforeSubmit: !afterSubmit);

        await Assert.ThrowsAsync<RegisterException>(() => context.Anchorer.RunOnceAsync());
        var before = await ReadBatch(database);
        var restarted = CreateAnchorer(database, network, context.Chain, context.Boundary);
        var resumed = await restarted.Anchorer.RunOnceAsync();
        var after = await ReadBatch(database);

        Assert.Equal("planned", before.State);
        Assert.NotNull(before.TransactionId);
        Assert.Equal(before.TransactionId, resumed.TransactionId);
        Assert.Equal(before.RawTransaction, after.RawTransaction);
        Assert.Equal(FinalityStatus.Final, resumed.State);
        Assert.Equal(1, context.Chain.KnownTransactionCount - 1);
        Assert.Equal(1, await ScalarInt(database, "SELECT count(*) FROM vdo.vdo_anchor_batches;"));
    }

    [Fact]
    public async Task Crash_before_preparation_leaves_a_planned_range_that_is_not_replaced()
    {
        await using var database = await PostgreSqlTestDatabase.CreateAsync(cluster);
        var network = Guid.NewGuid().ToString("D");
        var register = PostgreSqlAdapterTestData.CreateRegister(database, network);
        var issue = new SyntheticRegisterFixture(
            new SyntheticSignatureProvider(), PostgreSqlAdapterTestData.Register(network)).Issue("anchor-before-prepare");
        _ = await register.Issue(issue);
        var context = CreateAnchorer(database, network, failBeforePrepare: true);

        await Assert.ThrowsAsync<RegisterException>(() => context.Anchorer.RunOnceAsync());
        var planned = await ReadBatch(database);
        Assert.Equal("planned", planned.State);
        Assert.Null(planned.TransactionId);
        Assert.Null(planned.RawTransaction);
        var restarted = CreateAnchorer(database, network, context.Chain, context.Boundary);
        var final = await restarted.Anchorer.RunOnceAsync();
        Assert.Equal(FinalityStatus.Final, final.State);
        Assert.Equal(1, await ScalarInt(database, "SELECT count(*) FROM vdo.vdo_anchor_batches;"));
    }

    [Fact]
    public async Task Crash_during_observation_after_broadcast_resumes_without_another_submission()
    {
        await using var database = await PostgreSqlTestDatabase.CreateAsync(cluster);
        var network = Guid.NewGuid().ToString("D");
        var register = PostgreSqlAdapterTestData.CreateRegister(database, network);
        var issue = new SyntheticRegisterFixture(
            new SyntheticSignatureProvider(), PostgreSqlAdapterTestData.Register(network)).Issue("anchor-observation-crash");
        _ = await register.Issue(issue);
        var context = CreateAnchorer(database, network, failAfterObservation: true);

        await Assert.ThrowsAsync<RegisterException>(() => context.Anchorer.RunOnceAsync());
        var broadcast = await ReadBatch(database);
        Assert.Equal("broadcast", broadcast.State);
        var restarted = CreateAnchorer(database, network, context.Chain, context.Boundary);
        var final = await restarted.Anchorer.RunOnceAsync();
        Assert.Equal(broadcast.TransactionId, final.TransactionId);
        Assert.Equal(broadcast.RawTransaction, (await ReadBatch(database)).RawTransaction);
        Assert.Equal(1, context.Chain.KnownTransactionCount - 1);
    }

    [Fact]
    public async Task New_component_instance_resumes_a_persisted_pending_batch_after_mining()
    {
        await using var database = await PostgreSqlTestDatabase.CreateAsync(cluster);
        var network = Guid.NewGuid().ToString("D");
        var register = PostgreSqlAdapterTestData.CreateRegister(database, network);
        var issue = new SyntheticRegisterFixture(
            new SyntheticSignatureProvider(), PostgreSqlAdapterTestData.Register(network)).Issue("anchor-pending-restart");
        _ = await register.Issue(issue);
        var context = CreateAnchorer(database, network, produceBlockOnSubmit: false);
        var pending = await context.Anchorer.RunOnceAsync();
        var restarted = CreateAnchorer(database, network, context.Chain, context.Boundary);

        _ = context.Boundary.MineBlock();
        var final = await restarted.Anchorer.RunOnceAsync();
        Assert.Equal(FinalityStatus.Pending, pending.State);
        Assert.Equal(pending.TransactionId, final.TransactionId);
        Assert.Equal(FinalityStatus.Final, final.State);
    }

    [Fact]
    public async Task Depth_above_one_reaches_final_and_later_events_are_anchored_when_the_simulator_advances_on_poll()
    {
        await using var database = await PostgreSqlTestDatabase.CreateAsync(cluster);
        var network = Guid.NewGuid().ToString("D");
        var register = PostgreSqlAdapterTestData.CreateRegister(database, network);
        var fixture = new SyntheticRegisterFixture(new SyntheticSignatureProvider(), PostgreSqlAdapterTestData.Register(network));
        var issue = fixture.Issue("anchor-depth-three");
        _ = await register.Issue(issue);
        var context = CreateAnchorer(database, network, requiredConfirmationDepth: 3);

        var pending = await context.Anchorer.RunOnceAsync();
        var final = await context.Anchorer.RunOnceAsync();
        var transfer = SyntheticRegisterFixture.Transfer(
            issue.Object, await register.GetHead(issue.Object.ObjectId),
            SyntheticSignatureProvider.CreateKey("anchor-depth-owner"), "anchor-depth-transfer");
        _ = await register.Transfer(transfer);
        var nextPending = await context.Anchorer.RunOnceAsync();
        var nextFinal = await context.Anchorer.RunOnceAsync();
        var receipts = await context.Anchorer.GetFinalReceiptsAsync(issue.Object.ObjectId);

        Assert.Equal(FinalityStatus.Pending, pending.State);
        Assert.Equal(FinalityStatus.Final, final.State);
        Assert.Equal(pending.TransactionId, final.TransactionId);
        Assert.Equal(FinalityStatus.Pending, nextPending.State);
        Assert.Equal(FinalityStatus.Final, nextFinal.State);
        Assert.NotEqual(final.TransactionId, nextFinal.TransactionId);
        Assert.Equal(2, receipts.Count);
        Assert.All(receipts, receipt => Assert.Equal(FinalityStatus.Final, receipt.Status));
        Assert.Equal(2, context.Chain.KnownTransactionCount - 1);
        Assert.Equal(2, await ScalarInt(database, "SELECT count(*) FROM vdo.vdo_anchor_batches WHERE state = 'final';"));
    }

    [Fact]
    public async Task Dropped_transaction_is_rebroadcast_with_identical_bytes_and_txid()
    {
        await using var database = await PostgreSqlTestDatabase.CreateAsync(cluster);
        var network = Guid.NewGuid().ToString("D");
        var register = PostgreSqlAdapterTestData.CreateRegister(database, network);
        var issue = new SyntheticRegisterFixture(
            new SyntheticSignatureProvider(), PostgreSqlAdapterTestData.Register(network)).Issue("anchor-dropped");
        _ = await register.Issue(issue);
        var context = CreateAnchorer(database, network, produceBlockOnSubmit: false);
        var pending = await context.Anchorer.RunOnceAsync();
        Assert.True(context.Chain.DropTransaction(pending.TransactionId!));

        var error = await Assert.ThrowsAsync<RegisterException>(() => context.Anchorer.RunOnceAsync());
        Assert.Equal(ScooterCoinErrorCodes.TransactionDropped, error.ErrorCode);
        Assert.Equal("dropped", (await ReadBatch(database)).State);
        var rebroadcast = await context.Anchorer.RunOnceAsync();
        _ = context.Boundary.MineBlock();
        var final = await context.Anchorer.RunOnceAsync();

        Assert.Equal(pending.TransactionId, rebroadcast.TransactionId);
        Assert.Equal(pending.TransactionId, final.TransactionId);
        Assert.Equal(FinalityStatus.Final, final.State);
        Assert.Equal(1, context.Chain.KnownTransactionCount - 1);
    }

    [Fact]
    public async Task Reorg_of_final_batch_is_reported_then_returns_to_pending_and_final_without_replacement()
    {
        await using var database = await PostgreSqlTestDatabase.CreateAsync(cluster);
        var network = Guid.NewGuid().ToString("D");
        var register = PostgreSqlAdapterTestData.CreateRegister(database, network);
        var issue = new SyntheticRegisterFixture(
            new SyntheticSignatureProvider(), PostgreSqlAdapterTestData.Register(network)).Issue("anchor-reorg");
        _ = await register.Issue(issue);
        var context = CreateAnchorer(database, network);
        var final = await context.Anchorer.RunOnceAsync();
        _ = context.Boundary.ReorganizeTip(1);

        var error = await Assert.ThrowsAsync<RegisterException>(() => context.Anchorer.RunOnceAsync());
        Assert.Equal(ScooterCoinErrorCodes.Reorged, error.ErrorCode);
        Assert.Equal("reorged", (await ReadBatch(database)).State);
        var pending = await context.Anchorer.RunOnceAsync();
        Assert.Equal(FinalityStatus.Pending, pending.State);
        Assert.Equal(final.TransactionId, pending.TransactionId);
        _ = context.Boundary.MineBlock();
        var remined = await context.Anchorer.RunOnceAsync();
        Assert.Equal(FinalityStatus.Final, remined.State);
        Assert.Equal(final.TransactionId, remined.TransactionId);
    }

    [Fact]
    public async Task Final_anchor_remined_between_observations_still_passes_through_reorged()
    {
        await using var database = await PostgreSqlTestDatabase.CreateAsync(cluster);
        var network = Guid.NewGuid().ToString("D");
        var register = PostgreSqlAdapterTestData.CreateRegister(database, network);
        var issue = new SyntheticRegisterFixture(
            new SyntheticSignatureProvider(), PostgreSqlAdapterTestData.Register(network)).Issue("anchor-direct-remine");
        _ = await register.Issue(issue);
        var context = CreateAnchorer(database, network);
        var original = await context.Anchorer.RunOnceAsync();
        var originalStored = await ReadBatch(database);
        _ = context.Chain.ReorganizeTip(1, 900, returnTransactionsToMempool: true, remineReturnedTransactions: true);

        var error = await Assert.ThrowsAsync<RegisterException>(() => context.Anchorer.RunOnceAsync());
        Assert.Equal(ScooterCoinErrorCodes.Reorged, error.ErrorCode);
        var rebuilt = await context.Anchorer.RunOnceAsync();
        Assert.Equal(original.TransactionId, rebuilt.TransactionId);
        Assert.Equal(FinalityStatus.Final, rebuilt.State);
        var rebuiltStored = await ReadBatch(database);
        Assert.Equal(FinalityStatus.Final, rebuiltStored.State);
        Assert.NotEqual(originalStored.BlockHash, rebuiltStored.BlockHash);
    }

    [Fact]
    public async Task Application_role_cannot_plan_a_batch_that_skips_an_earlier_event()
    {
        await using var database = await PostgreSqlTestDatabase.CreateAsync(cluster);
        var network = Guid.NewGuid().ToString("D");
        var register = PostgreSqlAdapterTestData.CreateRegister(database, network);
        var fixture = new SyntheticRegisterFixture(
            new SyntheticSignatureProvider(), PostgreSqlAdapterTestData.Register(network));
        var skipped = fixture.Issue("anchor-skipped-event");
        var included = fixture.Issue("anchor-included-event");
        _ = await register.Issue(skipped);
        _ = await register.Issue(included);
        var context = CreateAnchorer(database, network);
        var funding = context.Chain.GetUnspentOutputs().Single().OutPoint;
        var batchId = Guid.NewGuid();
        var observedAt = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

        await using (var connection = await database.OpenApplicationAsync())
        {
            await using (var insert = connection.CreateCommand())
            {
                insert.CommandText = """
                    INSERT INTO vdo.vdo_anchor_batches (
                        batch_id, register_network, first_register_sequence, last_register_sequence,
                        event_count, batch_root, funding_transaction_id, funding_output_index,
                        state, required_confirmation_depth, created_at, updated_at)
                    VALUES ($1, $2, 2, 2, 1, $3, $4, $5, 'planned', 1, $6, $6);
                    """;
                Add(insert, batchId, NpgsqlDbType.Uuid);
                Add(insert, Guid.Parse(network), NpgsqlDbType.Uuid);
                Add(insert, Base64Url.DecodeHash(included.Event.EventHash), NpgsqlDbType.Bytea);
                Add(insert, funding.TransactionId, NpgsqlDbType.Text);
                Add(insert, funding.OutputIndex, NpgsqlDbType.Integer);
                Add(insert, observedAt, NpgsqlDbType.TimestampTz);
                await insert.ExecuteNonQueryAsync();
            }

            await using var batchEvent = connection.CreateCommand();
            batchEvent.CommandText = """
                INSERT INTO vdo.vdo_anchor_batch_events (
                    batch_id, event_index, register_sequence, object_id, event_sequence, event_hash)
                VALUES ($1, 0, 2, $2, 0, $3);
                """;
            Add(batchEvent, batchId, NpgsqlDbType.Uuid);
            Add(batchEvent, included.Object.ObjectId, NpgsqlDbType.Uuid);
            Add(batchEvent, Base64Url.DecodeHash(included.Event.EventHash), NpgsqlDbType.Bytea);
            await batchEvent.ExecuteNonQueryAsync();
        }

        var error = await Assert.ThrowsAsync<RegisterException>(() => context.Anchorer.RunOnceAsync());

        Assert.Equal(0, context.Chain.KnownTransactionCount - 1);
        Assert.Equal(RegisterErrorCodes.InvalidEvent, error.ErrorCode);
        Assert.Equal(0, await ScalarInt(database, "SELECT count(*) FROM vdo.vdo_anchor_receipts;"));
    }

    [Fact]
    public async Task Concurrent_appends_are_covered_exactly_once_without_range_gaps()
    {
        await using var database = await PostgreSqlTestDatabase.CreateAsync(cluster);
        var network = Guid.NewGuid().ToString("D");
        var register = PostgreSqlAdapterTestData.CreateRegister(database, network);
        var fixture = new SyntheticRegisterFixture(new SyntheticSignatureProvider(), PostgreSqlAdapterTestData.Register(network));
        var context = CreateAnchorer(database, network);
        var writeTasks = Enumerable.Range(0, 12).Select(index => Task.Run(async () =>
        {
            await Task.Yield();
            var command = fixture.Issue("anchor-concurrent-" + index);
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    _ = await register.Issue(command);
                    break;
                }
                catch (RegisterException exception) when (exception.ErrorCode == RegisterErrorCodes.RegisterUnavailable && attempt < 30)
                {
                    await Task.Delay(10);
                }
            }
        })).ToArray();
        var anchorTask = Task.Run(async () =>
        {
            for (var index = 0; index < 8; index++)
            {
                _ = await context.Anchorer.RunOnceAsync();
                await Task.Yield();
            }
        });
        await Task.WhenAll(writeTasks.Append(anchorTask));
        for (var index = 0; index < 20 &&
            (long)(await Scalar(database, "SELECT count(*) FROM vdo.vdo_anchor_batch_events;"))! < writeTasks.Length; index++)
        {
            _ = await context.Anchorer.RunOnceAsync();
        }

        await using var connection = await database.OpenSuperuserAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT count(*), count(DISTINCT register_sequence), min(event_index), max(event_index)
            FROM vdo.vdo_anchor_batch_events;
            SELECT count(*) FROM vdo.vdo_anchor_batches WHERE state <> 'final';
            SELECT count(*) FROM vdo.vdo_events e
            WHERE NOT EXISTS (SELECT 1 FROM vdo.vdo_anchor_batch_events be WHERE be.register_sequence = e.register_sequence);
            """;
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(12L, reader.GetInt64(0));
        Assert.Equal(12L, reader.GetInt64(1));
        Assert.Equal(0, reader.GetInt32(2));
        Assert.True(await reader.NextResultAsync());
        Assert.True(await reader.ReadAsync());
        Assert.Equal(0L, reader.GetInt64(0));
        Assert.True(await reader.NextResultAsync());
        Assert.True(await reader.ReadAsync());
        Assert.Equal(0L, reader.GetInt64(0));
    }

    private static AnchorContext CreateAnchorer(
        PostgreSqlTestDatabase database,
        string network,
        SimulatedChain? existingChain = null,
        SimulatedScooterCoinChain? existingBoundary = null,
        bool produceBlockOnSubmit = true,
        bool failBeforeSubmit = false,
        bool failAfterSubmit = false,
        bool failBeforePrepare = false,
        bool failAfterObservation = false,
        int requiredConfirmationDepth = 1)
    {
        var chain = existingChain ?? new SimulatedChain(ScooterCoinChainOptions.SimnetChainId);
        var boundary = existingBoundary ?? new SimulatedScooterCoinChain(
            chain, produceBlockOnSubmit, advanceToConfirmationDepth: requiredConfirmationDepth);
        IScooterCoinChain boundaryWithFailure = failBeforeSubmit || failAfterSubmit || failBeforePrepare || failAfterObservation
            ? new FailingSubmissionChain(boundary, failBeforeSubmit, failAfterSubmit, failBeforePrepare, failAfterObservation)
            : boundary;
        var funding = chain.GetUnspentOutputs().Single().OutPoint;
        var options = new ScooterCoinChainOptions
        {
            InitialFundingOutPoint = new ChainOutPoint(funding.TransactionId, funding.OutputIndex),
            RequiredConfirmationDepth = requiredConfirmationDepth,
        };
        var signer = new SyntheticSignatureProvider();
        return new AnchorContext(
            new PostgreSqlScooterCoinAnchorer(
                database.ApplicationConnectionString, network, boundaryWithFailure, signer, options),
            chain,
            boundary);
    }

    private static async Task<StoredBatch> ReadBatch(PostgreSqlTestDatabase database)
    {
        await using var connection = await database.OpenSuperuserAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT state, transaction_id, raw_transaction, block_hash FROM vdo.vdo_anchor_batches ORDER BY created_at DESC LIMIT 1;";
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return new StoredBatch(
            reader.GetString(0),
            await reader.IsDBNullAsync(1) ? null : reader.GetString(1),
            await reader.IsDBNullAsync(2) ? null : reader.GetFieldValue<byte[]>(2),
            await reader.IsDBNullAsync(3) ? null : reader.GetString(3));
    }

    private static void Add(NpgsqlCommand command, object value, NpgsqlDbType type) =>
        command.Parameters.Add(new NpgsqlParameter { Value = value, NpgsqlDbType = type });

    private static async Task<int> ScalarInt(PostgreSqlTestDatabase database, string sql) =>
        checked((int)(long)(await Scalar(database, sql))!);

    private static async Task<object?> Scalar(PostgreSqlTestDatabase database, string sql)
    {
        await using var connection = await database.OpenSuperuserAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync();
    }

    private sealed record AnchorContext(
        PostgreSqlScooterCoinAnchorer Anchorer,
        SimulatedChain Chain,
        SimulatedScooterCoinChain Boundary);

    private sealed record StoredBatch(string State, string? TransactionId, byte[]? RawTransaction, string? BlockHash);

    private sealed class FailingSubmissionChain(
        SimulatedScooterCoinChain inner,
        bool before,
        bool after,
        bool beforePrepare,
        bool afterObservation) : IScooterCoinChain
    {
        private bool _failed;
        public string ChainId => inner.ChainId;
        public string GenesisHash => inner.GenesisHash;
        public Task<ChainBlockHeader?> GetBlockHeader(string blockHash, CancellationToken cancellationToken = default) => inner.GetBlockHeader(blockHash, cancellationToken);
        public Task<ChainMerkleProof?> GetMerkleBranch(string blockHash, string transactionId, CancellationToken cancellationToken = default) => inner.GetMerkleBranch(blockHash, transactionId, cancellationToken);
        public Task<ChainTip> GetTip(CancellationToken cancellationToken = default) => inner.GetTip(cancellationToken);
        public async Task<ChainTransactionObservation?> GetTransaction(string transactionId, CancellationToken cancellationToken = default)
        {
            var observation = await inner.GetTransaction(transactionId, cancellationToken);
            if (!_failed && afterObservation && observation?.Status == ChainTransactionStatus.Confirmed)
            {
                _failed = true;
                throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
            }

            return observation;
        }

        public async Task<ChainUnspentOutput?> GetUnspentOutput(ChainOutPoint outPoint, CancellationToken cancellationToken = default)
        {
            if (!_failed && beforePrepare)
            {
                _failed = true;
                throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
            }

            return await inner.GetUnspentOutput(outPoint, cancellationToken);
        }

        public async Task<ChainSubmissionResult> SubmitTransaction(ReadOnlyMemory<byte> rawTransaction, CancellationToken cancellationToken = default)
        {
            if (!_failed && before)
            {
                _failed = true;
                throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
            }

            var result = await inner.SubmitTransaction(rawTransaction, cancellationToken);
            if (!_failed && after)
            {
                _failed = true;
                throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
            }

            return result;
        }
    }
}
