// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using NpgsqlTypes;
using Vdo.Core;
using Vdo.Register.Abstractions;
using Vdo.Register.Conformance;
using Vdo.Register.Memory;

namespace Vdo.Register.PostgreSql.Tests;

[Collection(PostgreSqlClusterFixture.CollectionName)]
[Trait("Adapter", "PostgreSql")]
public sealed class PostgreSqlAdapterTests(PostgreSqlClusterFixture cluster)
{
    [Fact]
    public async Task Barrier_before_commit_has_one_winner_and_no_duplicate_sequence()
    {
        await using var database = await PostgreSqlTestDatabase.CreateAsync(cluster);
        var network = Guid.NewGuid().ToString("D");
        using var hook = new BarrierWriteHook();
        var register = PostgreSqlAdapterTestData.CreateRegister(database, network, hook);
        var signatures = new SyntheticSignatureProvider();
        var fixture = new SyntheticRegisterFixture(signatures, PostgreSqlAdapterTestData.Register(network));
        var issue = fixture.Issue("pg-barrier-base");
        _ = await register.Issue(issue);
        var oldHead = await register.GetHead(issue.Object.ObjectId);
        var first = SyntheticRegisterFixture.Transfer(
            issue.Object, oldHead, SyntheticSignatureProvider.CreateKey("pg-barrier-b"), "pg-barrier-b");
        var second = SyntheticRegisterFixture.Transfer(
            issue.Object, oldHead, SyntheticSignatureProvider.CreateKey("pg-barrier-c"), "pg-barrier-c");
        hook.Enabled = true;

        async Task<TransferOutcome> Run(TransferCommand command)
        {
            await Task.Yield();
            try
            {
                return new TransferOutcome(await register.Transfer(command), null);
            }
            catch (RegisterException exception)
            {
                return new TransferOutcome(null, exception);
            }
        }

        var outcomes = await Task.WhenAll(Run(first), Run(second));
        var winner = Assert.Single(outcomes, item => item.Result is not null).Result!;
        var loser = Assert.Single(outcomes, item => item.Error is not null).Error!;
        Assert.Equal(FinalityStatus.Final, winner.Status);
        Assert.Equal(RegisterErrorCodes.ConflictingTransfer, loser.ErrorCode);
        Assert.Equal(winner.EventHash, loser.Details["actual_head_event_hash"]);
        Assert.Equal(2, await database.CountAsync("vdo_events"));
        Assert.Equal(2, (await register.GetHistory(issue.Object.ObjectId, -1, 10)).Events.Count);
        await using var connection = await database.OpenSuperuserAsync();
        await using var duplicates = connection.CreateCommand();
        duplicates.CommandText = """
            SELECT count(*) FROM (
                SELECT object_id, sequence FROM vdo.vdo_events
                GROUP BY object_id, sequence HAVING count(*) > 1
            ) AS duplicate_heads;
            """;
        Assert.Equal(0L, await duplicates.ExecuteScalarAsync());
    }

    [Fact]
    public async Task Injected_serialization_failure_and_deadlock_retry_with_original_request()
    {
        await using var database = await PostgreSqlTestDatabase.CreateAsync(cluster);
        var network = Guid.NewGuid().ToString("D");
        var ordinary = PostgreSqlAdapterTestData.CreateRegister(database, network);
        var signatures = new SyntheticSignatureProvider();
        var fixture = new SyntheticRegisterFixture(signatures, PostgreSqlAdapterTestData.Register(network));

        foreach (var sqlState in new[] { "40001", "40P01" })
        {
            var issue = fixture.Issue($"pg-retry-base-{sqlState}");
            _ = await ordinary.Issue(issue);
            var head = await ordinary.GetHead(issue.Object.ObjectId);
            var transfer = SyntheticRegisterFixture.Transfer(
                issue.Object, head, SyntheticSignatureProvider.CreateKey($"pg-retry-owner-{sqlState}"), $"pg-retry-{sqlState}");
            var hook = new InjectedSqlStateHook(sqlState);
            var register = PostgreSqlAdapterTestData.CreateRegister(database, network, hook);

            var result = await register.Transfer(transfer);
            var repeated = await register.Transfer(transfer);

            Assert.Equal(FinalityStatus.Final, result.Status);
            Assert.Equal(result, repeated);
            Assert.Equal(2, hook.HighestAttempt);
            Assert.Equal(1, hook.InjectionCount);
            Assert.Equal(2, (await register.GetHistory(issue.Object.ObjectId, -1, 10)).Events.Count);
        }
        Assert.Equal(4, await database.CountAsync("vdo_events"));
    }

