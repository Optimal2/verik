// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Data;
using System.Security.Cryptography;
using Npgsql;
using NpgsqlTypes;
using Vdo.Core;
using Vdo.Register.Abstractions;

namespace Vdo.Register.PostgreSql;

public sealed partial class PostgreSqlRegister
{
    public async Task<CommitResult> Issue(IssueCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            RequireIdempotencyKey(command.IdempotencyKey, RegisterErrorCodes.InvalidObject);
            var requestHash = Base64Url.DecodeHash(RegisterRequestHash.Compute(command));
            ValidateObjectAndEvent(command.Object, command.Event);
            RequireRegister(command.Object.Register);
            _ = VdoHistory.Replay(command.Object, [command.Event]);
            VerifyObjectSignature(command.Object);
            VerifyEventSignature(command.Event);

            var repeated = await TryGetIdempotentResultAsync(
                command.IdempotencyKey, requestHash, command.Event, cancellationToken);
            if (repeated is not null)
            {
                return repeated;
            }

            var prepared = PrepareWrite(
                "issue",
                command.IdempotencyKey,
                requestHash,
                command.Object,
                command.Event,
                null,
                command.Object.Owner);
            return await WriteWithRetryAsync(prepared, cancellationToken);
        }
        catch (VdoFormatException exception)
        {
            throw MapFormat(exception, command.Object?.ObjectId);
        }
    }

    public async Task<CommitResult> Transfer(TransferCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            RequireIdempotencyKey(command.IdempotencyKey, RegisterErrorCodes.InvalidEvent);
            var requestHash = Base64Url.DecodeHash(RegisterRequestHash.Compute(command));
            ValidateEvent(command.Event, command.ExpectedPreviousHash);
            VerifyEventSignature(command.Event);

            var repeated = await TryGetIdempotentResultAsync(
                command.IdempotencyKey, requestHash, command.Event, cancellationToken);
            if (repeated is not null)
            {
                return repeated;
            }

            await using var connection = await OpenConnectionAsync(cancellationToken);
            var stored = await LoadStateAsync(connection, command.Event.ObjectId, cancellationToken);
            if (stored.Head.State == ObjectState.Revoked)
            {
                throw Error(RegisterErrorCodes.Revoked, command.Event.ObjectId, stored.Head);
            }

            if (stored.Head.EventHash != command.ExpectedPreviousHash)
            {
                throw Error(
                    RegisterErrorCodes.ConflictingTransfer,
                    command.Event.ObjectId,
                    stored.Head,
                    command.ExpectedPreviousHash);
            }

            if (command.Event.Sequence != stored.Head.Sequence + 1 ||
                command.Event.PreviousHash != command.ExpectedPreviousHash ||
                command.Event.Operation != "transfer")
            {
                throw Error(RegisterErrorCodes.InvalidEvent, command.Event.ObjectId, stored.Head);
            }

            if (command.Event.Actor != stored.Head.Owner)
            {
                throw Error(RegisterErrorCodes.WrongOwner, command.Event.ObjectId, stored.Head);
            }

            _ = VdoHistory.Replay(stored.Object, [.. stored.Events, command.Event]);
            var prepared = PrepareWrite(
                "transfer",
                command.IdempotencyKey,
                requestHash,
                stored.Object,
                command.Event,
                command.ExpectedPreviousHash,
                command.Event.Recipient!);
            return await WriteWithRetryAsync(prepared, cancellationToken);
        }
        catch (VdoFormatException exception)
        {
            throw MapFormat(exception, command.Event?.ObjectId);
        }
        catch (PostgresException exception)
        {
            throw await MapWriteExceptionAsync(
                exception, command.Event.ObjectId, command.ExpectedPreviousHash, cancellationToken);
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

    public async Task<CommitResult> Revoke(RevokeCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            RequireIdempotencyKey(command.IdempotencyKey, RegisterErrorCodes.InvalidEvent);
            var requestHash = Base64Url.DecodeHash(RegisterRequestHash.Compute(command));
            ValidateEvent(command.Event, command.ExpectedPreviousHash);
            VerifyEventSignature(command.Event);

            var repeated = await TryGetIdempotentResultAsync(
                command.IdempotencyKey, requestHash, command.Event, cancellationToken);
            if (repeated is not null)
            {
                return repeated;
            }

            await using var connection = await OpenConnectionAsync(cancellationToken);
            var stored = await LoadStateAsync(connection, command.Event.ObjectId, cancellationToken);
            if (stored.Head.State == ObjectState.Revoked)
            {
                throw Error(RegisterErrorCodes.Revoked, command.Event.ObjectId, stored.Head);
            }

            if (stored.Head.EventHash != command.ExpectedPreviousHash)
            {
                throw Error(
                    RegisterErrorCodes.StaleHead,
                    command.Event.ObjectId,
                    stored.Head,
                    command.ExpectedPreviousHash);
            }

            if (command.Event.Sequence != stored.Head.Sequence + 1 ||
                command.Event.PreviousHash != command.ExpectedPreviousHash ||
                command.Event.Operation != "revoke" ||
                command.Event.Actor != stored.Object.Issuer ||
                command.Event.Recipient is not null ||
                command.Event.Reason is null)
            {
                throw Error(RegisterErrorCodes.InvalidEvent, command.Event.ObjectId, stored.Head);
            }

            _ = VdoHistory.Replay(stored.Object, [.. stored.Events, command.Event]);
            var prepared = PrepareWrite(
                "revoke",
                command.IdempotencyKey,
                requestHash,
                stored.Object,
                command.Event,
                command.ExpectedPreviousHash,
                stored.Head.Owner);
            return await WriteWithRetryAsync(prepared, cancellationToken);
        }
        catch (VdoFormatException exception)
        {
            throw MapFormat(exception, command.Event?.ObjectId);
        }
        catch (PostgresException exception)
        {
            throw await MapWriteExceptionAsync(
                exception, command.Event.ObjectId, command.ExpectedPreviousHash, cancellationToken);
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

    private async Task<CommitResult> WriteWithRetryAsync(
        PreparedWrite prepared,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= _options.MaxWriteAttempts; attempt++)
        {
            try
            {
                return await ExecuteWriteAttemptAsync(prepared, attempt, cancellationToken);
            }
            catch (PostgresException exception) when (IsRetryable(exception))
            {
                if (attempt == _options.MaxWriteAttempts)
                {
                    throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
                }

                var multiplier = 1 << Math.Min(attempt - 1, 3);
                await Task.Delay(_options.RetryBaseDelay * multiplier, cancellationToken);
            }
            catch (PostgresException exception) when (IsUncertainWriteFailure(exception))
            {
                var resolved = await TryResolveCommittedResultAsync(prepared, cancellationToken);
                if (resolved is not null)
                {
                    return resolved;
                }

                throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
            }
            catch (PostgresException exception)
            {
                throw await MapWriteExceptionAsync(
                    exception,
                    prepared.Object.ObjectId,
                    prepared.ExpectedPreviousHash,
                    cancellationToken);
            }
            catch (TimeoutException)
            {
                var resolved = await TryResolveCommittedResultAsync(prepared, cancellationToken);
                if (resolved is not null)
                {
                    return resolved;
                }

                throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
            }
            catch (NpgsqlException)
            {
                var resolved = await TryResolveCommittedResultAsync(prepared, cancellationToken);
                if (resolved is not null)
                {
                    return resolved;
                }

                throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
            }
        }

        throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
    }

    private async Task<CommitResult> ExecuteWriteAttemptAsync(
        PreparedWrite prepared,
        int attempt,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        if (_writeHook is not null)
        {
            await _writeHook.BeforeTransactionAsync(prepared.Operation, attempt, connection, cancellationToken);
        }

        // Take the session lock before BEGIN so a waiting writer gets a fresh serializable snapshot.
        await AcquireWriteLockAsync(connection, cancellationToken);
        try
        {
            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
            if (_writeHook is not null)
            {
                await _writeHook.BeforeExecuteAsync(
                    prepared.Operation, attempt, connection, transaction, cancellationToken);
            }

            var stored = await ExecuteWriteFunctionAsync(connection, transaction, prepared, cancellationToken);
            if (_writeHook is not null)
            {
                await _writeHook.BeforeCommitAsync(
                    prepared.Operation, attempt, connection, transaction, cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            var result = ToCommitResult(prepared.Event, stored);
            if (_writeHook is not null)
            {
                await _writeHook.AfterCommitAsync(prepared.Operation, attempt, cancellationToken);
            }

            return result;
        }
        finally
        {
            await ReleaseWriteLockAsync(connection);
        }
    }

    private async Task<StoredWriteResult> ExecuteWriteFunctionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        PreparedWrite prepared,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        ConfigureCommand(command);
        command.Transaction = transaction;
        if (prepared.Operation == "issue")
        {
            command.CommandText = "SELECT * FROM vdo.vdo_issue($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12);";
            AddParameter(command, prepared.IdempotencyKey, NpgsqlDbType.Text);
            AddParameter(command, prepared.RequestHash, NpgsqlDbType.Bytea);
            AddParameter(command, prepared.Object.ObjectId, NpgsqlDbType.Uuid);
            AddParameter(command, HashBindings.ComputeObjectHash(prepared.Object), NpgsqlDbType.Bytea);
            AddParameter(command, prepared.CanonicalObject, NpgsqlDbType.Bytea);
            AddParameter(command, _networkId, NpgsqlDbType.Uuid);
            AddParameter(command, prepared.OwnerKeyId, NpgsqlDbType.Text);
            AddParameter(command, prepared.Object.CreatedAt, NpgsqlDbType.TimestampTz);
            AddParameter(command, Base64Url.DecodeHash(prepared.Event.EventHash), NpgsqlDbType.Bytea);
            AddParameter(command, prepared.CanonicalEvent, NpgsqlDbType.Bytea);
            AddParameter(command, prepared.CanonicalReceipt, NpgsqlDbType.Bytea);
            AddParameter(command, prepared.Receipt.ObservedAt, NpgsqlDbType.TimestampTz);
        }
        else
        {
            command.CommandText = "SELECT * FROM vdo.vdo_append_event($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12);";
            AddParameter(command, prepared.IdempotencyKey, NpgsqlDbType.Text);
            AddParameter(command, prepared.RequestHash, NpgsqlDbType.Bytea);
            AddParameter(command, prepared.Operation, NpgsqlDbType.Text);
            AddParameter(command, prepared.Object.ObjectId, NpgsqlDbType.Uuid);
            AddParameter(command, prepared.Event.Sequence, NpgsqlDbType.Bigint);
            AddParameter(command, Base64Url.DecodeHash(prepared.Event.EventHash), NpgsqlDbType.Bytea);
            AddParameter(command, Base64Url.DecodeHash(prepared.Event.PreviousHash!), NpgsqlDbType.Bytea);
            AddParameter(command, Base64Url.DecodeHash(prepared.ExpectedPreviousHash!), NpgsqlDbType.Bytea);
            AddParameter(command, prepared.CanonicalEvent, NpgsqlDbType.Bytea);
            AddParameter(command, prepared.OwnerKeyId, NpgsqlDbType.Text);
            AddParameter(command, prepared.CanonicalReceipt, NpgsqlDbType.Bytea);
            AddParameter(command, prepared.Receipt.ObservedAt, NpgsqlDbType.TimestampTz);
        }

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new RegisterException(RegisterErrorCodes.Internal);
        }

        var result = new StoredWriteResult(
            reader.GetInt64(0),
            reader.GetInt64(1),
            reader.GetFieldValue<byte[]>(2),
            reader.GetString(3),
            reader.GetFieldValue<byte[]>(4),
            reader.GetBoolean(5));
        if (await reader.ReadAsync(cancellationToken))
        {
            throw new RegisterException(RegisterErrorCodes.Internal);
        }

        return result;
    }

    private async Task<CommitResult?> TryGetIdempotentResultAsync(
        string idempotencyKey,
        byte[] requestHash,
        VdoHistoryEvent historyEvent,
        CancellationToken cancellationToken)
    {
        try
        {
            return await ExecuteReadAsync(historyEvent.ObjectId, async connection =>
            {
                await using var command = connection.CreateCommand();
                ConfigureCommand(command);
                command.CommandText = "SELECT * FROM vdo.vdo_get_idempotent_result($1, $2);";
                AddParameter(command, idempotencyKey, NpgsqlDbType.Text);
                AddParameter(command, requestHash, NpgsqlDbType.Bytea);
                var stored = await ReadWriteResultAsync(command, cancellationToken);
                return (CommitResult?)ToCommitResult(historyEvent, stored);
            }, cancellationToken);
        }
        catch (RegisterException exception) when (exception.ErrorCode == RegisterErrorCodes.NotFound)
        {
            return null;
        }
    }

    private static async Task<StoredWriteResult> ReadWriteResultAsync(
        NpgsqlCommand command,
        CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new RegisterException(RegisterErrorCodes.Internal);
        }

        var result = new StoredWriteResult(
            reader.GetInt64(0),
            reader.GetInt64(1),
            reader.GetFieldValue<byte[]>(2),
            reader.GetString(3),
            reader.GetFieldValue<byte[]>(4),
            reader.GetBoolean(5));
        if (await reader.ReadAsync(cancellationToken))
        {
            throw new RegisterException(RegisterErrorCodes.Internal);
        }

        return result;
    }

    private static CommitResult ToCommitResult(VdoHistoryEvent expectedEvent, StoredWriteResult stored)
    {
        var expectedHash = Base64Url.DecodeHash(expectedEvent.EventHash);
        if (stored.Status != FinalityStatus.Final || stored.Sequence != expectedEvent.Sequence ||
            !CryptographicOperations.FixedTimeEquals(stored.EventHash, expectedHash))
        {
            throw new RegisterException(RegisterErrorCodes.Internal);
        }

        var receipt = VdoJson.DeserializeReceipt(stored.CanonicalReceipt);
        if (receipt.ObjectId != expectedEvent.ObjectId || receipt.EventHash != expectedEvent.EventHash ||
            receipt.Sequence != expectedEvent.Sequence || receipt.Status != FinalityStatus.Final)
        {
            throw new RegisterException(RegisterErrorCodes.Internal);
        }

        RequireCanonicalBytes(
            stored.CanonicalReceipt, VdoJson.SerializeReceipt(receipt), RegisterErrorCodes.Internal);
        return new CommitResult(FinalityStatus.Final, expectedEvent.EventHash, expectedEvent.Sequence, receipt);
    }

    private async Task<CommitResult?> TryResolveCommittedResultAsync(
        PreparedWrite prepared,
        CancellationToken cancellationToken)
    {
        try
        {
            return await TryGetIdempotentResultAsync(
                prepared.IdempotencyKey, prepared.RequestHash, prepared.Event, cancellationToken);
        }
        catch (RegisterException)
        {
            return null;
        }
    }

    private async Task<RegisterException> MapWriteExceptionAsync(
        PostgresException exception,
        Guid objectId,
        string? expectedPreviousHash,
        CancellationToken cancellationToken)
    {
        var code = exception.SqlState switch
        {
            "VDO01" => RegisterErrorCodes.InvalidEvent,
            "VDO02" or "23505" => RegisterErrorCodes.AlreadyExists,
            "VDO03" => RegisterErrorCodes.NotFound,
            "VDO04" => RegisterErrorCodes.Revoked,
            "VDO05" => RegisterErrorCodes.StaleHead,
            "VDO06" => RegisterErrorCodes.ConflictingTransfer,
            "VDO07" => RegisterErrorCodes.IdempotencyConflict,
            "VDO08" or "42501" => RegisterErrorCodes.PolicyDenied,
            "23502" or "23503" or "23514" or "23P01" => RegisterErrorCodes.InvalidEvent,
            "40001" or "40P01" or "57P01" or "57014" => RegisterErrorCodes.RegisterUnavailable,
            _ => RegisterErrorCodes.Internal,
        };

        if (code is RegisterErrorCodes.ConflictingTransfer or RegisterErrorCodes.StaleHead)
        {
            try
            {
                var current = await GetHead(objectId, cancellationToken);
                var head = new VdoHead(current.Sequence, current.EventHash, current.State, current.Owner);
                return Error(code, objectId, head, expectedPreviousHash);
            }
            catch (RegisterException)
            {
                // Preserve the stable write error if safe current-head details cannot be read.
            }
        }

        return Error(code, objectId);
    }

    private static bool IsRetryable(PostgresException exception) =>
        exception.SqlState is "40001" or "40P01";

    private static bool IsUncertainWriteFailure(PostgresException exception) =>
        exception.SqlState is "57P01" or "57014";

    private async Task AcquireWriteLockAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        ConfigureCommand(command);
        command.CommandText = "SELECT pg_catalog.pg_advisory_lock(514550482539857920);";
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task ReleaseWriteLockAsync(NpgsqlConnection connection)
    {
        if (connection.State != ConnectionState.Open)
        {
            return;
        }

        await using var command = connection.CreateCommand();
        ConfigureCommand(command);
        command.CommandText = "SELECT pg_catalog.pg_advisory_unlock(514550482539857920);";
        await command.ExecuteNonQueryAsync(CancellationToken.None);
    }

    private async Task<NpgsqlConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private void ConfigureCommand(NpgsqlCommand command)
    {
        command.CommandTimeout = _options.CommandTimeoutSeconds;
    }

    private static void AddParameter(NpgsqlCommand command, object value, NpgsqlDbType type)
    {
        command.Parameters.Add(new NpgsqlParameter { Value = value, NpgsqlDbType = type });
    }
}
