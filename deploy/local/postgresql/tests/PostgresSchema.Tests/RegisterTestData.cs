// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Security.Cryptography;
using System.Text;

namespace PostgresSchema.Tests;

public sealed record IssueCommand(
    string IdempotencyKey,
    byte[] RequestHash,
    Guid ObjectId,
    byte[] ObjectHash,
    byte[] CanonicalObject,
    Guid RegisterNetwork,
    string OwnerKeyId,
    DateTimeOffset CreatedAt,
    byte[] EventHash,
    byte[] CanonicalEvent,
    byte[] CanonicalReceipt,
    DateTimeOffset ObservedAt);

public sealed record AppendCommand(
    string IdempotencyKey,
    byte[] RequestHash,
    string Operation,
    Guid ObjectId,
    long Sequence,
    byte[] EventHash,
    byte[] PreviousHash,
    byte[] ExpectedPreviousHash,
    byte[] CanonicalEvent,
    string OwnerKeyId,
    byte[] CanonicalReceipt,
    DateTimeOffset ObservedAt);

public sealed record AppendResult(
    long RegisterSequence,
    long Sequence,
    byte[] EventHash,
    string Status,
    byte[] CanonicalReceipt,
    bool Replayed);

public static class RegisterTestData
{
    private static readonly DateTimeOffset SyntheticTime = new(2026, 12, 8, 10, 15, 30, TimeSpan.Zero);

    public static IssueCommand CreateIssue(string label)
    {
        return new IssueCommand(
            $"issue:{label}",
            Hash($"request:{label}"),
            Guid.NewGuid(),
            Hash($"object:{label}"),
            Bytes($"synthetic canonical object: {label}"),
            Guid.NewGuid(),
            $"vdo-key:synthetic-owner-{label}",
            SyntheticTime,
            Hash($"event:{label}"),
            Bytes($"synthetic canonical issue event: {label}"),
            Bytes($"synthetic canonical receipt: {label}"),
            SyntheticTime.AddMilliseconds(1));
    }

    public static AppendCommand CreateAppend(
        Guid objectId,
        string operation,
        long sequence,
        byte[] previousHash,
        string label,
        byte[]? expectedPreviousHash = null)
    {
        return new AppendCommand(
            $"{operation}:{label}",
            Hash($"request:{label}"),
            operation,
            objectId,
            sequence,
            Hash($"event:{label}"),
            previousHash,
            expectedPreviousHash ?? previousHash,
            Bytes($"synthetic canonical {operation} event: {label}"),
            $"vdo-key:synthetic-owner-{label}",
            Bytes($"synthetic canonical receipt: {label}"),
            SyntheticTime.AddMilliseconds(sequence + 1));
    }

    public static async Task<AppendResult> IssueCommittedAsync(PostgresTestDatabase database, IssueCommand command)
    {
        await using NpgsqlConnection connection = await database.OpenApplicationAsync();
        await using NpgsqlTransaction transaction = await PostgresTestDatabase.BeginSerializableAsync(connection);
        AppendResult result = await IssueAsync(connection, transaction, command);
        await transaction.CommitAsync();
        return result;
    }

    public static async Task<AppendResult> AppendCommittedAsync(PostgresTestDatabase database, AppendCommand command)
    {
        await using NpgsqlConnection connection = await database.OpenApplicationAsync();
        await using NpgsqlTransaction transaction = await PostgresTestDatabase.BeginSerializableAsync(connection);
        AppendResult result = await AppendAsync(connection, transaction, command);
        await transaction.CommitAsync();
        return result;
    }

    public static async Task<AppendResult> IssueAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IssueCommand command)
    {
        await using NpgsqlCommand sql = connection.CreateCommand();
        sql.Transaction = transaction;
        sql.CommandText = "SELECT * FROM vdo.vdo_issue($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12);";
        Add(sql, command.IdempotencyKey, NpgsqlDbType.Text);
        Add(sql, command.RequestHash, NpgsqlDbType.Bytea);
        Add(sql, command.ObjectId, NpgsqlDbType.Uuid);
        Add(sql, command.ObjectHash, NpgsqlDbType.Bytea);
        Add(sql, command.CanonicalObject, NpgsqlDbType.Bytea);
        Add(sql, command.RegisterNetwork, NpgsqlDbType.Uuid);
        Add(sql, command.OwnerKeyId, NpgsqlDbType.Text);
        Add(sql, command.CreatedAt, NpgsqlDbType.TimestampTz);
        Add(sql, command.EventHash, NpgsqlDbType.Bytea);
        Add(sql, command.CanonicalEvent, NpgsqlDbType.Bytea);
        Add(sql, command.CanonicalReceipt, NpgsqlDbType.Bytea);
        Add(sql, command.ObservedAt, NpgsqlDbType.TimestampTz);
        return await ReadResultAsync(sql);
    }

    public static async Task<AppendResult> AppendAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        AppendCommand command)
    {
        await using NpgsqlCommand sql = connection.CreateCommand();
        sql.Transaction = transaction;
        sql.CommandText = "SELECT * FROM vdo.vdo_append_event($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12);";
        Add(sql, command.IdempotencyKey, NpgsqlDbType.Text);
        Add(sql, command.RequestHash, NpgsqlDbType.Bytea);
        Add(sql, command.Operation, NpgsqlDbType.Text);
        Add(sql, command.ObjectId, NpgsqlDbType.Uuid);
        Add(sql, command.Sequence, NpgsqlDbType.Bigint);
        Add(sql, command.EventHash, NpgsqlDbType.Bytea);
        Add(sql, command.PreviousHash, NpgsqlDbType.Bytea);
        Add(sql, command.ExpectedPreviousHash, NpgsqlDbType.Bytea);
        Add(sql, command.CanonicalEvent, NpgsqlDbType.Bytea);
        Add(sql, command.OwnerKeyId, NpgsqlDbType.Text);
        Add(sql, command.CanonicalReceipt, NpgsqlDbType.Bytea);
        Add(sql, command.ObservedAt, NpgsqlDbType.TimestampTz);
        return await ReadResultAsync(sql);
    }

    public static async Task<long> CountAsync(PostgresTestDatabase database, string tableName)
    {
        if (tableName is not ("vdo_events" or "vdo_objects" or "vdo_idempotency" or "vdo_receipts"))
        {
            throw new ArgumentOutOfRangeException(nameof(tableName));
        }
        await using NpgsqlConnection connection = await database.OpenSuperuserAsync();
        await using NpgsqlCommand command = connection.CreateCommand();
        command.CommandText = $"SELECT count(*) FROM vdo.{tableName};";
        return (long)(await command.ExecuteScalarAsync())!;
    }

    public static byte[] Hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes($"vdo synthetic test\0{value}"));
    private static byte[] Bytes(string value) => Encoding.UTF8.GetBytes(value);

    private static void Add(NpgsqlCommand command, object value, NpgsqlDbType type)
    {
        command.Parameters.Add(new NpgsqlParameter { Value = value, NpgsqlDbType = type });
    }

    private static async Task<AppendResult> ReadResultAsync(NpgsqlCommand command)
    {
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync(), "The append function returned no result row.");
        var result = new AppendResult(
            reader.GetInt64(0),
            reader.GetInt64(1),
            reader.GetFieldValue<byte[]>(2),
            reader.GetString(3),
            reader.GetFieldValue<byte[]>(4),
            reader.GetBoolean(5));
        Assert.False(await reader.ReadAsync(), "The append function returned more than one result row.");
        return result;
    }
}