    [Fact]
    public async Task Retry_exhaustion_returns_register_unavailable_and_rolls_back_every_attempt()
    {
        await using var database = await PostgreSqlTestDatabase.CreateAsync(cluster);
        var network = Guid.NewGuid().ToString("D");
        var hook = new InjectedSqlStateHook("40001", everyAttempt: true);
        var register = PostgreSqlAdapterTestData.CreateRegister(
            database,
            network,
            hook,
            new PostgreSqlRegisterOptions { MaxWriteAttempts = 3, RetryBaseDelay = TimeSpan.Zero });
        var command = new SyntheticRegisterFixture(
            new SyntheticSignatureProvider(), PostgreSqlAdapterTestData.Register(network)).Issue("pg-retry-exhausted");

        var error = await Assert.ThrowsAsync<RegisterException>(() => register.Issue(command));

        Assert.Equal(RegisterErrorCodes.RegisterUnavailable, error.ErrorCode);
        Assert.Equal(3, hook.HighestAttempt);
        Assert.Equal(3, hook.InjectionCount);
        Assert.Equal(0, await database.CountAsync("vdo_events"));
        Assert.Equal(0, await database.CountAsync("vdo_idempotency"));
    }

    [Fact]
    public async Task Client_timeout_after_commit_resolves_and_exact_issue_and_transfer_retries_replay()
    {
        await using var database = await PostgreSqlTestDatabase.CreateAsync(cluster);
        var network = Guid.NewGuid().ToString("D");
        var hook = new TimeoutAfterCommitHook();
        var register = PostgreSqlAdapterTestData.CreateRegister(database, network, hook);
        var fixture = new SyntheticRegisterFixture(
            new SyntheticSignatureProvider(), PostgreSqlAdapterTestData.Register(network));
        var issue = fixture.Issue("pg-timeout-issue");

        var issueAfterTimeout = await register.Issue(issue);
        var repeatedIssue = await register.Issue(issue);
        Assert.Equal(issueAfterTimeout, repeatedIssue);

        var head = await register.GetHead(issue.Object.ObjectId);
        var transfer = SyntheticRegisterFixture.Transfer(
            issue.Object, head, SyntheticSignatureProvider.CreateKey("pg-timeout-owner"), "pg-timeout-transfer");
        var transferAfterTimeout = await register.Transfer(transfer);
        var repeatedTransfer = await register.Transfer(transfer);

        Assert.Equal(transferAfterTimeout, repeatedTransfer);
        Assert.Equal(["issue", "transfer"], hook.TimedOutOperations.Order());
        Assert.Equal(2, await database.CountAsync("vdo_events"));
        Assert.Equal(2, await database.CountAsync("vdo_idempotency"));
    }

    [Fact]
    public async Task Application_role_tampering_is_refused_and_canonical_bytes_are_unchanged()
    {
        await using var database = await PostgreSqlTestDatabase.CreateAsync(cluster);
        var network = Guid.NewGuid().ToString("D");
        var register = PostgreSqlAdapterTestData.CreateRegister(database, network);
        var issue = new SyntheticRegisterFixture(
            new SyntheticSignatureProvider(), PostgreSqlAdapterTestData.Register(network)).Issue("pg-tamper-base");
        _ = await register.Issue(issue);
        var before = await ReadCanonicalEventAsync(database, issue.Object.ObjectId);

        foreach (var sql in new[]
                 {
                     "UPDATE vdo.vdo_events SET canonical_event = decode('00', 'hex');",
                     "DELETE FROM vdo.vdo_events;",
                     "TRUNCATE vdo.vdo_events;",
                     "INSERT INTO vdo.vdo_events (register_sequence, object_id, sequence, event_hash, operation, canonical_event) VALUES (999, gen_random_uuid(), 0, decode('00', 'hex'), 'issue', decode('00', 'hex'));"
                 })
        {
            await using var connection = await database.OpenApplicationAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            var error = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());
            Assert.Equal("42501", error.SqlState);
        }

