// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Globalization;
using System.Security.Cryptography;
using Npgsql;
using NpgsqlTypes;
using Vdo.Core;
using Vdo.Register.Abstractions;

namespace Vdo.Register.PostgreSql;

public sealed partial class PostgreSqlRegister
{
    public Task<ObjectRecord> GetObject(Guid objectId, CancellationToken cancellationToken = default)
    {
        if (objectId == Guid.Empty)
        {
            throw new RegisterException(RegisterErrorCodes.NotFound);
        }

        return ExecuteReadAsync(objectId, async connection =>
        {
            var stored = await ReadStoredObjectAsync(connection, objectId, cancellationToken);
            if (stored is null)
            {
                throw new RegisterException(RegisterErrorCodes.NotFound);
            }

            return new ObjectRecord(stored.Value.Object, stored.Value.ObjectHash);
        }, cancellationToken);
    }

    public Task<HistoryPage> GetHistory(
        Guid objectId,
        long afterSequence,
        int limit,
        CancellationToken cancellationToken = default)
    {
        ValidatePage(afterSequence, limit);
        return ExecuteReadAsync(objectId, async connection =>
        {
            var stored = await LoadStateAsync(connection, objectId, cancellationToken);
            var events = stored.Events.Where(item => item.Sequence > afterSequence).Take(limit).ToArray();
            var next = events.Length > 0 && afterSequence + events.Length < stored.Head.Sequence
                ? (long?)events[^1].Sequence
                : null;
            return new HistoryPage(events, next);
        }, cancellationToken);
    }

    public Task<HeadRecord> GetHead(Guid objectId, CancellationToken cancellationToken = default)
    {
        return ExecuteReadAsync(objectId, async connection =>
        {
            var stored = await LoadStateAsync(connection, objectId, cancellationToken);
            var receipt = await ReadReceiptAsync(
                connection, objectId, stored.Head.EventHash, cancellationToken);
            return new HeadRecord(
                stored.Head.Sequence,
                stored.Head.EventHash,
                stored.Head.State,
                stored.Head.Owner,
                receipt.Status);
        }, cancellationToken);
    }

    public Task<VdoReceipt> GetReceipt(
        Guid objectId,
        string eventHash,
        CancellationToken cancellationToken = default)
    {
        return ExecuteReadAsync(objectId, async connection =>
        {
            _ = Base64Url.DecodeHash(eventHash, RegisterErrorCodes.InvalidEvent);
            return await ReadReceiptAsync(connection, objectId, eventHash, cancellationToken);
        }, cancellationToken);
    }

