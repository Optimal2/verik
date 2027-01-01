// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text;

namespace PostgresSchema.Tests;

[Collection(PostgresClusterFixture.CollectionName)]
public sealed class IdempotencyReplayTests(PostgresClusterFixture cluster)
{
    [Fact]
    public async Task Idempotent_repeat_returns_original_result_without_a_new_event()
    {
        await using PostgresTestDatabase database = await PostgresTestDatabase.CreateAsync(cluster);
        IssueCommand issue = RegisterTestData.CreateIssue("idempotent-issue");
        AppendResult originalIssue = await RegisterTestData.IssueCommittedAsync(database, issue);
        AppendResult repeatedIssue = await RegisterTestData.IssueCommittedAsync(database, issue);
        AssertResultEqual(originalIssue, repeatedIssue, expectedReplay: true);

        AppendCommand transfer = RegisterTestData.CreateAppend(issue.ObjectId, "transfer", 1, issue.EventHash, "idempotent-transfer");
        AppendResult originalTransfer = await RegisterTestData.AppendCommittedAsync(database, transfer);
        AppendResult repeatedTransfer = await RegisterTestData.AppendCommittedAsync(database, transfer);
        AssertResultEqual(originalTransfer, repeatedTransfer, expectedReplay: true);

        AppendResult fetched = await GetIdempotentResultAsync(database, transfer.IdempotencyKey, transfer.RequestHash);
        AssertResultEqual(originalTransfer, fetched, expectedReplay: true);
        Assert.Equal(2, await RegisterTestData.CountAsync(database, "vdo_events"));
        Assert.Equal(2, await RegisterTestData.CountAsync(database, "vdo_idempotency"));
        Assert.Equal(2, await RegisterTestData.CountAsync(database, "vdo_receipts"));
    }

    [Fact]
    public async Task Same_key_with_different_request_hash_is_refused_without_writes()
    {
        await using PostgresTestDatabase database = await PostgresTestDatabase.CreateAsync(cluster);
        IssueCommand issue = RegisterTestData.CreateIssue("idempotency-conflict");
        await RegisterTestData.IssueCommittedAsync(database, issue);
        IssueCommand changed = issue with
        {
            RequestHash = RegisterTestData.Hash("a-different-request"),
            CanonicalObject = Encoding.UTF8.GetBytes("different synthetic request")
        };

        PostgresException exception = await Assert.ThrowsAsync<PostgresException>(
            () => RegisterTestData.IssueCommittedAsync(database, changed));
        Assert.Equal("VDO07", exception.SqlState);
        Assert.StartsWith("idempotency_conflict:", exception.MessageText, StringComparison.Ordinal);
        Assert.Equal(1, await RegisterTestData.CountAsync(database, "vdo_events"));
        Assert.Equal(1, await RegisterTestData.CountAsync(database, "vdo_objects"));
    }

    [Fact]
    public async Task Replay_over_several_objects_is_byte_identical_on_two_runs()
    {
        await using PostgresTestDatabase database = await PostgresTestDatabase.CreateAsync(cluster);
        IssueCommand first = RegisterTestData.CreateIssue("replay-a-issue");
        IssueCommand second = RegisterTestData.CreateIssue("replay-b-issue");
        await RegisterTestData.IssueCommittedAsync(database, first);
        await RegisterTestData.AppendCommittedAsync(database,
            RegisterTestData.CreateAppend(first.ObjectId, "transfer", 1, first.EventHash, "replay-a-transfer"));
        await RegisterTestData.IssueCommittedAsync(database, second);
        await RegisterTestData.AppendCommittedAsync(database,
            RegisterTestData.CreateAppend(second.ObjectId, "revoke", 1, second.EventHash, "replay-b-revoke"));

        IReadOnlyList<string> firstReplay = await ReplayAsync(database);
        IReadOnlyList<string> secondReplay = await ReplayAsync(database);
        Assert.Equal(firstReplay, secondReplay);
        Assert.Equal(4, firstReplay.Count);
        Assert.Equal(["issue", "transfer", "issue", "revoke"], firstReplay.Select(row => row.Split('|')[3]));

        long[] positions = firstReplay.Select(row => long.Parse(row.Split('|')[0], System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        Assert.Equal([1L, 2L, 3L, 4L], positions);
    }

    private static async Task<AppendResult> GetIdempotentResultAsync(
        PostgresTestDatabase database,
        string key,
        byte[] requestHash)
    {
        await using NpgsqlConnection connection = await database.OpenApplicationAsync();
        await using NpgsqlCommand command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM vdo.vdo_get_idempotent_result($1, $2);";
        command.Parameters.AddWithValue(key);
        command.Parameters.AddWithValue(requestHash);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return new AppendResult(
            reader.GetInt64(0), reader.GetInt64(1), reader.GetFieldValue<byte[]>(2),
            reader.GetString(3), reader.GetFieldValue<byte[]>(4), reader.GetBoolean(5));
    }

    private static async Task<IReadOnlyList<string>> ReplayAsync(PostgresTestDatabase database)
    {
        await using NpgsqlConnection connection = await database.OpenApplicationAsync();
        await using NpgsqlCommand command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM vdo.vdo_replay(0, 1000);";
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await reader.ReadAsync())
        {
            rows.Add(string.Join('|',
                reader.GetInt64(0),
                reader.GetGuid(1),
                reader.GetInt64(2),
                reader.GetString(5),
                Convert.ToBase64String(reader.GetFieldValue<byte[]>(3)),
                reader.IsDBNull(4) ? "<null>" : Convert.ToBase64String(reader.GetFieldValue<byte[]>(4)),
                Convert.ToBase64String(reader.GetFieldValue<byte[]>(6)),
                reader.GetDateTime(7).ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture)));
        }
        return rows;
    }

    private static void AssertResultEqual(AppendResult original, AppendResult replay, bool expectedReplay)
    {
        Assert.Equal(original.RegisterSequence, replay.RegisterSequence);
        Assert.Equal(original.Sequence, replay.Sequence);
        Assert.Equal(original.EventHash, replay.EventHash);
        Assert.Equal(original.Status, replay.Status);
        Assert.Equal(original.CanonicalReceipt, replay.CanonicalReceipt);
        Assert.Equal(expectedReplay, replay.Replayed);
    }
}
