// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Vdo.Core;
using Vdo.Register.Abstractions;
using Vdo.Register.ScooterCoin;

namespace Vdo.Register.PostgreSql;

/// <summary>Persists and resumes one ordered PostgreSQL event batch per ScooterCoin anchor transaction.</summary>
public sealed class PostgreSqlScooterCoinAnchorer : IPostgreSqlAnchorReceiptSource
{
    private const long AdvisoryLockKey = 514550482539857922;
    private readonly string _connectionString;
    private readonly Guid _networkId;
    private readonly IScooterCoinChain _chain;
    private readonly ScooterCoinBatchAnchor _batchAnchor;
    private readonly ScooterCoinChainOptions _chainOptions;
    private readonly PostgreSqlAnchoringOptions _options;
    private readonly TimeProvider _timeProvider;

    public PostgreSqlScooterCoinAnchorer(
        string connectionString,
        string network,
        IScooterCoinChain chain,
        IReceiptSigner receiptSigner,
        ScooterCoinChainOptions chainOptions,
        PostgreSqlAnchoringOptions? options = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentException.ThrowIfNullOrWhiteSpace(network);
        ArgumentNullException.ThrowIfNull(chain);
        ArgumentNullException.ThrowIfNull(receiptSigner);
        ArgumentNullException.ThrowIfNull(chainOptions);
        if (!Guid.TryParseExact(network, "D", out _networkId) || _networkId.ToString("D") != network)
        {
            throw new ArgumentException("The PostgreSQL register network must be a lowercase canonical UUID.", nameof(network));
        }

        _connectionString = connectionString;
        _chain = chain;
        _chainOptions = chainOptions;
        _options = options ?? new PostgreSqlAnchoringOptions();
        _options.Validate();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _batchAnchor = new ScooterCoinBatchAnchor(chain, receiptSigner, chainOptions);
    }

    public async Task<PostgreSqlAnchorRunResult> RunOnceAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await using var connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await LockAsync(connection, cancellationToken).ConfigureAwait(false);
            try
            {
                var batches = await ReadAllAsync(connection, cancellationToken).ConfigureAwait(false);
                await RequireCompleteCoverageAsync(connection, batches, cancellationToken).ConfigureAwait(false);
                PostgreSqlAnchorRunResult? lastResult = null;
                foreach (var batch in batches)
                {
                    lastResult = await ProcessAsync(connection, batch, cancellationToken).ConfigureAwait(false);
                    if (lastResult.State != FinalityStatus.Final)
                    {
                        return lastResult;
                    }
                }

                var planned = await PlanNextAsync(connection, cancellationToken).ConfigureAwait(false);
                if (planned is null)
                {
                    return lastResult ?? new PostgreSqlAnchorRunResult(null, "idle", 0, null);
                }

                return await ProcessAsync(connection, planned, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                await UnlockAsync(connection, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (PostgresException exception)
        {
            throw new RegisterException(exception.SqlState == "VDO08"
                ? RegisterErrorCodes.PolicyDenied
                : RegisterErrorCodes.RegisterUnavailable);
        }
        catch (NpgsqlException)
        {
            throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
        }
        catch (TimeoutException)
        {
            throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
        }
    }

    public async Task<IReadOnlyList<VdoReceipt>> GetFinalReceiptsAsync(
        Guid objectId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var receipts = new List<VdoReceipt>();
            await using var connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = Command(connection, null, """
                SELECT r.canonical_receipt
                FROM vdo.vdo_anchor_receipts AS r
                JOIN vdo.vdo_anchor_batches AS b ON b.batch_id = r.batch_id
                JOIN vdo.vdo_anchor_batch_events AS be
                  ON be.batch_id = r.batch_id AND be.object_id = r.object_id AND be.event_hash = r.event_hash
                WHERE r.object_id = $1 AND b.register_network = $2 AND b.state = 'final'
                ORDER BY b.first_register_sequence, be.event_index;
                """);
            command.Parameters.AddAnchorParameter(objectId, NpgsqlDbType.Uuid);
            command.Parameters.AddAnchorParameter(_networkId, NpgsqlDbType.Uuid);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var canonical = reader.GetFieldValue<byte[]>(0);
                var receipt = VdoJson.DeserializeReceipt(canonical);
                if (receipt.ObjectId != objectId || receipt.ProtocolVersion != ScooterCoinBatchAnchor.PostgreSqlReceiptProtocol ||
                    receipt.Role != "anchor" || receipt.Status != FinalityStatus.Final)
                {
                    throw new RegisterException(RegisterErrorCodes.InvalidObject);
                }

                HashBindings.ValidateReceiptHash(receipt);
                if (!canonical.AsSpan().SequenceEqual(VdoJson.SerializeReceipt(receipt)))
                {
                    throw new RegisterException(RegisterErrorCodes.InvalidObject);
                }

                receipts.Add(receipt);
            }

            return receipts;
        }
        catch (VdoFormatException exception)
        {
            throw new RegisterException(exception.ErrorCode);
        }
        catch (PostgresException)
        {
            throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
        }
        catch (NpgsqlException)
        {
            throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
        }
    }

