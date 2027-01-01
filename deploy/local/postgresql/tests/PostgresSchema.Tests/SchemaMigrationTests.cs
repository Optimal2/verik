// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

namespace PostgresSchema.Tests;

[Collection(PostgresClusterFixture.CollectionName)]
public sealed class SchemaMigrationTests(PostgresClusterFixture cluster)
{
    [Fact]
    public async Task Empty_database_migration_creates_schema_roles_constraints_indexes_and_triggers()
    {
        await using PostgresTestDatabase database = await PostgresTestDatabase.CreateAsync(cluster);
        await using NpgsqlConnection connection = await database.OpenSuperuserAsync();

        var tables = await StringsAsync(connection, """
            SELECT table_name FROM information_schema.tables
            WHERE table_schema = 'vdo' AND table_type = 'BASE TABLE';
            """);
        Assert.Equal(
            ["vdo_anchor_batch_events", "vdo_anchor_batches", "vdo_anchor_receipts", "vdo_anchor_state",
                "vdo_events", "vdo_idempotency", "vdo_objects", "vdo_receipts", "vdo_replay_state"],
            tables.Order(StringComparer.Ordinal));

        var roles = await StringsAsync(connection, """
            SELECT rolname FROM pg_catalog.pg_roles
            WHERE rolname IN ('vdo_owner', 'vdo_app') ORDER BY rolname;
            """);
        Assert.Equal(["vdo_app", "vdo_owner"], roles);

        var indexes = await StringsAsync(connection, """
            SELECT indexname FROM pg_catalog.pg_indexes
            WHERE schemaname = 'vdo';
            """);
        Assert.Contains("vdo_events_object_sequence_idx", indexes);
        Assert.Contains("vdo_events_event_hash_idx", indexes);
        Assert.Contains("vdo_events_register_sequence_idx", indexes);
        Assert.Contains("vdo_idempotency_key_idx", indexes);
        Assert.Contains("vdo_objects_object_hash_key", indexes);
        Assert.Contains("vdo_objects_network_object_unique", indexes);
        Assert.Contains("vdo_anchor_batches_state_idx", indexes);
        Assert.Contains("vdo_anchor_batch_events_sequence_unique", indexes);

        var triggers = await StringsAsync(connection, """
            SELECT tgname FROM pg_catalog.pg_trigger
            WHERE tgrelid IN ('vdo.vdo_events'::regclass, 'vdo.vdo_objects'::regclass,
                              'vdo.vdo_anchor_batches'::regclass, 'vdo.vdo_anchor_batch_events'::regclass)
              AND NOT tgisinternal;
            """);
        Assert.Contains("vdo_events_append_only", triggers);
        Assert.Contains("vdo_events_no_truncate", triggers);
        Assert.Contains("vdo_events_chain_before_insert", triggers);
        Assert.Contains("vdo_events_head_at_commit", triggers);
        Assert.Contains("vdo_objects_head_update", triggers);
        Assert.Contains("vdo_anchor_batches_update_guard", triggers);
        Assert.Contains("vdo_anchor_batch_events_append_only", triggers);

        await using NpgsqlCommand foreignKeys = connection.CreateCommand();
        foreignKeys.CommandText = """
            SELECT count(*) FROM information_schema.table_constraints
            WHERE table_schema = 'vdo' AND constraint_type = 'FOREIGN KEY';
            """;
        Assert.Equal(11L, await foreignKeys.ExecuteScalarAsync());

        await using NpgsqlCommand deferrable = connection.CreateCommand();
        deferrable.CommandText = """
            SELECT condeferrable AND condeferred FROM pg_catalog.pg_constraint
            WHERE conname = 'vdo_events_previous_fk';
            """;
        Assert.True((bool)(await deferrable.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Second_migration_run_is_a_ledger_no_op()
    {
        await using PostgresTestDatabase database = await PostgresTestDatabase.CreateAsync(cluster);
        string before = await MigrationLedgerAsync(database);
        await database.ApplyMigrationsAsync();
        string after = await MigrationLedgerAsync(database);
        Assert.Equal(before, after);
        Assert.Equal(0, await RegisterTestData.CountAsync(database, "vdo_events"));
    }

    [Fact]
    public async Task Changed_already_applied_migration_is_refused()
    {
        await using PostgresTestDatabase database = await PostgresTestDatabase.CreateAsync(cluster);
        string copiedMigrations = cluster.CreateScratchDirectory("tampered-migrations");
        foreach (string source in Directory.GetFiles(PostgresTestDatabase.MigrationDirectory, "*.sql"))
        {
            File.Copy(source, Path.Combine(copiedMigrations, Path.GetFileName(source)));
        }

        await database.ApplyMigrationsAsync(copiedMigrations);
        string before = await MigrationLedgerAsync(database);
        await File.AppendAllTextAsync(
            Path.Combine(copiedMigrations, "001_schema.sql"),
            "\n-- Synthetic tampering must be detected.\n");

        InvalidDataException exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => database.ApplyMigrationsAsync(copiedMigrations));
        Assert.Contains("has changed", exception.Message, StringComparison.Ordinal);
        Assert.Equal(before, await MigrationLedgerAsync(database));
    }

    private static async Task<string> MigrationLedgerAsync(PostgresTestDatabase database)
    {
        await using NpgsqlConnection connection = await database.OpenSuperuserAsync();
        await using NpgsqlCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT string_agg(version || ':' || checksum || ':' || applied_at::text, ',' ORDER BY version)
            FROM public.schema_migrations;
            """;
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<List<string>> StringsAsync(NpgsqlConnection connection, string sql)
    {
        await using NpgsqlCommand command = connection.CreateCommand();
        command.CommandText = sql;
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync();
        var values = new List<string>();
        while (await reader.ReadAsync())
        {
            values.Add(reader.GetString(0));
        }
        return values;
    }
}
