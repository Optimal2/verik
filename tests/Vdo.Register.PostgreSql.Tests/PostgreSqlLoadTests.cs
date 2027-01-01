// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using NpgsqlTypes;
using Vdo.Core;
using Vdo.Register.Abstractions;
using Vdo.Register.Conformance;

namespace Vdo.Register.PostgreSql.Tests;

[Collection(PostgreSqlClusterFixture.CollectionName)]
[Trait("Adapter", "PostgreSql")]
public sealed class PostgreSqlLoadTests(PostgreSqlClusterFixture cluster)
{
    [Fact]
    public async Task Thirty_two_clients_competing_for_one_head_have_one_winner_and_contiguous_sequences()
    {
        const int clients = 32;
        await using var database = await PostgreSqlTestDatabase.CreateAsync(cluster);
        var network = Guid.NewGuid().ToString("D");
        using var hook = new ConcurrentWriteHook(clients);
        var register = PostgreSqlAdapterTestData.CreateRegister(database, network, hook);
        var fixture = new SyntheticRegisterFixture(
            new SyntheticSignatureProvider(), PostgreSqlAdapterTestData.Register(network));
        var issue = fixture.Issue("pg-load-head-issue");
        _ = await register.Issue(issue);
        var head = await register.GetHead(issue.Object.ObjectId);
        var commands = Enumerable.Range(0, clients)
            .Select(index => SyntheticRegisterFixture.Transfer(
                issue.Object,
                head,
                SyntheticSignatureProvider.CreateKey($"pg-load-head-recipient-{index}"),
                $"pg-load-head-transfer-{index}"))
            .ToArray();
        hook.Enabled = true;

        var outcomes = await Task.WhenAll(commands.Select(Run));
        var winner = Assert.Single(outcomes, item => item.Result is not null).Result!;
        var losers = outcomes.Where(item => item.Error is not null).Select(item => item.Error!).ToArray();

        Assert.Equal(clients - 1, losers.Length);
        Assert.All(losers, error => Assert.Equal(RegisterErrorCodes.ConflictingTransfer, error.ErrorCode));
        Assert.All(losers, error => Assert.Equal(winner.EventHash, error.Details["actual_head_event_hash"]));
        var history = await register.GetHistory(issue.Object.ObjectId, -1, 10);
        Assert.Equal([0L, 1L], history.Events.Select(item => item.Sequence).ToArray());
        Assert.Equal(history.Events[^1].EventHash, winner.EventHash);
        _ = VdoHistory.Replay(issue.Object, history.Events);
        await using var connection = await database.OpenSuperuserAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT count(*), count(DISTINCT sequence), min(sequence), max(sequence)
            FROM vdo.vdo_events
            WHERE object_id = $1;
            """;
        command.Parameters.Add(new NpgsqlParameter { Value = issue.Object.ObjectId, NpgsqlDbType = NpgsqlDbType.Uuid });
        await using (var reader = await command.ExecuteReaderAsync())
        {
            Assert.True(await reader.ReadAsync());
            Assert.Equal(2L, reader.GetInt64(0));
            Assert.Equal(2L, reader.GetInt64(1));
            Assert.Equal(0L, reader.GetInt64(2));
            Assert.Equal(1L, reader.GetInt64(3));
        }
        await using var gaps = connection.CreateCommand();
        gaps.CommandText = """
            SELECT count(*)
            FROM generate_series(1, 2) AS expected(position)
            WHERE NOT EXISTS (
                SELECT 1 FROM vdo.vdo_events AS e WHERE e.register_sequence = expected.position);
            """;
        Assert.Equal(0L, await gaps.ExecuteScalarAsync());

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
    }

    [Fact]
    public Task Reduced_concurrent_append_load_replays_and_verifies_every_receipt() =>
        RunConcurrentAppendLoadAsync(objectCount: 20, transfersPerObject: 9, "quick");

    [Fact]
    [Trait("KraverPostgresLast", "true")]
    public Task Two_thousand_events_over_two_hundred_objects_replay_and_verify_under_load() =>
        RunConcurrentAppendLoadAsync(objectCount: 200, transfersPerObject: 9, "long");

    [Fact]
    public Task Reduced_hot_path_plans_use_indexes() => RunQueryPlanCheckAsync(2_000, "quick");

    [Fact]
    [Trait("KraverPostgresLast", "true")]
    public Task Two_hundred_thousand_event_hot_path_plans_use_indexes() => RunQueryPlanCheckAsync(200_000, "long");

    private async Task RunConcurrentAppendLoadAsync(int objectCount, int transfersPerObject, string size)
    {
        await using var database = await PostgreSqlTestDatabase.CreateAsync(cluster);
        var network = Guid.NewGuid().ToString("D");
        var register = PostgreSqlAdapterTestData.CreateRegister(database, network);
        var fixture = new SyntheticRegisterFixture(
            new SyntheticSignatureProvider(), PostgreSqlAdapterTestData.Register(network));
        var issues = Enumerable.Range(0, objectCount)
            .Select(index => fixture.Issue($"pg-{size}-load-issue-{index}"))
            .ToArray();
        var latencies = new ConcurrentBag<double>();
        var deadlocksBefore = await ReadDeadlocksAsync(database);
        var totalTimer = Stopwatch.StartNew();

        await Parallel.ForEachAsync(
            issues.Select((issue, index) => (issue, index)),
            new ParallelOptions { MaxDegreeOfParallelism = Math.Min(32, objectCount) },
            async (item, cancellationToken) =>
            {
                var issueResult = await Measure(
                    () => register.Issue(item.issue, cancellationToken), latencies);
                var head = new HeadRecord(
                    issueResult.Sequence,
                    issueResult.EventHash,
                    ObjectState.Active,
                    item.issue.Object.Owner,
                    issueResult.Status);
                for (var sequence = 1; sequence <= transfersPerObject; sequence++)
                {
                    var recipient = SyntheticSignatureProvider.CreateKey(
                        $"pg-{size}-load-recipient-{item.index}-{sequence}");
                    var transfer = SyntheticRegisterFixture.Transfer(
                        item.issue.Object,
                        head,
                        recipient,
                        $"pg-{size}-load-transfer-{item.index}-{sequence}");
                    var result = await Measure(
                        () => register.Transfer(transfer, cancellationToken), latencies);
                    Assert.Equal(FinalityStatus.Final, result.Status);
                    head = new HeadRecord(
                        result.Sequence, result.EventHash, ObjectState.Active, recipient, result.Status);
                }
            });
        totalTimer.Stop();

        var expectedEvents = checked(objectCount * (transfersPerObject + 1));
        Assert.Equal(expectedEvents, latencies.Count);
        Assert.Equal(expectedEvents, await database.CountAsync("vdo_events"));
        Assert.Equal(expectedEvents, await database.CountAsync("vdo_idempotency"));
        Assert.Equal(expectedEvents, await database.CountAsync("vdo_receipts"));
        Assert.Equal(deadlocksBefore, await ReadDeadlocksAsync(database));
        var verifier = new SyntheticSignatureProvider();
        var registerKey = SyntheticSignatureProvider.CreateKey("synthetic-register");
        var receipts = await ReadAndVerifyReceiptBytesAsync(database, Guid.Parse(network));
        Assert.Equal(expectedEvents, receipts.Count);
        foreach (var issue in issues)
        {
            var history = await register.GetHistory(issue.Object.ObjectId, -1, 100);
            Assert.Equal(transfersPerObject + 1, history.Events.Count);
            Assert.Null(history.NextAfterSequence);
            Assert.Equal(
                Enumerable.Range(0, transfersPerObject + 1).Select(value => (long)value),
                history.Events.Select(item => item.Sequence));
            var head = VdoHistory.Replay(issue.Object, history.Events);
            Assert.Equal(transfersPerObject, head.Sequence);
            foreach (var historyEvent in history.Events)
            {
                var receipt = receipts[ReceiptKey(issue.Object.ObjectId, historyEvent.EventHash)];
                Assert.Equal(historyEvent.EventHash, receipt.EventHash);
                Assert.Equal(historyEvent.Sequence, receipt.Sequence);
                HashBindings.ValidateReceiptHash(receipt);
                Assert.True(verifier.Verify(
                    registerKey,
                    receipt.ReceiptSignature,
                    HashBindings.ReceiptSignaturePreimage(Base64Url.DecodeHash(receipt.ReceiptHash))));
            }
        }

        var sorted = latencies.OrderBy(value => value).ToArray();
        var elapsedSeconds = totalTimer.Elapsed.TotalSeconds;
        var measurement = new Dictionary<string, object?>
        {
            ["test"] = "concurrent_append",
            ["size"] = size,
            ["objects"] = objectCount,
            ["events"] = expectedEvents,
            ["concurrency"] = Math.Min(32, objectCount),
            ["elapsed_seconds"] = Math.Round(elapsedSeconds, 3),
            ["throughput_events_per_second"] = Math.Round(expectedEvents / elapsedSeconds, 2),
            ["p50_ms"] = Math.Round(Percentile(sorted, 0.50), 3),
            ["p95_ms"] = Math.Round(Percentile(sorted, 0.95), 3),
            ["p99_ms"] = Math.Round(Percentile(sorted, 0.99), 3),
            ["deadlocks"] = 0,
        };
        RecordMeasurement(measurement);
    }

    private async Task RunQueryPlanCheckAsync(int eventCount, string size)
    {
        await using var database = await PostgreSqlTestDatabase.CreateAsync(cluster);
        var network = Guid.NewGuid();
        var seedTimer = Stopwatch.StartNew();
        var objectId = await SeedIssueEventsAsync(database, network, eventCount);
        seedTimer.Stop();
        await using var connection = await database.OpenSuperuserAsync();
        await using (var analyze = connection.CreateCommand())
        {
            analyze.CommandText = "ANALYZE vdo.vdo_objects; ANALYZE vdo.vdo_events;";
            await analyze.ExecuteNonQueryAsync();
        }

        var headPlan = await ExplainAsync(
            connection,
            """
            EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON)
            SELECT canonical_object, object_hash
            FROM vdo.vdo_objects
            WHERE object_id = $1 AND register_network = $2;
            """,
            [new NpgsqlParameter { Value = objectId, NpgsqlDbType = NpgsqlDbType.Uuid },
             new NpgsqlParameter { Value = network, NpgsqlDbType = NpgsqlDbType.Uuid }]);
        var historyPlan = await ExplainAsync(
            connection,
            """
            EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON)
            SELECT canonical_event
            FROM vdo.vdo_events
            WHERE object_id = $1
            ORDER BY sequence;
            """,
            [new NpgsqlParameter { Value = objectId, NpgsqlDbType = NpgsqlDbType.Uuid }]);
        var headNodes = AssertIndexedPlan(headPlan);
        var historyNodes = AssertIndexedPlan(historyPlan);
        Assert.Equal(eventCount, await database.CountAsync("vdo_events"));
        RecordMeasurement(new Dictionary<string, object?>
        {
            ["test"] = "query_plans",
            ["size"] = size,
            ["events"] = eventCount,
            ["seed_seconds"] = Math.Round(seedTimer.Elapsed.TotalSeconds, 3),
            ["head_nodes"] = headNodes,
            ["history_nodes"] = historyNodes,
            ["sequential_scans"] = 0,
        });
    }

    private static async Task<Guid> SeedIssueEventsAsync(
        PostgreSqlTestDatabase database,
        Guid network,
        int count)
    {
        await using var connection = await database.OpenSuperuserAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var seed = connection.CreateCommand())
        {
            seed.Transaction = transaction;
            seed.CommandTimeout = 300;
            seed.CommandText = """
                CREATE TEMP TABLE vdo_load_seed ON COMMIT DROP AS
                SELECT n,
                       gen_random_uuid() AS object_id,
                       decode(md5('synthetic-object-a-' || n) || md5('synthetic-object-b-' || n), 'hex') AS object_hash,
                       decode(md5('synthetic-event-a-' || n) || md5('synthetic-event-b-' || n), 'hex') AS event_hash,
                       convert_to('{"synthetic":' || n::text || '}', 'UTF8') AS canonical_object,
                       convert_to('{"synthetic_event":' || n::text || '}', 'UTF8') AS canonical_event
                FROM generate_series(1, $1) AS source(n);
                """;
            seed.Parameters.Add(new NpgsqlParameter { Value = count, NpgsqlDbType = NpgsqlDbType.Integer });
            await seed.ExecuteNonQueryAsync();
        }

        Guid objectId;
        await using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = "SELECT object_id FROM vdo_load_seed ORDER BY n LIMIT 1;";
            objectId = (Guid)(await select.ExecuteScalarAsync())!;
        }

        await using (var insertObjects = connection.CreateCommand())
        {
            insertObjects.Transaction = transaction;
            insertObjects.CommandTimeout = 300;
            insertObjects.CommandText = """
                INSERT INTO vdo.vdo_objects (
                    object_id, object_hash, canonical_object, register_network,
                    head_sequence, head_event_hash, owner_key_id, state, created_at)
                SELECT object_id, object_hash, canonical_object, $1,
                       0, event_hash, 'synthetic-owner', 'active', now()
                FROM vdo_load_seed;
                """;
            insertObjects.Parameters.Add(new NpgsqlParameter { Value = network, NpgsqlDbType = NpgsqlDbType.Uuid });
            await insertObjects.ExecuteNonQueryAsync();
        }
        await using (var insertEvents = connection.CreateCommand())
        {
            insertEvents.Transaction = transaction;
            insertEvents.CommandTimeout = 300;
            insertEvents.CommandText = """
                INSERT INTO vdo.vdo_events (
                    register_sequence, object_id, sequence, event_hash,
                    previous_hash, operation, canonical_event)
                SELECT n, object_id, 0, event_hash, NULL, 'issue', canonical_event
                FROM vdo_load_seed;
                """;
            await insertEvents.ExecuteNonQueryAsync();
        }
        await using (var advanceReplay = connection.CreateCommand())
        {
            advanceReplay.Transaction = transaction;
            advanceReplay.CommandText = "UPDATE vdo.vdo_replay_state SET next_register_sequence = $1 WHERE singleton;";
            advanceReplay.Parameters.Add(new NpgsqlParameter { Value = (long)count + 1, NpgsqlDbType = NpgsqlDbType.Bigint });
            await advanceReplay.ExecuteNonQueryAsync();
        }
        await transaction.CommitAsync();
        return objectId;
    }

    private static async Task<string> ExplainAsync(
        NpgsqlConnection connection,
        string sql,
        IReadOnlyList<NpgsqlParameter> parameters)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var parameter in parameters)
        {
            command.Parameters.Add(parameter);
        }
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private static string AssertIndexedPlan(string json)
    {
        using var document = JsonDocument.Parse(json);
        var nodeTypes = new List<string>();
        Visit(document.RootElement[0].GetProperty("Plan"));
        Assert.DoesNotContain("Seq Scan", nodeTypes);
        Assert.Contains(nodeTypes, node => node.Contains("Index", StringComparison.Ordinal));
        return string.Join(" -> ", nodeTypes);

        void Visit(JsonElement node)
        {
            nodeTypes.Add(node.GetProperty("Node Type").GetString()!);
            if (node.TryGetProperty("Plans", out var children))
            {
                foreach (var child in children.EnumerateArray())
                {
                    Visit(child);
                }
            }
        }
    }

    private static async Task<Dictionary<string, VdoReceipt>> ReadAndVerifyReceiptBytesAsync(
        PostgreSqlTestDatabase database,
        Guid network)
    {
        var receipts = new Dictionary<string, VdoReceipt>(StringComparer.Ordinal);
        await using var connection = await database.OpenApplicationAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT r.canonical_receipt
            FROM vdo.vdo_receipts AS r
            JOIN vdo.vdo_objects AS o ON o.object_id = r.object_id
            WHERE o.register_network = $1;
            """;
        command.Parameters.Add(new NpgsqlParameter { Value = network, NpgsqlDbType = NpgsqlDbType.Uuid });
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var bytes = reader.GetFieldValue<byte[]>(0);
            var receipt = VdoJson.DeserializeReceipt(bytes);
            Assert.Equal(bytes, VdoJson.SerializeReceipt(receipt));
            Assert.True(receipts.TryAdd(ReceiptKey(receipt.ObjectId, receipt.EventHash), receipt));
        }
        return receipts;
    }

    private static string ReceiptKey(Guid objectId, string eventHash) =>
        objectId.ToString("D") + ":" + eventHash;

    private static async Task<long> ReadDeadlocksAsync(PostgreSqlTestDatabase database)
    {
        await using var connection = await database.OpenSuperuserAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT deadlocks FROM pg_stat_database WHERE datname = current_database();";
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<T> Measure<T>(Func<Task<T>> action, ConcurrentBag<double> latencies)
    {
        var started = Stopwatch.GetTimestamp();
        var result = await action();
        latencies.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        return result;
    }

    private static double Percentile(double[] sorted, double percentile)
    {
        var index = Math.Clamp((int)Math.Ceiling(sorted.Length * percentile) - 1, 0, sorted.Length - 1);
        return sorted[index];
    }

    private static void RecordMeasurement(Dictionary<string, object?> measurement)
    {
        var json = JsonSerializer.Serialize(measurement);
        Console.WriteLine("POSTGRES_LOAD " + json);
        var path = Environment.GetEnvironmentVariable("VDO_POSTGRES_LOAD_RESULTS");
        if (!string.IsNullOrWhiteSpace(path))
        {
            File.AppendAllText(path, json + Environment.NewLine);
        }
    }

    private sealed record TransferOutcome(CommitResult? Result, RegisterException? Error);

    private sealed class ConcurrentWriteHook(int participants) : IPostgreSqlWriteHook, IDisposable
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(60));
        private int _arrivals;

        public bool Enabled { get; set; }

        public async Task BeforeTransactionAsync(
            string operation,
            int attempt,
            NpgsqlConnection connection,
            CancellationToken cancellationToken)
        {
            if (!Enabled || operation != "transfer" || attempt != 1)
            {
                return;
            }
            if (Interlocked.Increment(ref _arrivals) == participants)
            {
                _release.TrySetResult();
            }
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _timeout.Token);
            await _release.Task.WaitAsync(linked.Token);
        }

        public void Dispose() => _timeout.Dispose();
    }
}
