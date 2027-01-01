// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using NpgsqlTypes;
using Vdo.Core;
using Vdo.Register.Abstractions;
using Vdo.Register.Conformance;

namespace Vdo.Register.PostgreSql.Tests;

[Collection(PostgreSqlClusterFixture.CollectionName)]
[Trait("Adapter", "PostgreSql")]
public sealed class PostgreSqlRecoveryTests(PostgreSqlClusterFixture cluster)
{
    [Fact]
    public async Task Killed_connection_mid_transaction_rolls_back_and_exact_retry_commits_once()
    {
        await using var database = await PostgreSqlTestDatabase.CreateAsync(cluster);
        var network = Guid.NewGuid().ToString("D");
        var ordinary = PostgreSqlAdapterTestData.CreateRegister(database, network);
        var fixture = new SyntheticRegisterFixture(
            new SyntheticSignatureProvider(), PostgreSqlAdapterTestData.Register(network));
        var issue = fixture.Issue("pg-kill-base");
        _ = await ordinary.Issue(issue);
        var head = await ordinary.GetHead(issue.Object.ObjectId);
        var transfer = SyntheticRegisterFixture.Transfer(
            issue.Object,
            head,
            SyntheticSignatureProvider.CreateKey("pg-kill-recipient"),
            "pg-kill-transfer");
        var hook = new KillBeforeCommitHook(database);
        var interrupted = PostgreSqlAdapterTestData.CreateRegister(database, network, hook);

        var error = await Assert.ThrowsAsync<RegisterException>(() => interrupted.Transfer(transfer));
        Assert.Equal(RegisterErrorCodes.RegisterUnavailable, error.ErrorCode);
        Assert.Equal(1, hook.InjectionCount);
        Assert.Equal(1, await database.CountAsync("vdo_events"));
        Assert.Equal(1, await database.CountAsync("vdo_idempotency"));
        Assert.Equal(1, await database.CountAsync("vdo_receipts"));

        var committed = await ordinary.Transfer(transfer);
        var repeated = await ordinary.Transfer(transfer);
        Assert.Equal(committed, repeated);
        Assert.Equal(FinalityStatus.Final, committed.Status);
        Assert.Equal(2, await database.CountAsync("vdo_events"));
        Assert.Equal(2, await database.CountAsync("vdo_idempotency"));
        Assert.Equal(2, await database.CountAsync("vdo_receipts"));
    }

    [Fact]
    public async Task Statement_timeout_has_no_partial_event_and_exact_retry_is_idempotent()
    {
        await using var database = await PostgreSqlTestDatabase.CreateAsync(cluster);
        var network = Guid.NewGuid().ToString("D");
        var fixture = new SyntheticRegisterFixture(
            new SyntheticSignatureProvider(), PostgreSqlAdapterTestData.Register(network));
        var issue = fixture.Issue("pg-statement-timeout");
        var hook = new StatementTimeoutHook();
        var interrupted = PostgreSqlAdapterTestData.CreateRegister(database, network, hook);

        var error = await Assert.ThrowsAsync<RegisterException>(() => interrupted.Issue(issue));
        Assert.Equal(RegisterErrorCodes.RegisterUnavailable, error.ErrorCode);
        Assert.Equal(1, hook.InjectionCount);
        Assert.Equal(0, await database.CountAsync("vdo_events"));
        Assert.Equal(0, await database.CountAsync("vdo_objects"));
        Assert.Equal(0, await database.CountAsync("vdo_idempotency"));
        Assert.Equal(0, await database.CountAsync("vdo_receipts"));

        var ordinary = PostgreSqlAdapterTestData.CreateRegister(database, network);
        var committed = await ordinary.Issue(issue);
        var repeated = await ordinary.Issue(issue);
        Assert.Equal(committed, repeated);
        Assert.Equal(1, await database.CountAsync("vdo_events"));
        Assert.Equal(1, await database.CountAsync("vdo_idempotency"));
    }