    public Task<ReplayPage> Replay(
        string? afterCursor,
        int limit,
        CancellationToken cancellationToken = default)
    {
        ValidatePage(-1, limit);
        var after = ParseCursor(afterCursor);
        return ExecuteReadAsync(Guid.Empty, async connection =>
        {
            var entries = new List<ReplayEntry>(limit);
            var lastPosition = after;
            await using (var command = connection.CreateCommand())
            {
                ConfigureCommand(command);
                command.CommandText = """
                    SELECT e.register_sequence, e.object_id, e.canonical_event, o.canonical_object
                    FROM vdo.vdo_events AS e
                    JOIN vdo.vdo_objects AS o ON o.object_id = e.object_id
                    WHERE o.register_network = $3 AND e.register_sequence > $1
                    ORDER BY e.register_sequence
                    LIMIT $2;
                    """;
                AddParameter(command, after, NpgsqlDbType.Bigint);
                AddParameter(command, limit, NpgsqlDbType.Integer);
                AddParameter(command, _networkId, NpgsqlDbType.Uuid);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    var position = reader.GetInt64(0);
                    lastPosition = position;
                    var objectId = reader.GetGuid(1);
                    var canonicalEvent = reader.GetFieldValue<byte[]>(2);
                    var canonicalObject = reader.GetFieldValue<byte[]>(3);
                    var value = DecodeObject(canonicalObject, null, objectId);
                    var historyEvent = DecodeEvent(canonicalEvent, objectId);
                    if (value.ObjectId != historyEvent.ObjectId)
                    {
                        throw new RegisterException(RegisterErrorCodes.InvalidEvent);
                    }

                    entries.Add(new ReplayEntry(
                        "p:" + position.ToString(CultureInfo.InvariantCulture), value, historyEvent));
                }
            }

            string? next = null;
            if (entries.Count == limit)
            {
                await using var more = connection.CreateCommand();
                ConfigureCommand(more);
                more.CommandText = """
                    SELECT EXISTS (
                        SELECT 1
                        FROM vdo.vdo_events AS e
                        JOIN vdo.vdo_objects AS o ON o.object_id = e.object_id
                        WHERE o.register_network = $2 AND e.register_sequence > $1);
                    """;
                AddParameter(more, lastPosition, NpgsqlDbType.Bigint);
                AddParameter(more, _networkId, NpgsqlDbType.Uuid);
                next = (bool)(await more.ExecuteScalarAsync(cancellationToken))!
                    ? entries[^1].Cursor
                    : null;
            }

            return new ReplayPage(entries, next);
        }, cancellationToken);
    }

    private async Task<T> ExecuteReadAsync<T>(
        Guid objectId,
        Func<NpgsqlConnection, Task<T>> action,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            return await action(connection);
        }
        catch (VdoFormatException exception)
        {
            throw MapFormat(exception, objectId);
        }
        catch (PostgresException exception)
        {
            throw MapReadPostgresException(exception, objectId);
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

    private async Task<(VdoObject Object, string ObjectHash)?> ReadStoredObjectAsync(
        NpgsqlConnection connection,
        Guid objectId,
        CancellationToken cancellationToken)
    {
        if (objectId == Guid.Empty)
        {
            throw new RegisterException(RegisterErrorCodes.NotFound);
        }

        await using var command = connection.CreateCommand();
        ConfigureCommand(command);
        command.CommandText = """
            SELECT canonical_object, object_hash
            FROM vdo.vdo_objects
            WHERE object_id = $1 AND register_network = $2;
            """;
        AddParameter(command, objectId, NpgsqlDbType.Uuid);
        AddParameter(command, _networkId, NpgsqlDbType.Uuid);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var canonical = reader.GetFieldValue<byte[]>(0);
        var objectHashBytes = reader.GetFieldValue<byte[]>(1);
        var value = DecodeObject(canonical, objectHashBytes, objectId);
        return (value, Base64Url.Encode(HashBindings.ComputeObjectHash(value)));
    }

    private async Task<StoredState> LoadStateAsync(
        NpgsqlConnection connection,
        Guid objectId,
        CancellationToken cancellationToken)
    {
        var stored = await ReadStoredObjectAsync(connection, objectId, cancellationToken);
        if (stored is null)
        {
            throw new RegisterException(RegisterErrorCodes.NotFound);
        }

        var events = new List<VdoHistoryEvent>();
        await using (var command = connection.CreateCommand())
        {
            ConfigureCommand(command);
            command.CommandText = """
                SELECT canonical_event
                FROM vdo.vdo_events
                WHERE object_id = $1
                ORDER BY sequence;
                """;
            AddParameter(command, objectId, NpgsqlDbType.Uuid);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                events.Add(DecodeEvent(reader.GetFieldValue<byte[]>(0), objectId));
                if (events.Count > VdoConstants.MaxHistoryLength)
                {
                    throw new RegisterException(RegisterErrorCodes.InvalidEvent);
                }
            }
        }

        var head = VdoHistory.Replay(stored.Value.Object, events);
        return new StoredState(stored.Value.Object, stored.Value.ObjectHash, events, head);
    }

    private async Task<VdoReceipt> ReadReceiptAsync(
        NpgsqlConnection connection,
        Guid objectId,
        string eventHash,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        ConfigureCommand(command);
        command.CommandText = """
            SELECT r.canonical_receipt
            FROM vdo.vdo_receipts AS r
            JOIN vdo.vdo_objects AS o ON o.object_id = r.object_id
            WHERE r.object_id = $1 AND r.event_hash = $2 AND o.register_network = $3;
            """;
        AddParameter(command, objectId, NpgsqlDbType.Uuid);
        AddParameter(command, Base64Url.DecodeHash(eventHash, RegisterErrorCodes.InvalidEvent), NpgsqlDbType.Bytea);
        AddParameter(command, _networkId, NpgsqlDbType.Uuid);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw Error(RegisterErrorCodes.NotFound, objectId);
        }

        var canonical = reader.GetFieldValue<byte[]>(0);
        var receipt = VdoJson.DeserializeReceipt(canonical);
        if (receipt.ObjectId != objectId || receipt.EventHash != eventHash ||
            receipt.Track != "postgresql" || receipt.Network != Network || receipt.ProtocolVersion != ProtocolVersion)
        {
            throw Error(RegisterErrorCodes.InvalidObject, objectId);
        }

        RequireCanonicalBytes(canonical, VdoJson.SerializeReceipt(receipt), RegisterErrorCodes.InvalidObject);
        return receipt;
    }

    private VdoObject DecodeObject(byte[] canonical, byte[]? expectedHash, Guid expectedObjectId)
    {
        var value = VdoJson.DeserializeObject(canonical);
        if (value.ObjectId != expectedObjectId)
        {
            throw Error(RegisterErrorCodes.InvalidObject, expectedObjectId);
        }

        RequireRegister(value.Register);
        VerifyObjectSignature(value);
        var actualHash = HashBindings.ComputeObjectHash(value);
        if (expectedHash is not null && !CryptographicOperations.FixedTimeEquals(expectedHash, actualHash))
        {
            throw Error(RegisterErrorCodes.InvalidObject, expectedObjectId);
        }

        RequireCanonicalBytes(canonical, VdoJson.SerializeObject(value), RegisterErrorCodes.InvalidObject);
        return value;
    }

    private VdoHistoryEvent DecodeEvent(byte[] canonical, Guid expectedObjectId)
    {
        var value = VdoJson.DeserializeEvent(canonical);
        if (value.ObjectId != expectedObjectId)
        {
            throw Error(RegisterErrorCodes.InvalidEvent, expectedObjectId);
        }

        VerifyEventSignature(value);
        RequireCanonicalBytes(canonical, VdoJson.SerializeEvent(value), RegisterErrorCodes.InvalidEvent);
        return value;
    }

    private static long ParseCursor(string? afterCursor)
    {
        if (afterCursor is null)
        {
            return 0;
        }

        if (!afterCursor.StartsWith("p:", StringComparison.Ordinal) ||
            !long.TryParse(afterCursor.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out var cursor) ||
            cursor < 1 || cursor > VdoConstants.MaxSafeInteger ||
            afterCursor != "p:" + cursor.ToString(CultureInfo.InvariantCulture))
        {
            throw new RegisterException(RegisterErrorCodes.InvalidEvent);
        }

        return cursor;
    }
}