    private async Task<IReadOnlyList<Batch>> ReadAllAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        var ids = new List<Guid>();
        await using (var command = Command(connection, null, """
            SELECT batch_id FROM vdo.vdo_anchor_batches
            WHERE register_network = $1
            ORDER BY first_register_sequence;
            """))
        {
            command.Parameters.AddAnchorParameter(_networkId, NpgsqlDbType.Uuid);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                ids.Add(reader.GetGuid(0));
            }
        }

        var batches = new List<Batch>(ids.Count);
        foreach (var id in ids)
        {
            batches.Add(await ReadBatchAsync(connection, id, null, cancellationToken).ConfigureAwait(false));
        }

        return batches;
    }

    private async Task RequireCompleteCoverageAsync(
        NpgsqlConnection connection,
        IReadOnlyList<Batch> batches,
        CancellationToken cancellationToken)
    {
        if (batches.Count == 0)
        {
            return;
        }

        var coveredThrough = batches.Max(batch => batch.LastRegisterSequence);
        await using var command = Command(connection, null, """
            SELECT e.register_sequence
            FROM vdo.vdo_events AS e
            JOIN vdo.vdo_objects AS o ON o.object_id = e.object_id
            WHERE o.register_network = $1 AND e.register_sequence <= $2
              AND NOT EXISTS (
                  SELECT 1 FROM vdo.vdo_anchor_batch_events AS be
                  WHERE be.register_sequence = e.register_sequence)
            ORDER BY e.register_sequence
            LIMIT 1;
            """);
        command.Parameters.AddAnchorParameter(_networkId, NpgsqlDbType.Uuid);
        command.Parameters.AddAnchorParameter(coveredThrough, NpgsqlDbType.Bigint);
        if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null)
        {
            throw new RegisterException(RegisterErrorCodes.InvalidEvent);
        }
    }

    private async Task<Batch?> PlanNextAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);
        await using (var activeCommand = Command(connection, transaction, """
            SELECT batch_id FROM vdo.vdo_anchor_batches
            WHERE register_network = $1 AND state <> 'final'
            ORDER BY first_register_sequence DESC LIMIT 1;
            """))
        {
            activeCommand.Parameters.AddAnchorParameter(_networkId, NpgsqlDbType.Uuid);
            var activeId = (Guid?)await activeCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (activeId.HasValue)
            {
                var active = await ReadBatchAsync(connection, activeId.Value, transaction, cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return active;
            }
        }

        long after;
        await using (var maximum = Command(connection, transaction, """
            SELECT COALESCE(MAX(last_register_sequence), 0) FROM vdo.vdo_anchor_batches WHERE register_network = $1;
            """))
        {
            maximum.Parameters.AddAnchorParameter(_networkId, NpgsqlDbType.Uuid);
            after = (long)(await maximum.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        }

        var events = new List<BatchEvent>();
        await using (var command = Command(connection, transaction, """
            SELECT e.register_sequence, e.object_id, e.sequence, e.event_hash, e.canonical_event
            FROM vdo.vdo_events AS e
            JOIN vdo.vdo_objects AS o ON o.object_id = e.object_id
            WHERE o.register_network = $1 AND e.register_sequence > $2
            ORDER BY e.register_sequence
            LIMIT $3;
            """))
        {
            command.Parameters.AddAnchorParameter(_networkId, NpgsqlDbType.Uuid);
            command.Parameters.AddAnchorParameter(after, NpgsqlDbType.Bigint);
            command.Parameters.AddAnchorParameter(_options.BatchSize, NpgsqlDbType.Integer);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                events.Add(new BatchEvent(
                    reader.GetInt64(0),
                    reader.GetGuid(1),
                    reader.GetInt64(2),
                    reader.GetFieldValue<byte[]>(3),
                    reader.GetFieldValue<byte[]>(4)));
            }
        }

        if (events.Count == 0)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }

        var funding = await EnsureStateAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        var eventHashes = events.Select(item => Base64Url.Encode(item.EventHash)).ToArray();
        var root = Base64Url.DecodeHash(PostgreSqlAnchorMerkle.ComputeRoot(eventHashes));
        var now = Now();
        var batch = new Batch(
            BatchId(events[0].RegisterSequence, events[^1].RegisterSequence, root),
            events[0].RegisterSequence,
            events[^1].RegisterSequence,
            root,
            funding.TransactionId,
            funding.OutputIndex,
            null,
            null,
            "planned",
            null,
            null,
            events.ToArray());
        await using (var insert = Command(connection, transaction, """
            INSERT INTO vdo.vdo_anchor_batches (
                batch_id, register_network, first_register_sequence, last_register_sequence, event_count,
                batch_root, funding_transaction_id, funding_output_index, state,
                required_confirmation_depth, created_at, updated_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, 'planned', $9, $10, $10);
            """))
        {
            insert.Parameters.AddAnchorParameter(batch.BatchId, NpgsqlDbType.Uuid);
            insert.Parameters.AddAnchorParameter(_networkId, NpgsqlDbType.Uuid);
            insert.Parameters.AddAnchorParameter(batch.FirstRegisterSequence, NpgsqlDbType.Bigint);
            insert.Parameters.AddAnchorParameter(batch.LastRegisterSequence, NpgsqlDbType.Bigint);
            insert.Parameters.AddAnchorParameter(batch.Events.Length, NpgsqlDbType.Integer);
            insert.Parameters.AddAnchorParameter(batch.Root, NpgsqlDbType.Bytea);
            insert.Parameters.AddAnchorParameter(batch.FundingTransactionId, NpgsqlDbType.Text);
            insert.Parameters.AddAnchorParameter(batch.FundingOutputIndex, NpgsqlDbType.Integer);
            insert.Parameters.AddAnchorParameter(_chainOptions.RequiredConfirmationDepth, NpgsqlDbType.Integer);
            insert.Parameters.AddAnchorParameter(now, NpgsqlDbType.TimestampTz);
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        for (var index = 0; index < events.Count; index++)
        {
            var item = events[index];
            await using var insert = Command(connection, transaction, """
                INSERT INTO vdo.vdo_anchor_batch_events (
                    batch_id, event_index, register_sequence, object_id, event_sequence, event_hash)
                VALUES ($1, $2, $3, $4, $5, $6);
                """);
            insert.Parameters.AddAnchorParameter(batch.BatchId, NpgsqlDbType.Uuid);
            insert.Parameters.AddAnchorParameter(index, NpgsqlDbType.Integer);
            insert.Parameters.AddAnchorParameter(item.RegisterSequence, NpgsqlDbType.Bigint);
            insert.Parameters.AddAnchorParameter(item.ObjectId, NpgsqlDbType.Uuid);
            insert.Parameters.AddAnchorParameter(item.EventSequence, NpgsqlDbType.Bigint);
            insert.Parameters.AddAnchorParameter(item.EventHash, NpgsqlDbType.Bytea);
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return batch;
    }

    private async Task<PostgreSqlAnchorRunResult> ProcessAsync(
        NpgsqlConnection connection,
        Batch batch,
        CancellationToken cancellationToken)
    {
        PreparedScooterCoinAnchor prepared;
        if (batch.RawTransaction is null || batch.TransactionId is null)
        {
            prepared = await _batchAnchor.PrepareAsync(
                Base64Url.Encode(batch.Root),
                new ChainOutPoint(batch.FundingTransactionId, batch.FundingOutputIndex),
                cancellationToken).ConfigureAwait(false);
            await SavePreparedAsync(connection, batch, prepared, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            prepared = ScooterCoinBatchAnchor.Restore(
                Base64Url.Encode(batch.Root),
                new ChainOutPoint(batch.FundingTransactionId, batch.FundingOutputIndex),
                batch.TransactionId,
                batch.RawTransaction);
        }

        if (batch.State is "planned" or "dropped" or "reorged")
        {
            var beforeBroadcast = await _batchAnchor.ObserveAsync(prepared, cancellationToken).ConfigureAwait(false);
            if (batch.State != "planned" || beforeBroadcast is null)
            {
                await _batchAnchor.BroadcastAsync(prepared, cancellationToken).ConfigureAwait(false);
            }

            await MarkBroadcastAsync(connection, batch.BatchId, cancellationToken).ConfigureAwait(false);
        }

        var observation = await _batchAnchor.ObserveAsync(prepared, cancellationToken).ConfigureAwait(false);
        if (observation is null)
        {
            await MarkDroppedAsync(connection, batch.BatchId, cancellationToken).ConfigureAwait(false);
            throw new RegisterException(ScooterCoinErrorCodes.TransactionDropped);
        }

        var state = State(observation);
        var finalBlockChanged = batch.State == FinalityStatus.Final &&
            (batch.BlockHash != observation.BlockHash || batch.BlockHeight != observation.BlockHeight);
        if (batch.State == FinalityStatus.Final && state == FinalityStatus.Final && !finalBlockChanged)
        {
            return new PostgreSqlAnchorRunResult(batch.BatchId, state, batch.Events.Length, prepared.TransactionId);
        }

        if (batch.State == FinalityStatus.Final && (state != FinalityStatus.Final || finalBlockChanged))
        {
            await SaveObservationAsync(connection, batch, prepared, observation, "reorged", cancellationToken).ConfigureAwait(false);
            throw new RegisterException(ScooterCoinErrorCodes.Reorged);
        }

        await SaveObservationAsync(connection, batch, prepared, observation, state, cancellationToken).ConfigureAwait(false);
        return new PostgreSqlAnchorRunResult(batch.BatchId, state, batch.Events.Length, prepared.TransactionId);
    }

    private string State(ChainTransactionObservation observation) => observation.Status switch
    {
        ChainTransactionStatus.Confirmed when observation.ConfirmationDepth >= _chainOptions.RequiredConfirmationDepth => FinalityStatus.Final,
        ChainTransactionStatus.Confirmed or ChainTransactionStatus.Pending => FinalityStatus.Pending,
        ChainTransactionStatus.Reorged => FinalityStatus.Reorged,
        ChainTransactionStatus.Unknown => FinalityStatus.Reorged,
        _ => throw new RegisterException(RegisterErrorCodes.Internal),
    };

    private async Task SavePreparedAsync(
        NpgsqlConnection connection,
        Batch batch,
        PreparedScooterCoinAnchor prepared,
        CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);
        await using (var update = Command(connection, transaction, """
            UPDATE vdo.vdo_anchor_batches
            SET transaction_id = $2, raw_transaction = $3, state = 'planned', updated_at = $4
            WHERE batch_id = $1 AND state = 'planned' AND transaction_id IS NULL AND raw_transaction IS NULL;
            """))
        {
            update.Parameters.AddAnchorParameter(batch.BatchId, NpgsqlDbType.Uuid);
            update.Parameters.AddAnchorParameter(prepared.TransactionId, NpgsqlDbType.Text);
            update.Parameters.AddAnchorParameter(prepared.RawTransaction, NpgsqlDbType.Bytea);
            update.Parameters.AddAnchorParameter(Now(), NpgsqlDbType.TimestampTz);
            if (await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
            {
                throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
            }
        }

        await using (var state = Command(connection, transaction, """
            UPDATE vdo.vdo_anchor_state
            SET next_funding_transaction_id = $2, next_funding_output_index = $3
            WHERE singleton = true AND register_network = $1 AND
                  next_funding_transaction_id = $4 AND next_funding_output_index = $5;
            """))
        {
            state.Parameters.AddAnchorParameter(_networkId, NpgsqlDbType.Uuid);
            state.Parameters.AddAnchorParameter(prepared.TransactionId, NpgsqlDbType.Text);
            state.Parameters.AddAnchorParameter(prepared.FundingChangeIndex, NpgsqlDbType.Integer);
            state.Parameters.AddAnchorParameter(batch.FundingTransactionId, NpgsqlDbType.Text);
            state.Parameters.AddAnchorParameter(batch.FundingOutputIndex, NpgsqlDbType.Integer);
            if (await state.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
            {
                throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task MarkBroadcastAsync(NpgsqlConnection connection, Guid batchId, CancellationToken cancellationToken)
    {
        await using var command = Command(connection, null, """
            UPDATE vdo.vdo_anchor_batches SET state = 'broadcast', updated_at = transaction_timestamp()
            WHERE batch_id = $1 AND state IN ('planned', 'broadcast', 'dropped', 'reorged');
            """);
        command.Parameters.AddAnchorParameter(batchId, NpgsqlDbType.Uuid);
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
        {
            throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
        }
    }

    private async Task MarkDroppedAsync(NpgsqlConnection connection, Guid batchId, CancellationToken cancellationToken)
    {
        await using var command = Command(connection, null, """
            UPDATE vdo.vdo_anchor_batches
            SET state = 'dropped', confirmation_depth = 0, block_hash = NULL, block_height = NULL,
                block_header = NULL, transaction_merkle_branch = NULL, transaction_merkle_index = NULL,
                updated_at = transaction_timestamp()
            WHERE batch_id = $1;
            """);
        command.Parameters.AddAnchorParameter(batchId, NpgsqlDbType.Uuid);
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task SaveObservationAsync(
        NpgsqlConnection connection,
        Batch batch,
        PreparedScooterCoinAnchor prepared,
        ChainTransactionObservation observation,
        string state,
        CancellationToken cancellationToken)
    {
        ChainTip tip = await _chain.GetTip(cancellationToken).ConfigureAwait(false);
        ChainBlockHeader? header = null;
        ChainMerkleProof? merkle = null;
        if (observation.Status == ChainTransactionStatus.Confirmed)
        {
            if (observation.BlockHash is null || observation.BlockHeight is null || observation.ConfirmationDepth < 1)
            {
                throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
            }

            header = await _chain.GetBlockHeader(observation.BlockHash, cancellationToken).ConfigureAwait(false);
            merkle = await _chain.GetMerkleBranch(observation.BlockHash, observation.TransactionId, cancellationToken).ConfigureAwait(false);
            if (header is null || merkle is null || header.Height != observation.BlockHeight)
            {
                throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
            }
        }
        else
        {
            observation = observation with { ConfirmationDepth = 0, BlockHash = null, BlockHeight = null };
        }

        var receipts = new List<VdoReceipt>();
        var observedAt = Now();
        if (state == FinalityStatus.Final)
        {
            var hashes = batch.Events.Select(item => Base64Url.Encode(item.EventHash)).ToArray();
            for (var index = 0; index < batch.Events.Length; index++)
            {
                var item = batch.Events[index];
                var historyEvent = VdoJson.DeserializeEvent(item.CanonicalEvent);
                if (historyEvent.ObjectId != item.ObjectId || historyEvent.Sequence != item.EventSequence ||
                    historyEvent.EventHash != Base64Url.Encode(item.EventHash))
                {
                    throw new RegisterException(RegisterErrorCodes.InvalidEvent);
                }

                var receipt = await _batchAnchor.CreateReceiptAsync(
                    prepared,
                    item.ObjectId,
                    historyEvent,
                    batch.BatchId,
                    batch.FirstRegisterSequence,
                    batch.LastRegisterSequence,
                    batch.Events.Length,
                    index,
                    PostgreSqlAnchorMerkle.CreateBranch(hashes, index),
                    observation,
                    observedAt,
                    cancellationToken).ConfigureAwait(false);
                if (receipt.Status != FinalityStatus.Final ||
                    receipt.Details.GetProperty("block_hash").GetString() != observation.BlockHash ||
                    receipt.Details.GetProperty("confirmation_depth").GetInt32() != observation.ConfirmationDepth)
                {
                    throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
                }

                receipts.Add(receipt);
            }
        }

        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);
        await using (var update = Command(connection, transaction, """
            UPDATE vdo.vdo_anchor_batches
            SET state = $2, block_hash = $3, block_height = $4, confirmation_depth = $5,
                observed_tip_hash = $6, block_header = $7, transaction_merkle_branch = $8,
                transaction_merkle_index = $9, updated_at = $10
            WHERE batch_id = $1;
            """))
        {
            update.Parameters.AddAnchorParameter(batch.BatchId, NpgsqlDbType.Uuid);
            update.Parameters.AddAnchorParameter(state, NpgsqlDbType.Text);
            update.Parameters.AddAnchorParameter(observation.BlockHash is null ? DBNull.Value : observation.BlockHash, NpgsqlDbType.Text);
            update.Parameters.AddAnchorParameter(observation.BlockHeight is null ? DBNull.Value : observation.BlockHeight.Value, NpgsqlDbType.Bigint);
            update.Parameters.AddAnchorParameter(observation.ConfirmationDepth, NpgsqlDbType.Integer);
            update.Parameters.AddAnchorParameter(tip.BlockHash, NpgsqlDbType.Text);
            update.Parameters.AddAnchorParameter(header is null ? DBNull.Value : JsonSerializer.Serialize(Header(header)), NpgsqlDbType.Jsonb);
            update.Parameters.AddAnchorParameter(merkle is null ? DBNull.Value : JsonSerializer.Serialize(merkle.Branch), NpgsqlDbType.Jsonb);
            update.Parameters.AddAnchorParameter(merkle is null ? DBNull.Value : merkle.TransactionIndex, NpgsqlDbType.Integer);
            update.Parameters.AddAnchorParameter(observedAt, NpgsqlDbType.TimestampTz);
            _ = await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        for (var index = 0; index < receipts.Count; index++)
        {
            var item = batch.Events[index];
            var canonical = VdoJson.SerializeReceipt(receipts[index]);
            await using var upsert = Command(connection, transaction, """
                INSERT INTO vdo.vdo_anchor_receipts (batch_id, object_id, event_hash, canonical_receipt, observed_at)
                VALUES ($1, $2, $3, $4, $5)
                ON CONFLICT (object_id, event_hash) DO UPDATE
                SET canonical_receipt = EXCLUDED.canonical_receipt, observed_at = EXCLUDED.observed_at
                WHERE vdo.vdo_anchor_receipts.batch_id = EXCLUDED.batch_id;
                """);
            upsert.Parameters.AddAnchorParameter(batch.BatchId, NpgsqlDbType.Uuid);
            upsert.Parameters.AddAnchorParameter(item.ObjectId, NpgsqlDbType.Uuid);
            upsert.Parameters.AddAnchorParameter(item.EventHash, NpgsqlDbType.Bytea);
            upsert.Parameters.AddAnchorParameter(canonical, NpgsqlDbType.Bytea);
            upsert.Parameters.AddAnchorParameter(observedAt, NpgsqlDbType.TimestampTz);
            _ = await upsert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<ChainOutPoint> EnsureStateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        var initial = _chainOptions.InitialFundingOutPoint;
        await using (var insert = Command(connection, transaction, """
            INSERT INTO vdo.vdo_anchor_state (
                singleton, register_network, next_funding_transaction_id, next_funding_output_index)
            VALUES (true, $1, $2, $3)
            ON CONFLICT (singleton) DO NOTHING;
            """))
        {
            insert.Parameters.AddAnchorParameter(_networkId, NpgsqlDbType.Uuid);
            insert.Parameters.AddAnchorParameter(initial.TransactionId, NpgsqlDbType.Text);
            insert.Parameters.AddAnchorParameter(initial.OutputIndex, NpgsqlDbType.Integer);
            _ = await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using var query = Command(connection, transaction, """
            SELECT next_funding_transaction_id, next_funding_output_index
            FROM vdo.vdo_anchor_state WHERE singleton = true AND register_network = $1 FOR UPDATE;
            """);
        query.Parameters.AddAnchorParameter(_networkId, NpgsqlDbType.Uuid);
        await using var reader = await query.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new RegisterException(RegisterErrorCodes.PolicyDenied);
        }

        return new ChainOutPoint(reader.GetString(0), reader.GetInt32(1));
    }

    private async Task<Batch> ReadBatchAsync(
        NpgsqlConnection connection,
        Guid batchId,
        NpgsqlTransaction? transaction,
        CancellationToken cancellationToken)
    {
        Batch batch;
        await using (var command = Command(connection, transaction, """
            SELECT first_register_sequence, last_register_sequence, batch_root,
                   funding_transaction_id, funding_output_index, transaction_id, raw_transaction, state, block_hash, block_height
            FROM vdo.vdo_anchor_batches WHERE batch_id = $1;
            """))
        {
            command.Parameters.AddAnchorParameter(batchId, NpgsqlDbType.Uuid);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new RegisterException(RegisterErrorCodes.NotFound);
            }

            batch = new Batch(
                batchId,
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.GetFieldValue<byte[]>(2),
                reader.GetString(3),
                reader.GetInt32(4),
                await reader.IsDBNullAsync(5, cancellationToken).ConfigureAwait(false) ? null : reader.GetString(5),
                await reader.IsDBNullAsync(6, cancellationToken).ConfigureAwait(false) ? null : reader.GetFieldValue<byte[]>(6),
                reader.GetString(7),
                await reader.IsDBNullAsync(8, cancellationToken).ConfigureAwait(false) ? null : reader.GetString(8),
                await reader.IsDBNullAsync(9, cancellationToken).ConfigureAwait(false) ? null : reader.GetInt64(9),
                []);
        }

        var events = new List<BatchEvent>();
        await using (var command = Command(connection, transaction, """
            SELECT be.register_sequence, be.object_id, be.event_sequence, be.event_hash, e.canonical_event
            FROM vdo.vdo_anchor_batch_events AS be
            JOIN vdo.vdo_events AS e ON e.register_sequence = be.register_sequence
            WHERE be.batch_id = $1
            ORDER BY be.event_index;
            """))
        {
            command.Parameters.AddAnchorParameter(batchId, NpgsqlDbType.Uuid);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                events.Add(new BatchEvent(
                    reader.GetInt64(0), reader.GetGuid(1), reader.GetInt64(2),
                    reader.GetFieldValue<byte[]>(3), reader.GetFieldValue<byte[]>(4)));
            }
        }

        if (events.Count == 0 || events[0].RegisterSequence != batch.FirstRegisterSequence ||
            events[^1].RegisterSequence != batch.LastRegisterSequence ||
            Base64Url.Encode(batch.Root) != PostgreSqlAnchorMerkle.ComputeRoot(events.Select(item => Base64Url.Encode(item.EventHash)).ToArray()))
        {
            throw new RegisterException(RegisterErrorCodes.InvalidEvent);
        }

        return batch with { Events = events.ToArray() };
    }

    private Guid BatchId(long first, long last, byte[] root)
    {
        var text = string.Create(
            CultureInfo.InvariantCulture,
            $"vdo-postgresql-anchor-batch-v1\0{_networkId:D}:{first}:{last}:{Base64Url.Encode(root)}");
        var digest = SHA256.HashData(Encoding.ASCII.GetBytes(text));
        var bytes = digest[..16];
        bytes[6] = (byte)(bytes[6] & 0x0f | 0x40);
        bytes[8] = (byte)(bytes[8] & 0x3f | 0x80);
        return new Guid(bytes);
    }

    private static Dictionary<string, object?> Header(ChainBlockHeader header) => new()
    {
        ["version"] = header.Version,
        ["previous_block_hash"] = header.PreviousBlockHash,
        ["merkle_root"] = header.MerkleRoot,
        ["time"] = header.Time,
        ["height"] = header.Height,
    };

    private async Task LockAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = Command(connection, null, "SELECT pg_advisory_lock($1);");
        command.Parameters.AddAnchorParameter(AdvisoryLockKey, NpgsqlDbType.Bigint);
        _ = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task UnlockAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        if (connection.State != ConnectionState.Open)
        {
            return;
        }

        await using var command = Command(connection, null, "SELECT pg_advisory_unlock($1);");
        command.Parameters.AddAnchorParameter(AdvisoryLockKey, NpgsqlDbType.Bigint);
        _ = await command.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private NpgsqlCommand Command(NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.CommandTimeout = _options.CommandTimeoutSeconds;
        return command;
    }

    private DateTimeOffset Now()
    {
        var value = _timeProvider.GetUtcNow();
        return new DateTimeOffset(value.Ticks - value.Ticks % TimeSpan.TicksPerMillisecond, TimeSpan.Zero);
    }

    private sealed record Batch(
        Guid BatchId,
        long FirstRegisterSequence,
        long LastRegisterSequence,
        byte[] Root,
        string FundingTransactionId,
        int FundingOutputIndex,
        string? TransactionId,
        byte[]? RawTransaction,
        string State,
        string? BlockHash,
        long? BlockHeight,
        BatchEvent[] Events);

    private sealed record BatchEvent(
        long RegisterSequence,
        Guid ObjectId,
        long EventSequence,
        byte[] EventHash,
        byte[] CanonicalEvent);
}

internal static class PostgreSqlAnchorParameters
{
    internal static void AddAnchorParameter(
        this NpgsqlParameterCollection parameters,
        object value,
        NpgsqlDbType dbType)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        var parameter = new NpgsqlParameter { NpgsqlDbType = dbType };
        parameter.Value = value;
        parameters.Add(parameter);
    }
}
