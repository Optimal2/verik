// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

namespace PostgresSchema.Tests;

[Collection(PostgresClusterFixture.CollectionName)]
public sealed class AppendIntegrityTests(PostgresClusterFixture cluster)
{
    [Fact]
    public async Task Sequence_gap_rolls_back_event_idempotency_and_receipt()
    {
        await using PostgresTestDatabase database = await PostgresTestDatabase.CreateAsync(cluster);
        IssueCommand issue = RegisterTestData.CreateIssue("sequence-gap");
        await RegisterTestData.IssueCommittedAsync(database, issue);
        AppendCommand gap = RegisterTestData.CreateAppend(issue.ObjectId, "transfer", 2, issue.EventHash, "gap");

        PostgresException exception = await Assert.ThrowsAsync<PostgresException>(
            () => RegisterTestData.AppendCommittedAsync(database, gap));
        Assert.Equal("VDO01", exception.SqlState);
        Assert.StartsWith("invalid_event:", exception.MessageText, StringComparison.Ordinal);
        await AssertOnlyIssueRemainsAsync(database);
    }

    [Fact]
    public async Task Wrong_previous_hash_rolls_back_the_whole_change()
    {
        await using PostgresTestDatabase database = await PostgresTestDatabase.CreateAsync(cluster);
        IssueCommand issue = RegisterTestData.CreateIssue("wrong-previous");
        await RegisterTestData.IssueCommittedAsync(database, issue);
        AppendCommand wrong = RegisterTestData.CreateAppend(
            issue.ObjectId, "transfer", 1, RegisterTestData.Hash("not-the-head"), "wrong-previous-event",
            expectedPreviousHash: issue.EventHash);

        PostgresException exception = await Assert.ThrowsAsync<PostgresException>(
            () => RegisterTestData.AppendCommittedAsync(database, wrong));
        Assert.Equal("VDO01", exception.SqlState);
        Assert.StartsWith("invalid_event:", exception.MessageText, StringComparison.Ordinal);
        await AssertOnlyIssueRemainsAsync(database);
    }