    [Fact]
    public async Task Restart_preserves_acknowledged_events_and_unacknowledged_event_is_absent_before_retry()
    {
        await using var database = await PostgreSqlTestDatabase.CreateAsync(cluster);
        var network = Guid.NewGuid().ToString("D");
        var ordinary = PostgreSqlAdapterTestData.CreateRegister(database, network);
        var fixture = new SyntheticRegisterFixture(
            new SyntheticSignatureProvider(), PostgreSqlAdapterTestData.Register(network));
        var issue = fixture.Issue("pg-restart-evidence-issue");
        var acknowledgedIssue = await ordinary.Issue(issue);
        var issueHead = await ordinary.GetHead(issue.Object.ObjectId);
        var firstTransfer = SyntheticRegisterFixture.Transfer(
            issue.Object,
            issueHead,
            SyntheticSignatureProvider.CreateKey("pg-restart-evidence-b"),
            "pg-restart-evidence-transfer-1");
        var afterCommit = PostgreSqlAdapterTestData.CreateRegister(
            database, network, new OneTimeoutAfterCommitHook("transfer"));
        var acknowledgedTransfer = await afterCommit.Transfer(firstTransfer);
        Assert.Equal(FinalityStatus.Final, acknowledgedTransfer.Status);
        var firstHead = await ordinary.GetHead(issue.Object.ObjectId);
        var interruptedTransfer = SyntheticRegisterFixture.Transfer(
            issue.Object,
            firstHead,
            SyntheticSignatureProvider.CreateKey("pg-restart-evidence-c"),
            "pg-restart-evidence-transfer-2");
        var interrupted = PostgreSqlAdapterTestData.CreateRegister(
            database, network, new KillBeforeCommitHook(database));
        var error = await Assert.ThrowsAsync<RegisterException>(
            () => interrupted.Transfer(interruptedTransfer));
        Assert.Equal(RegisterErrorCodes.RegisterUnavailable, error.ErrorCode);
        Assert.Equal(2, await database.CountAsync("vdo_events"));
        Assert.Equal(RegisterErrorCodes.NotFound, (await Assert.ThrowsAsync<RegisterException>(
            () => ordinary.GetReceipt(issue.Object.ObjectId, interruptedTransfer.Event.EventHash))).ErrorCode);

        await cluster.RestartAsync();
        var restarted = PostgreSqlAdapterTestData.CreateRegister(database, network);
        var history = await restarted.GetHistory(issue.Object.ObjectId, -1, 10);
        Assert.Equal([acknowledgedIssue.EventHash, acknowledgedTransfer.EventHash],
            history.Events.Select(item => item.EventHash).ToArray());
        Assert.Equal(FinalityStatus.Final, (await restarted.GetHead(issue.Object.ObjectId)).ReceiptStatus);
        Assert.Equal(acknowledgedIssue, await restarted.Issue(issue));
        Assert.Equal(acknowledgedTransfer, await restarted.Transfer(firstTransfer));
        Assert.Equal(2, await database.CountAsync("vdo_events"));

        var retried = await restarted.Transfer(interruptedTransfer);
        Assert.Equal(FinalityStatus.Final, retried.Status);
        Assert.Equal(retried, await restarted.Transfer(interruptedTransfer));
        Assert.Equal(3, await database.CountAsync("vdo_events"));
        Assert.Equal(3, (await restarted.GetHistory(issue.Object.ObjectId, -1, 10)).Events.Count);
    }

