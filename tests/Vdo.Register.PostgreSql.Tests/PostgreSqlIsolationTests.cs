// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Data;
using NpgsqlTypes;
using Vdo.Core;
using Vdo.Register.Abstractions;
using Vdo.Register.Conformance;

namespace Vdo.Register.PostgreSql.Tests;

[Collection(PostgreSqlClusterFixture.CollectionName)]
[Trait("Adapter", "PostgreSql")]
public sealed class PostgreSqlIsolationTests(PostgreSqlClusterFixture cluster)
{
    [Fact]
    public async Task Writes_require_serializable_and_adapter_holds_advisory_lock_until_commit()
    {
        await using var database = await PostgreSqlTestDatabase.CreateAsync(cluster);
        var network = Guid.NewGuid().ToString("D");
        var fixture = new SyntheticRegisterFixture(
            new SyntheticSignatureProvider(), PostgreSqlAdapterTestData.Register(network));
        var accepted = fixture.Issue("pg-isolation-accepted");
        var hook = new IsolationObservationHook();
        var register = PostgreSqlAdapterTestData.CreateRegister(database, network, hook);
        _ = await register.Issue(accepted);
        Assert.Equal("serializable", hook.ObservedIsolation);
        Assert.True(hook.AdvisoryExclusiveLocks >= 1);

        var rejected = fixture.Issue("pg-isolation-read-committed");
        var receipt = PostgreSqlSyntheticProofs.CreateIssueReceipt(rejected, network);
        await using var connection = await database.OpenApplicationAsync();
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT * FROM vdo.vdo_issue($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12);";
        Add(command, rejected.IdempotencyKey, NpgsqlDbType.Text);
        Add(command, Base64Url.DecodeHash(RegisterRequestHash.Compute(rejected)), NpgsqlDbType.Bytea);
        Add(command, rejected.Object.ObjectId, NpgsqlDbType.Uuid);
        Add(command, HashBindings.ComputeObjectHash(rejected.Object), NpgsqlDbType.Bytea);
        Add(command, VdoJson.SerializeObject(rejected.Object), NpgsqlDbType.Bytea);
        Add(command, Guid.Parse(network), NpgsqlDbType.Uuid);
        Add(command, rejected.Object.Owner.KeyId, NpgsqlDbType.Text);
        Add(command, rejected.Object.CreatedAt, NpgsqlDbType.TimestampTz);
        Add(command, Base64Url.DecodeHash(rejected.Event.EventHash), NpgsqlDbType.Bytea);
        Add(command, VdoJson.SerializeEvent(rejected.Event), NpgsqlDbType.Bytea);
        Add(command, VdoJson.SerializeReceipt(receipt), NpgsqlDbType.Bytea);
        Add(command, receipt.ObservedAt, NpgsqlDbType.TimestampTz);
        var error = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());
        Assert.Equal("VDO01", error.SqlState);
        await transaction.RollbackAsync();
        Assert.Equal(1, await database.CountAsync("vdo_events"));
        Assert.Equal(1, await database.CountAsync("vdo_objects"));
    }

    private static void Add(NpgsqlCommand command, object value, NpgsqlDbType type) =>
        command.Parameters.Add(new NpgsqlParameter { Value = value, NpgsqlDbType = type });

    private sealed class IsolationObservationHook : IPostgreSqlWriteHook
    {
        public string? ObservedIsolation { get; private set; }
        public long AdvisoryExclusiveLocks { get; private set; }

        public async Task BeforeCommitAsync(
            string operation,
            int attempt,
            NpgsqlConnection connection,
            NpgsqlTransaction transaction,
            CancellationToken cancellationToken)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                SELECT current_setting('transaction_isolation'), count(*)
                FROM pg_catalog.pg_locks
                WHERE pid = pg_backend_pid()
                  AND locktype = 'advisory'
                  AND mode = 'ExclusiveLock'
                GROUP BY current_setting('transaction_isolation');
                """;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            Assert.True(await reader.ReadAsync(cancellationToken));
            ObservedIsolation = reader.GetString(0);
            AdvisoryExclusiveLocks = reader.GetInt64(1);
        }
    }
}