    [Fact]
    public async Task Conditional_head_update_matching_zero_rows_rolls_back_insert_at_commit()
    {
        await using PostgresTestDatabase database = await PostgresTestDatabase.CreateAsync(cluster);
        IssueCommand issue = RegisterTestData.CreateIssue("head-condition");
        await RegisterTestData.IssueCommittedAsync(database, issue);
        AppendCommand append = RegisterTestData.CreateAppend(issue.ObjectId, "transfer", 1, issue.EventHash, "head-condition-event");

        await using NpgsqlConnection connection = await database.OpenSuperuserAsync();
        NpgsqlTransaction transaction = await PostgresTestDatabase.BeginSerializableAsync(connection);
        await using (transaction)
        {
            await using NpgsqlCommand setRole = connection.CreateCommand();
            setRole.Transaction = transaction;
            setRole.CommandText = "SET LOCAL ROLE vdo_owner;";
            await setRole.ExecuteNonQueryAsync();

            await using NpgsqlCommand insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO vdo.vdo_events (
                    register_sequence, object_id, sequence, event_hash, previous_hash, operation, canonical_event
                ) VALUES (2, $1, 1, $2, $3, 'transfer', $4);
                """;
            insert.Parameters.AddWithValue(issue.ObjectId);
            insert.Parameters.AddWithValue(append.EventHash);
            insert.Parameters.AddWithValue(issue.EventHash);
            insert.Parameters.AddWithValue(append.CanonicalEvent);
            await insert.ExecuteNonQueryAsync();

            await using NpgsqlCommand update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = """
                UPDATE vdo.vdo_objects
                SET head_sequence = 1, head_event_hash = $2, owner_key_id = $3
                WHERE object_id = $1 AND head_sequence = 0 AND head_event_hash = $4;
                """;
            update.Parameters.AddWithValue(issue.ObjectId);
            update.Parameters.AddWithValue(append.EventHash);
            update.Parameters.AddWithValue(append.OwnerKeyId);
            update.Parameters.AddWithValue(RegisterTestData.Hash("nonmatching-condition"));
            Assert.Equal(0, await update.ExecuteNonQueryAsync());

            PostgresException exception = await Assert.ThrowsAsync<PostgresException>(() => transaction.CommitAsync());
            Assert.Equal("VDO01", exception.SqlState);
        }
        await AssertOnlyIssueRemainsAsync(database);
    }

    [Fact]
    public async Task Two_concurrent_transfers_from_one_head_have_one_winner_and_one_conflict()
    {
        await using PostgresTestDatabase database = await PostgresTestDatabase.CreateAsync(cluster);
        IssueCommand issue = RegisterTestData.CreateIssue("race");
        await RegisterTestData.IssueCommittedAsync(database, issue);
        AppendCommand winner = RegisterTestData.CreateAppend(issue.ObjectId, "transfer", 1, issue.EventHash, "race-winner");
        AppendCommand loser = RegisterTestData.CreateAppend(issue.ObjectId, "transfer", 1, issue.EventHash, "race-loser");

        await using NpgsqlConnection winnerConnection = await database.OpenApplicationAsync();
        await using NpgsqlTransaction winnerTransaction = await PostgresTestDatabase.BeginSerializableAsync(winnerConnection);
        AppendResult winnerResult = await RegisterTestData.AppendAsync(winnerConnection, winnerTransaction, winner);
        Assert.False(winnerResult.Replayed);

        var winnerHeldAtBarrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loserStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<PostgresException?> losingAttempt = Task.Run(async () =>
        {
            await winnerHeldAtBarrier.Task;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                await using NpgsqlConnection connection = await database.OpenApplicationAsync();
                await using NpgsqlTransaction transaction = await PostgresTestDatabase.BeginSerializableAsync(connection);
                try
                {
                    loserStarted.TrySetResult();
                    await RegisterTestData.AppendAsync(connection, transaction, loser);
                    await transaction.CommitAsync();
                    return null;
                }
                catch (PostgresException exception) when (exception.SqlState == "40001" && attempt == 0)
                {
                    // The adapter's required bounded retry observes the committed winner.
                }
                catch (PostgresException exception)
                {
                    return exception;
                }
            }
            throw new InvalidOperationException("The losing transfer did not produce a result.");
        });

        winnerHeldAtBarrier.SetResult();
        await loserStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(150);
        await winnerTransaction.CommitAsync();
        PostgresException? conflict = await losingAttempt.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.NotNull(conflict);
        Assert.Equal("VDO06", conflict.SqlState);
        Assert.StartsWith("conflicting_transfer:", conflict.MessageText, StringComparison.Ordinal);

        await using NpgsqlConnection verify = await database.OpenSuperuserAsync();
        await using NpgsqlCommand duplicates = verify.CreateCommand();
        duplicates.CommandText = """
            SELECT count(*) FROM (
                SELECT object_id, sequence FROM vdo.vdo_events
                GROUP BY object_id, sequence HAVING count(*) > 1
            ) AS duplicate_sequences;
            """;
        Assert.Equal(0L, await duplicates.ExecuteScalarAsync());
        Assert.Equal(2, await RegisterTestData.CountAsync(database, "vdo_events"));
        Assert.Equal(2, await RegisterTestData.CountAsync(database, "vdo_idempotency"));
        Assert.Equal(2, await RegisterTestData.CountAsync(database, "vdo_receipts"));
    }

    [Fact]
    public async Task Revoke_is_terminal_and_nonserializable_writes_are_rejected()
    {
        await using PostgresTestDatabase database = await PostgresTestDatabase.CreateAsync(cluster);
        IssueCommand issue = RegisterTestData.CreateIssue("terminal-revoke");
        await RegisterTestData.IssueCommittedAsync(database, issue);
        AppendCommand revoke = RegisterTestData.CreateAppend(issue.ObjectId, "revoke", 1, issue.EventHash, "terminal-revoke-event");
        await RegisterTestData.AppendCommittedAsync(database, revoke);

        AppendCommand afterRevoke = RegisterTestData.CreateAppend(issue.ObjectId, "transfer", 2, revoke.EventHash, "after-revoke");
        PostgresException revoked = await Assert.ThrowsAsync<PostgresException>(
            () => RegisterTestData.AppendCommittedAsync(database, afterRevoke));
        Assert.Equal("VDO04", revoked.SqlState);

        await using NpgsqlConnection connection = await database.OpenApplicationAsync();
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync();
        AppendCommand later = RegisterTestData.CreateAppend(issue.ObjectId, "transfer", 2, revoke.EventHash, "wrong-isolation");
        PostgresException isolation = await Assert.ThrowsAsync<PostgresException>(
            () => RegisterTestData.AppendAsync(connection, transaction, later));
        Assert.Equal("VDO01", isolation.SqlState);
        Assert.Contains("SERIALIZABLE", isolation.MessageText, StringComparison.Ordinal);
        Assert.Equal(2, await RegisterTestData.CountAsync(database, "vdo_events"));
    }

    private static async Task AssertOnlyIssueRemainsAsync(PostgresTestDatabase database)
    {
        Assert.Equal(1, await RegisterTestData.CountAsync(database, "vdo_events"));
        Assert.Equal(1, await RegisterTestData.CountAsync(database, "vdo_objects"));
        Assert.Equal(1, await RegisterTestData.CountAsync(database, "vdo_idempotency"));
        Assert.Equal(1, await RegisterTestData.CountAsync(database, "vdo_receipts"));
    }
}