        Assert.Equal(before, await ReadCanonicalEventAsync(database, issue.Object.ObjectId));
        var history = await register.GetHistory(issue.Object.ObjectId, -1, 10);
        Assert.Equal(VdoJson.SerializeEvent(issue.Event), VdoJson.SerializeEvent(Assert.Single(history.Events)));
    }

    [Fact]
    public async Task Replay_filters_before_limit_and_pages_by_actual_cursor_across_networks()
    {
        await using var database = await PostgreSqlTestDatabase.CreateAsync(cluster);
        var networkA = Guid.NewGuid().ToString("D");
        var networkB = Guid.NewGuid().ToString("D");
        var registerA = PostgreSqlAdapterTestData.CreateRegister(database, networkA);
        var registerB = PostgreSqlAdapterTestData.CreateRegister(database, networkB);
        var fixtureA = new SyntheticRegisterFixture(
            new SyntheticSignatureProvider(), PostgreSqlAdapterTestData.Register(networkA));
        var fixtureB = new SyntheticRegisterFixture(
            new SyntheticSignatureProvider(), PostgreSqlAdapterTestData.Register(networkB));
        var expected = new[] { fixtureA.Issue("replay-network-a-1"), fixtureA.Issue("replay-network-a-2"), fixtureA.Issue("replay-network-a-3") };
        var other = new[] { fixtureB.Issue("replay-network-b-1"), fixtureB.Issue("replay-network-b-2") };

        _ = await registerA.Issue(expected[0]);
        _ = await registerB.Issue(other[0]);
        _ = await registerA.Issue(expected[1]);
        _ = await registerB.Issue(other[1]);
        _ = await registerA.Issue(expected[2]);

        var actual = new List<string>();
        string? cursor = null;
        for (var pageNumber = 0; pageNumber < 10; pageNumber++)
        {
            var page = await registerA.Replay(cursor, 1);
            actual.AddRange(page.Entries.Select(item => item.Event.EventHash));
            if (page.NextCursor is null)
            {
                break;
            }
            cursor = page.NextCursor;
        }

        Assert.Equal(expected.Select(item => item.Event.EventHash), actual);
    }

    [Fact]
    public async Task Cluster_restart_between_write_and_replay_preserves_identical_bytes_and_heads()
    {
        await using var database = await PostgreSqlTestDatabase.CreateAsync(cluster);
        var network = Guid.NewGuid().ToString("D");
        var register = PostgreSqlAdapterTestData.CreateRegister(database, network);
        var fixture = new SyntheticRegisterFixture(
            new SyntheticSignatureProvider(), PostgreSqlAdapterTestData.Register(network));
        var issue = fixture.Issue("pg-restart-issue");
        _ = await register.Issue(issue);
        var head0 = await register.GetHead(issue.Object.ObjectId);
        var transfer = SyntheticRegisterFixture.Transfer(
            issue.Object, head0, SyntheticSignatureProvider.CreateKey("pg-restart-owner"), "pg-restart-transfer");
        var original = await register.Transfer(transfer);
        var beforeHead = await register.GetHead(issue.Object.ObjectId);
        var beforeReplay = await ReplayBytesAsync(register);

        await cluster.RestartAsync();
        var restarted = PostgreSqlAdapterTestData.CreateRegister(database, network);

        var afterHead = await restarted.GetHead(issue.Object.ObjectId);
        var afterReplay = await ReplayBytesAsync(restarted);
        Assert.Equal(beforeHead, afterHead);
        Assert.Equal(beforeReplay, afterReplay);
        Assert.Equal(original, await restarted.Transfer(transfer));
        Assert.Equal(2, await database.CountAsync("vdo_events"));
    }

    [Fact]
    public async Task Cancellation_is_honoured_before_any_database_write()
    {
        await using var database = await PostgreSqlTestDatabase.CreateAsync(cluster);
        var network = Guid.NewGuid().ToString("D");
        var register = PostgreSqlAdapterTestData.CreateRegister(database, network);
        var issue = new SyntheticRegisterFixture(
            new SyntheticSignatureProvider(), PostgreSqlAdapterTestData.Register(network)).Issue("pg-cancelled");
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => register.Issue(issue, cancellation.Token));
        Assert.Equal(0, await database.CountAsync("vdo_events"));
    }

    [Fact]
    public async Task Custom_sqlstates_permissions_and_constraints_map_to_stable_safe_errors()
    {
        await using var database = await PostgreSqlTestDatabase.CreateAsync(cluster);
        var network = Guid.NewGuid().ToString("D");
        var fixture = new SyntheticRegisterFixture(
            new SyntheticSignatureProvider(), PostgreSqlAdapterTestData.Register(network));
        var cases = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["VDO01"] = RegisterErrorCodes.InvalidEvent,
            ["VDO02"] = RegisterErrorCodes.AlreadyExists,
            ["VDO03"] = RegisterErrorCodes.NotFound,
            ["VDO04"] = RegisterErrorCodes.Revoked,
            ["VDO05"] = RegisterErrorCodes.StaleHead,
            ["VDO06"] = RegisterErrorCodes.ConflictingTransfer,
            ["VDO07"] = RegisterErrorCodes.IdempotencyConflict,
            ["VDO08"] = RegisterErrorCodes.PolicyDenied,
            ["42501"] = RegisterErrorCodes.PolicyDenied,
            ["23505"] = RegisterErrorCodes.AlreadyExists,
            ["23503"] = RegisterErrorCodes.InvalidEvent,
        };

        foreach (var pair in cases)
        {
            var hook = new InjectedSqlStateHook(pair.Key, beforeExecute: true);
            var register = PostgreSqlAdapterTestData.CreateRegister(database, network, hook);
            var command = fixture.Issue($"pg-map-{pair.Key}");
            var error = await Assert.ThrowsAsync<RegisterException>(() => register.Issue(command));
            Assert.Equal(pair.Value, error.ErrorCode);
            Assert.DoesNotContain(pair.Key, error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("PostgreSQL", error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(error.Details, detail => detail.Key.Contains("sql", StringComparison.OrdinalIgnoreCase));
        }
        Assert.Equal(0, await database.CountAsync("vdo_events"));
    }

    [Fact]
    public async Task Head_to_head_scenario_with_memory_has_identical_hashes_and_heads()
    {
        await using var database = await PostgreSqlTestDatabase.CreateAsync(cluster);
        var network = Guid.NewGuid().ToString("D");
        var sharedBinding = new RegisterReference("memory", network, MemoryRegister.ProtocolVersion);
        var signatures = new SyntheticSignatureProvider();
        var memory = new MemoryRegister(network, signatures, signatures);
        var postgresql = PostgreSqlAdapterTestData.CreateRegister(
            database, network, registerBindingOverride: sharedBinding);
        var fixture = new SyntheticRegisterFixture(signatures, sharedBinding);
        var issue = fixture.Issue("pg-memory-equivalent-issue");

        var memoryIssue = await memory.Issue(issue);
        var sqlIssue = await postgresql.Issue(issue);
        Assert.Equal(memoryIssue.EventHash, sqlIssue.EventHash);
        Assert.Equal(memoryIssue.Sequence, sqlIssue.Sequence);
        Assert.Equal(
            (await memory.GetObject(issue.Object.ObjectId)).ObjectHash,
            (await postgresql.GetObject(issue.Object.ObjectId)).ObjectHash);
        var memoryHead0 = await memory.GetHead(issue.Object.ObjectId);
        var sqlHead0 = await postgresql.GetHead(issue.Object.ObjectId);
        Assert.Equal(memoryHead0, sqlHead0);

        var transfer = SyntheticRegisterFixture.Transfer(
            issue.Object, memoryHead0, SyntheticSignatureProvider.CreateKey("pg-memory-owner-b"), "pg-memory-equivalent-transfer");
        var memoryTransfer = await memory.Transfer(transfer);
        var sqlTransfer = await postgresql.Transfer(transfer);
        Assert.Equal(memoryTransfer.EventHash, sqlTransfer.EventHash);
        Assert.Equal(await memory.GetHead(issue.Object.ObjectId), await postgresql.GetHead(issue.Object.ObjectId));

        var head1 = await memory.GetHead(issue.Object.ObjectId);
        var revoke = SyntheticRegisterFixture.Revoke(issue.Object, head1, "pg-memory-equivalent-revoke");
        var memoryRevoke = await memory.Revoke(revoke);
        var sqlRevoke = await postgresql.Revoke(revoke);
        Assert.Equal(memoryRevoke.EventHash, sqlRevoke.EventHash);
        Assert.Equal(await memory.GetHead(issue.Object.ObjectId), await postgresql.GetHead(issue.Object.ObjectId));

        var memoryHistory = await memory.GetHistory(issue.Object.ObjectId, -1, 10);
        var sqlHistory = await postgresql.GetHistory(issue.Object.ObjectId, -1, 10);
        Assert.Equal(
            memoryHistory.Events.Select(item => VdoJson.SerializeEvent(item)),
            sqlHistory.Events.Select(item => VdoJson.SerializeEvent(item)));
    }

    private static async Task<byte[]> ReadCanonicalEventAsync(PostgreSqlTestDatabase database, Guid objectId)
    {
        await using var connection = await database.OpenApplicationAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT canonical_event FROM vdo.vdo_events WHERE object_id = $1;";
        command.Parameters.Add(new NpgsqlParameter { Value = objectId, NpgsqlDbType = NpgsqlDbType.Uuid });
        return (byte[])(await command.ExecuteScalarAsync())!;
    }

    private static async Task<IReadOnlyList<byte[]>> ReplayBytesAsync(PostgreSqlRegister register)
    {
        var replay = await register.Replay(null, 1000);
        return replay.Entries.Select(entry =>
            VdoJson.SerializeObject(entry.Object).Concat(VdoJson.SerializeEvent(entry.Event)).ToArray()).ToArray();
    }

    private sealed record TransferOutcome(CommitResult? Result, RegisterException? Error);

    private sealed class BarrierWriteHook : IPostgreSqlWriteHook, IDisposable
    {
        private readonly Barrier _barrier = new(2);
        public bool Enabled { get; set; }

        public void Dispose() => _barrier.Dispose();

        public Task BeforeTransactionAsync(
            string operation,
            int attempt,
            NpgsqlConnection connection,
            CancellationToken cancellationToken)
        {
            if (Enabled && operation == "transfer" && attempt == 1 && !_barrier.SignalAndWait(TimeSpan.FromSeconds(30), cancellationToken))
            {
                throw new TimeoutException("The PostgreSQL concurrency barrier timed out.");
            }
            return Task.CompletedTask;
        }
    }

    private sealed class InjectedSqlStateHook(
        string sqlState,
        bool everyAttempt = false,
        bool beforeExecute = false) : IPostgreSqlWriteHook
    {
        private int _injectionCount;
        public int HighestAttempt { get; private set; }
        public int InjectionCount => _injectionCount;

        public Task BeforeExecuteAsync(
            string operation,
            int attempt,
            NpgsqlConnection connection,
            NpgsqlTransaction transaction,
            CancellationToken cancellationToken) =>
            beforeExecute ? InjectAsync(attempt, connection, transaction, cancellationToken) : Task.CompletedTask;

        public Task BeforeCommitAsync(
            string operation,
            int attempt,
            NpgsqlConnection connection,
            NpgsqlTransaction transaction,
            CancellationToken cancellationToken) =>
            beforeExecute ? Task.CompletedTask : InjectAsync(attempt, connection, transaction, cancellationToken);

        private async Task InjectAsync(
            int attempt,
            NpgsqlConnection connection,
            NpgsqlTransaction transaction,
            CancellationToken cancellationToken)
        {
            HighestAttempt = Math.Max(HighestAttempt, attempt);
            if (!everyAttempt && (attempt != 1 || _injectionCount > 0))
            {
                return;
            }

            Interlocked.Increment(ref _injectionCount);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"DO $vdo_adapter_test$ BEGIN RAISE EXCEPTION 'injected retry' USING ERRCODE = '{sqlState}'; END $vdo_adapter_test$;";
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private sealed class TimeoutAfterCommitHook : IPostgreSqlWriteHook
    {
        private readonly HashSet<string> _timedOut = new(StringComparer.Ordinal);
        public IReadOnlyCollection<string> TimedOutOperations => _timedOut;

        public Task AfterCommitAsync(string operation, int attempt, CancellationToken cancellationToken)
        {
            if (_timedOut.Add(operation))
            {
                throw new TimeoutException("Synthetic client timeout after commit.");
            }
            return Task.CompletedTask;
        }
    }
}
