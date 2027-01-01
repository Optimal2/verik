// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

namespace PostgresSchema.Tests;

[Collection(PostgresClusterFixture.CollectionName)]
public sealed class AppendOnlyTests(PostgresClusterFixture cluster)
{
    [Fact]
    public async Task Application_role_cannot_update_delete_or_truncate_events_and_bytes_stay_unchanged()
    {
        await using PostgresTestDatabase database = await PostgresTestDatabase.CreateAsync(cluster);
        IssueCommand issue = RegisterTestData.CreateIssue("application-append-only");
        await RegisterTestData.IssueCommittedAsync(database, issue);

        await AssertPermissionDeniedAsync(database, "UPDATE vdo.vdo_events SET canonical_event = decode('00', 'hex');");
        await AssertPermissionDeniedAsync(database, "DELETE FROM vdo.vdo_events;");
        await AssertPermissionDeniedAsync(database, "TRUNCATE vdo.vdo_events;");
        Assert.Equal(issue.CanonicalEvent, await ReadCanonicalEventAsync(database, issue.ObjectId));
    }

    [Fact]
    public async Task Application_role_cannot_disable_triggers_or_alter_tables()
    {
        await using PostgresTestDatabase database = await PostgresTestDatabase.CreateAsync(cluster);
        await AssertPermissionDeniedAsync(database, "ALTER TABLE vdo.vdo_events DISABLE TRIGGER ALL;");
        await AssertPermissionDeniedAsync(database, "ALTER TABLE vdo.vdo_events ADD COLUMN injected text;");
        await AssertPermissionDeniedAsync(database, "DROP FUNCTION vdo.vdo_append_event;");
    }

    [Fact]
    public async Task Owner_role_is_also_stopped_by_append_only_triggers()
    {
        await using PostgresTestDatabase database = await PostgresTestDatabase.CreateAsync(cluster);
        IssueCommand issue = RegisterTestData.CreateIssue("owner-append-only");
        await RegisterTestData.IssueCommittedAsync(database, issue);

        await AssertOwnerTriggerDeniedAsync(database, "UPDATE vdo.vdo_events SET canonical_event = decode('00', 'hex');");
        await AssertOwnerTriggerDeniedAsync(database, "DELETE FROM vdo.vdo_events;");
        await AssertOwnerTriggerDeniedAsync(database, "TRUNCATE vdo.vdo_events CASCADE;");
        await AssertOwnerTriggerDeniedAsync(database, "UPDATE vdo.vdo_receipts SET status = 'reorged';");
        Assert.Equal(issue.CanonicalEvent, await ReadCanonicalEventAsync(database, issue.ObjectId));
        Assert.Equal(1, await RegisterTestData.CountAsync(database, "vdo_events"));
    }

    private static async Task AssertPermissionDeniedAsync(PostgresTestDatabase database, string sql)
    {
        await using NpgsqlConnection connection = await database.OpenApplicationAsync();
        await using NpgsqlCommand command = connection.CreateCommand();
        command.CommandText = sql;
        PostgresException exception = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());
        Assert.Equal("42501", exception.SqlState);
    }

    private static async Task AssertOwnerTriggerDeniedAsync(PostgresTestDatabase database, string sql)
    {
        await using NpgsqlConnection connection = await database.OpenSuperuserAsync();
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync();
        await using NpgsqlCommand setRole = connection.CreateCommand();
        setRole.Transaction = transaction;
        setRole.CommandText = "SET LOCAL ROLE vdo_owner;";
        await setRole.ExecuteNonQueryAsync();
        await using NpgsqlCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        PostgresException exception = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());
        Assert.Equal("VDO08", exception.SqlState);
        Assert.StartsWith("policy_denied:", exception.MessageText, StringComparison.Ordinal);
    }

    private static async Task<byte[]> ReadCanonicalEventAsync(PostgresTestDatabase database, Guid objectId)
    {
        await using NpgsqlConnection connection = await database.OpenApplicationAsync();
        await using NpgsqlCommand command = connection.CreateCommand();
        command.CommandText = "SELECT canonical_event FROM vdo.vdo_events WHERE object_id = $1;";
        command.Parameters.AddWithValue(objectId);
        return (byte[])(await command.ExecuteScalarAsync())!;
    }
}