    [Fact]
    public async Task Migration_reapply_is_noop_and_first_schema_upgrades_with_valid_data_intact()
    {
        var scratch = CreateScratchDirectory("migration");
        try
        {
            var firstDirectory = Path.Combine(scratch, "first");
            Directory.CreateDirectory(firstDirectory);
            File.Copy(
                Path.Combine(PostgreSqlTestDatabase.MigrationDirectory, "001_schema.sql"),
                Path.Combine(firstDirectory, "001_schema.sql"));
            await using var database = await PostgreSqlTestDatabase.CreateEmptyAsync(cluster);
            await database.ApplyMigrationsAsync(firstDirectory);
            var network = Guid.NewGuid().ToString("D");
            var fixture = new SyntheticRegisterFixture(
                new SyntheticSignatureProvider(), PostgreSqlAdapterTestData.Register(network));
            var issue = fixture.Issue("pg-migration-first-schema");
            await InsertFirstSchemaIssueAsync(database, issue, network);
            var beforeUpgrade = await ReadDataSnapshotAsync(database);

            await database.ApplyMigrationsAsync(PostgreSqlTestDatabase.MigrationDirectory);
            await database.GrantApplicationAccessAsync();
            Assert.Equal(beforeUpgrade, await ReadDataSnapshotAsync(database));
            var register = PostgreSqlAdapterTestData.CreateRegister(database, network);
            var originalReceipt = PostgreSqlSyntheticProofs.CreateIssueReceipt(issue, network);
            var repeated = await register.Issue(issue);
            Assert.Equal(issue.Event.EventHash, repeated.EventHash);
            Assert.Equal(originalReceipt, repeated.Receipt);
            Assert.Single((await register.GetHistory(issue.Object.ObjectId, -1, 10)).Events);
            Assert.Equal(1, await database.CountAsync("vdo_events"));

            var beforeReapply = Path.Combine(scratch, "before.sql");
            var afterReapply = Path.Combine(scratch, "after.sql");
            await cluster.RunDatabaseBinaryAsync(
                "pg_dump", database.DatabaseName, ["--schema-only", "--file", beforeReapply]);
            var ledgerBefore = await ReadMigrationLedgerAsync(database);
            await database.ApplyMigrationsAsync(PostgreSqlTestDatabase.MigrationDirectory);
            await cluster.RunDatabaseBinaryAsync(
                "pg_dump", database.DatabaseName, ["--schema-only", "--file", afterReapply]);
            Assert.Equal(
                await ReadNormalizedSchemaDumpAsync(beforeReapply),
                await ReadNormalizedSchemaDumpAsync(afterReapply));
            Assert.Equal(ledgerBefore, await ReadMigrationLedgerAsync(database));
            Assert.Equal(beforeUpgrade, await ReadDataSnapshotAsync(database));
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    [Fact]
    public async Task Logical_backup_restored_to_fresh_database_exports_byte_identical_proof()
    {
        var scratch = CreateScratchDirectory("restore");
        var backup = Path.Combine(scratch, "vdo.backup");
        try
        {
            await using var source = await PostgreSqlTestDatabase.CreateAsync(cluster);
            var network = Guid.NewGuid().ToString("D");
            var sourceRegister = PostgreSqlAdapterTestData.CreateRegister(source, network);
            var fixture = new SyntheticRegisterFixture(
                new SyntheticSignatureProvider(), PostgreSqlAdapterTestData.Register(network));
            var issue = fixture.Issue("pg-backup-issue");
            _ = await sourceRegister.Issue(issue);
            var head = await sourceRegister.GetHead(issue.Object.ObjectId);
            var transfer = SyntheticRegisterFixture.Transfer(
                issue.Object,
                head,
                SyntheticSignatureProvider.CreateKey("pg-backup-recipient"),
                "pg-backup-transfer");
            var original = await sourceRegister.Transfer(transfer);
            var expectedProof = await PostgreSqlSyntheticProofs.ExportDeterministicProofAsync(
                sourceRegister, issue.Object.ObjectId);
            await source.BackupAsync(backup);
            Assert.True(new FileInfo(backup).Length > 0);

            await using var restored = await PostgreSqlTestDatabase.RestoreAsync(cluster, backup);
            var restoredRegister = PostgreSqlAdapterTestData.CreateRegister(restored, network);
            var actualProof = await PostgreSqlSyntheticProofs.ExportDeterministicProofAsync(
                restoredRegister, issue.Object.ObjectId);
            Assert.Equal(expectedProof, actualProof);
            Assert.Equal(original, await restoredRegister.Transfer(transfer));
            Assert.Equal(2, await restored.CountAsync("vdo_events"));
            Assert.Equal(2, await restored.CountAsync("vdo_idempotency"));
            Assert.Equal(2, await restored.CountAsync("vdo_receipts"));
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    private static async Task InsertFirstSchemaIssueAsync(
        PostgreSqlTestDatabase database,
        IssueCommand issue,
        string network)
    {
        var receipt = PostgreSqlSyntheticProofs.CreateIssueReceipt(issue, network);
        await using var connection = await database.OpenSuperuserAsync();
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        await ExecuteAsync(
            """
            INSERT INTO vdo.vdo_objects (
                object_id, object_hash, canonical_object, register_network,
                head_sequence, head_event_hash, owner_key_id, state, created_at)
            VALUES ($1, $2, $3, $4, 0, $5, $6, 'active', $7);
            """,
            (issue.Object.ObjectId, NpgsqlDbType.Uuid),
            (HashBindings.ComputeObjectHash(issue.Object), NpgsqlDbType.Bytea),
            (VdoJson.SerializeObject(issue.Object), NpgsqlDbType.Bytea),
            (Guid.Parse(network), NpgsqlDbType.Uuid),
            (Base64Url.DecodeHash(issue.Event.EventHash), NpgsqlDbType.Bytea),
            (issue.Object.Owner.KeyId, NpgsqlDbType.Text),
            (issue.Object.CreatedAt, NpgsqlDbType.TimestampTz));
        await ExecuteAsync(
            """
            INSERT INTO vdo.vdo_events (
                register_sequence, object_id, sequence, event_hash,
                previous_hash, operation, canonical_event)
            VALUES (1, $1, 0, $2, NULL, 'issue', $3);
            """,
            (issue.Object.ObjectId, NpgsqlDbType.Uuid),
            (Base64Url.DecodeHash(issue.Event.EventHash), NpgsqlDbType.Bytea),
            (VdoJson.SerializeEvent(issue.Event), NpgsqlDbType.Bytea));
        await ExecuteAsync(
            """
            INSERT INTO vdo.vdo_idempotency (
                idempotency_key, request_hash, operation, object_id, result_event_hash)
            VALUES ($1, $2, 'issue', $3, $4);
            """,
            (issue.IdempotencyKey, NpgsqlDbType.Text),
            (Base64Url.DecodeHash(RegisterRequestHash.Compute(issue)), NpgsqlDbType.Bytea),
            (issue.Object.ObjectId, NpgsqlDbType.Uuid),
            (Base64Url.DecodeHash(issue.Event.EventHash), NpgsqlDbType.Bytea));
        await ExecuteAsync(
            """
            INSERT INTO vdo.vdo_receipts (
                object_id, event_hash, status, canonical_receipt, observed_at)
            VALUES ($1, $2, 'final', $3, $4);
            """,
            (issue.Object.ObjectId, NpgsqlDbType.Uuid),
            (Base64Url.DecodeHash(issue.Event.EventHash), NpgsqlDbType.Bytea),
            (VdoJson.SerializeReceipt(receipt), NpgsqlDbType.Bytea),
            (receipt.ObservedAt, NpgsqlDbType.TimestampTz));
        await ExecuteAsync("UPDATE vdo.vdo_replay_state SET next_register_sequence = 2 WHERE singleton;");
        await transaction.CommitAsync();

        async Task ExecuteAsync(string sql, params (object Value, NpgsqlDbType Type)[] parameters)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            foreach (var parameter in parameters)
            {
                Add(command, parameter.Value, parameter.Type);
            }
            await command.ExecuteNonQueryAsync();
        }
    }

    private static async Task<string> ReadDataSnapshotAsync(PostgreSqlTestDatabase database)
    {
        await using var connection = await database.OpenSuperuserAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT row_text FROM (
                SELECT 'object:' || o::text AS row_text FROM vdo.vdo_objects AS o
                UNION ALL SELECT 'event:' || e::text FROM vdo.vdo_events AS e
                UNION ALL SELECT 'idempotency:' || i::text FROM vdo.vdo_idempotency AS i
                UNION ALL SELECT 'receipt:' || r::text FROM vdo.vdo_receipts AS r
                UNION ALL SELECT 'replay:' || s::text FROM vdo.vdo_replay_state AS s
            ) AS rows
            ORDER BY row_text;
            """;
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }
        return string.Join("\n", rows);
    }

    private static async Task<string> ReadNormalizedSchemaDumpAsync(string path)
    {
        var lines = await File.ReadAllLinesAsync(path);
        for (var index = 0; index < lines.Length; index++)
        {
            if (lines[index].StartsWith("\\restrict ", StringComparison.Ordinal))
            {
                lines[index] = "\\restrict <random-token>";
            }
            else if (lines[index].StartsWith("\\unrestrict ", StringComparison.Ordinal))
            {
                lines[index] = "\\unrestrict <random-token>";
            }
        }
        return string.Join("\n", lines);
    }

    private static async Task<IReadOnlyList<string>> ReadMigrationLedgerAsync(PostgreSqlTestDatabase database)
    {
        await using var connection = await database.OpenSuperuserAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT version || ':' || checksum || ':' || applied_at::text
            FROM public.schema_migrations
            ORDER BY version;
            """;
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }
        return rows;
    }

    private static string CreateScratchDirectory(string purpose)
    {
        var root = Environment.GetEnvironmentVariable("VERIK_TEST_SCRATCH") ?? Path.GetTempPath();
        var path = Path.Combine(root, $"vdo-postgresql-{purpose}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void Add(NpgsqlCommand command, object value, NpgsqlDbType type) =>
        command.Parameters.Add(new NpgsqlParameter { Value = value, NpgsqlDbType = type });

    private sealed class KillBeforeCommitHook(PostgreSqlTestDatabase database) : IPostgreSqlWriteHook
    {
        private int _injectionCount;
        public int InjectionCount => _injectionCount;

        public async Task BeforeCommitAsync(
            string operation,
            int attempt,
            NpgsqlConnection connection,
            NpgsqlTransaction transaction,
            CancellationToken cancellationToken)
        {
            if (operation != "transfer" || Interlocked.CompareExchange(ref _injectionCount, 1, 0) != 0)
            {
                return;
            }
            int backendId;
            await using (var backend = connection.CreateCommand())
            {
                backend.Transaction = transaction;
                backend.CommandText = "SELECT pg_backend_pid();";
                backendId = (int)(await backend.ExecuteScalarAsync(cancellationToken))!;
            }
            await using var administrator = await database.OpenSuperuserAsync();
            await using var terminate = administrator.CreateCommand();
            terminate.CommandText = "SELECT pg_terminate_backend($1);";
            terminate.Parameters.Add(new NpgsqlParameter { Value = backendId, NpgsqlDbType = NpgsqlDbType.Integer });
            Assert.True((bool)(await terminate.ExecuteScalarAsync(cancellationToken))!);
        }
    }

    private sealed class StatementTimeoutHook : IPostgreSqlWriteHook
    {
        private int _injectionCount;
        public int InjectionCount => _injectionCount;

        public async Task BeforeExecuteAsync(
            string operation,
            int attempt,
            NpgsqlConnection connection,
            NpgsqlTransaction transaction,
            CancellationToken cancellationToken)
        {
            if (operation != "issue" || Interlocked.CompareExchange(ref _injectionCount, 1, 0) != 0)
            {
                return;
            }
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SET LOCAL statement_timeout = 50; SELECT pg_sleep(0.5);";
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private sealed class OneTimeoutAfterCommitHook(string operationToInterrupt) : IPostgreSqlWriteHook
    {
        private int _injected;

        public Task AfterCommitAsync(string operation, int attempt, CancellationToken cancellationToken)
        {
            if (operation == operationToInterrupt && Interlocked.CompareExchange(ref _injected, 1, 0) == 0)
            {
                throw new TimeoutException("Synthetic client timeout after commit.");
            }
            return Task.CompletedTask;
        }
    }
}
