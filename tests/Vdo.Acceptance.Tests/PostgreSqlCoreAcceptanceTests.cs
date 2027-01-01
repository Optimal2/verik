// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vdo.Cli;
using Vdo.Core;
using Vdo.Crypto;
using Vdo.Register.Abstractions;
using Vdo.Register.PostgreSql;
using Vdo.Register.PostgreSql.Tests;
using Xunit.Sdk;

namespace Vdo.Acceptance.Tests;

public sealed class PostgreSqlCoreAcceptanceTests
{
    private const string Network = "78787878-7878-4787-8787-787878787878";
    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    [PostgreSqlFact]
    [Trait("KraverPostgres", "true")]
    public async Task PostgreSqlCoreFlowRestartsExportsAndVerifiesAfterClusterShutdown()
    {
        var cluster = new PostgreSqlClusterFixture();
        await cluster.InitializeAsync();
        var clusterDisposed = false;
        var scratch = Environment.GetEnvironmentVariable("VERIK_TEST_SCRATCH") ?? Path.GetTempPath();
        var exportDirectory = Path.Combine(scratch, $"vdo-postgresql-core-acceptance-{Guid.NewGuid():N}");
        Directory.CreateDirectory(exportDirectory);
        try
        {
            var database = await PostgreSqlTestDatabase.CreateAsync(cluster);
            var harness = new CoreAcceptanceHarness();
            var binding = new RegisterReference("postgresql", Network, PostgreSqlRegister.ProtocolVersion);
            var register = harness.CreatePostgreSqlRegister(database.ApplicationConnectionString, Network);
            var issue = harness.CreateIssue("pg-core-flow-issue", binding);
            var revokedHead = await RunScriptedFlowAsync(register, harness, issue);
            Assert.Equal(3, revokedHead.Sequence);
            Assert.Equal(ObjectState.Revoked, revokedHead.State);
            Assert.Equal(harness.OwnerC.Public, revokedHead.Owner);

            await AssertConcurrentTransferHasOneWinnerAsync(register, harness, binding);

            var beforeHead = await register.GetHead(issue.Object.ObjectId);
            var beforeHistory = await register.GetHistory(issue.Object.ObjectId, -1, PostgreSqlRegister.MaxPageSize);
            var beforeReceiptHashes = await ReceiptHashesAsync(register, issue.Object.ObjectId, beforeHistory.Events);
            var beforeReplay = await ReplayBytesAsync(register);

            await cluster.RestartAsync();
            register = harness.CreatePostgreSqlRegister(database.ApplicationConnectionString, Network);

            var afterHead = await register.GetHead(issue.Object.ObjectId);
            var afterHistory = await register.GetHistory(issue.Object.ObjectId, -1, PostgreSqlRegister.MaxPageSize);
            var afterReceiptHashes = await ReceiptHashesAsync(register, issue.Object.ObjectId, afterHistory.Events);
            var afterReplay = await ReplayBytesAsync(register);
            Assert.Equal(beforeHead, afterHead);
            Assert.Equal(beforeHistory.Events.Select(item => item.EventHash), afterHistory.Events.Select(item => item.EventHash));
            Assert.Equal(beforeReceiptHashes, afterReceiptHashes);
            Assert.Equal(beforeReplay, afterReplay);

            var proof = await harness.ExportProofAsync(register, issue.Object.ObjectId);
            var archive = harness.CreateArchive(Network);
            Assert.True(VdoProofCrypto.Verify(proof, archive).IsValid);
            var proofPath = Path.Combine(exportDirectory, "postgresql-core.vdo-proof.json");
            var trustPath = Path.Combine(exportDirectory, "trust-archive.json");
            await File.WriteAllBytesAsync(proofPath, VdoJson.SerializeProof(proof, indented: true));
            await File.WriteAllBytesAsync(trustPath, VdoTrustArchiveJson.Serialize(archive, indented: true));

            // From this point the database and its data directory are gone; only exported bytes remain.
            await cluster.DisposeAsync();
            clusterDisposed = true;
            var verified = await RunCliAsync(proofPath, trustPath);
            Assert.Equal(0, verified.ExitCode);
            Assert.Equal(string.Empty, verified.StandardError);
            using (var document = JsonDocument.Parse(verified.StandardOutput))
            {
                Assert.Equal("VALID_AS_EXPORTED", document.RootElement.GetProperty("result").GetString());
                Assert.Equal("revoked", document.RootElement.GetProperty("state").GetString());
                Assert.Equal(3, document.RootElement.GetProperty("head_sequence").GetInt64());
                Assert.False(document.RootElement.GetProperty("current_register_state_checked").GetBoolean());
            }

            await AssertTamperFailuresAsync(proofPath, trustPath, exportDirectory);
            await AssertMemoryEquivalenceAsync(harness, issue, proof);
        }
        finally
        {
            if (!clusterDisposed)
            {
                await cluster.DisposeAsync();
            }

            if (Directory.Exists(exportDirectory))
            {
                Directory.Delete(exportDirectory, recursive: true);
            }
        }
    }

    private static async Task<HeadRecord> RunScriptedFlowAsync(
        IRegister register,
        CoreAcceptanceHarness harness,
        IssueCommand issue)
    {
        var issueResult = await register.Issue(issue);
        Assert.Equal(FinalityStatus.Final, issueResult.Status);
        var head = await register.GetHead(issue.Object.ObjectId);
        var firstTransfer = CoreAcceptanceHarness.CreateTransfer(
            issue.Object, head, harness.OwnerA, harness.OwnerB, "pg-core-flow-transfer-b");
        Assert.Equal(FinalityStatus.Final, (await register.Transfer(firstTransfer)).Status);
        head = await register.GetHead(issue.Object.ObjectId);
        var secondTransfer = CoreAcceptanceHarness.CreateTransfer(
            issue.Object, head, harness.OwnerB, harness.OwnerC, "pg-core-flow-transfer-c");
        Assert.Equal(FinalityStatus.Final, (await register.Transfer(secondTransfer)).Status);
        head = await register.GetHead(issue.Object.ObjectId);
        var revoke = harness.CreateRevoke(issue.Object, head, "pg-core-flow-revoke");
        Assert.Equal(FinalityStatus.Final, (await register.Revoke(revoke)).Status);
        return await register.GetHead(issue.Object.ObjectId);
    }

    private static async Task AssertConcurrentTransferHasOneWinnerAsync(
        PostgreSqlRegister register,
        CoreAcceptanceHarness harness,
        RegisterReference binding)
    {
        var issue = harness.CreateIssue("pg-core-race-issue", binding);
        _ = await register.Issue(issue);
        var head = await register.GetHead(issue.Object.ObjectId);
        var toB = CoreAcceptanceHarness.CreateTransfer(issue.Object, head, harness.OwnerA, harness.OwnerB, "pg-core-race-b");
        var toC = CoreAcceptanceHarness.CreateTransfer(issue.Object, head, harness.OwnerA, harness.OwnerC, "pg-core-race-c");
        using var barrier = new Barrier(2);

        async Task<TransferOutcome> Run(TransferCommand command)
        {
            await Task.Yield();
            if (!barrier.SignalAndWait(TimeSpan.FromSeconds(30)))
            {
                throw new XunitException("The PostgreSQL core acceptance concurrency barrier timed out.");
            }

            try
            {
                return new TransferOutcome(await register.Transfer(command), null);
            }
            catch (RegisterException exception)
            {
                return new TransferOutcome(null, exception);
            }
        }

        var outcomes = await Task.WhenAll(Run(toB), Run(toC));
        var winner = Assert.Single(outcomes, item => item.Result is not null).Result!;
        var loser = Assert.Single(outcomes, item => item.Error is not null).Error!;
        Assert.Equal(FinalityStatus.Final, winner.Status);
        Assert.Equal(RegisterErrorCodes.ConflictingTransfer, loser.ErrorCode);
        var history = await register.GetHistory(issue.Object.ObjectId, -1, 10);
        Assert.Equal(2, history.Events.Count);
        Assert.Equal(winner.EventHash, history.Events[^1].EventHash);
    }

    private static async Task AssertMemoryEquivalenceAsync(
        CoreAcceptanceHarness harness,
        IssueCommand postgreSqlIssue,
        VdoProof postgreSqlProof)
    {
        var memoryIssue = harness.CreateIssue(
            "pg-core-flow-issue",
            objectId: postgreSqlIssue.Object.ObjectId);
        var memoryHead = await RunScriptedFlowAsync(harness.Register, harness, memoryIssue);
        var memoryProof = await harness.ExportProofAsync(harness.Register, memoryIssue.Object.ObjectId);

        Assert.Equal(postgreSqlProof.Head.Sequence, memoryHead.Sequence);
        Assert.Equal(postgreSqlProof.Head.State, memoryHead.State);
        Assert.Equal(postgreSqlProof.Head.Owner, memoryHead.Owner);
        Assert.Equal(postgreSqlProof.Object.ObjectId, memoryProof.Object.ObjectId);
        Assert.Equal(postgreSqlProof.Object.CreatedAt, memoryProof.Object.CreatedAt);
        Assert.Equal(postgreSqlProof.Object.Claims.GetRawText(), memoryProof.Object.Claims.GetRawText());
        Assert.Equal(
            postgreSqlProof.History.Select(ToEventSemantics).ToArray(),
            memoryProof.History.Select(ToEventSemantics).ToArray());
    }

    private static EventSemantics ToEventSemantics(VdoHistoryEvent historyEvent) => new(
        historyEvent.Sequence,
        historyEvent.Operation,
        historyEvent.Actor,
        historyEvent.Recipient,
        historyEvent.Reason);

    private static async Task<string[]> ReceiptHashesAsync(
        PostgreSqlRegister register,
        Guid objectId,
        IReadOnlyList<VdoHistoryEvent> history)
    {
        var hashes = new List<string>(history.Count);
        foreach (var historyEvent in history)
        {
            hashes.Add((await register.GetReceipt(objectId, historyEvent.EventHash)).ReceiptHash);
        }

        return hashes.ToArray();
    }

    private static async Task<byte[][]> ReplayBytesAsync(PostgreSqlRegister register)
    {
        var replay = await register.Replay(null, 1000);
        return replay.Entries.Select(entry =>
            VdoJson.SerializeObject(entry.Object).Concat(VdoJson.SerializeEvent(entry.Event)).ToArray()).ToArray();
    }

    private static async Task AssertTamperFailuresAsync(string proofPath, string trustPath, string exportDirectory)
    {
        var original = await File.ReadAllBytesAsync(proofPath);
        var cases = new (string Name, Action<JsonObject> Change, string ErrorCode)[]
        {
            ("claim", root => root["object"]!["claims"]!["course"] = "P06B-SABOTAGED", "invalid_event"),
            ("receipt-details", root => root["receipts"]![0]!["details"]!["isolation"] = "read committed", "invalid_object"),
            ("proof-signature", root => root["proof_signature"]!["value"] = Base64Url.Encode(new byte[64]), "invalid_signature"),
            ("incomplete-receipt", root => root["receipts"]![0]!.AsObject().Remove("details"), "invalid_object"),
        };
        foreach (var testCase in cases)
        {
            var root = JsonNode.Parse(original)!.AsObject();
            testCase.Change(root);
            var tamperedPath = Path.Combine(exportDirectory, $"tampered-{testCase.Name}.json");
            await File.WriteAllBytesAsync(tamperedPath, JsonSerializer.SerializeToUtf8Bytes(root, IndentedJson));
            var result = await RunCliAsync(tamperedPath, trustPath);
            Assert.NotEqual(0, result.ExitCode);
            Assert.DoesNotContain("VALID_AS_EXPORTED", result.StandardOutput, StringComparison.Ordinal);
            using var document = JsonDocument.Parse(result.StandardOutput);
            Assert.Equal("INVALID", document.RootElement.GetProperty("result").GetString());
            Assert.Equal(testCase.ErrorCode, document.RootElement.GetProperty("error_code").GetString());
            Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("head_sequence").ValueKind);
        }
    }

    private static async Task<CliResult> RunCliAsync(string proofPath, string trustPath)
    {
        var startInfo = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        startInfo.ArgumentList.Add(typeof(VdoCliApplication).Assembly.Location);
        startInfo.ArgumentList.Add("verify");
        startInfo.ArgumentList.Add(proofPath);
        startInfo.ArgumentList.Add("--trust");
        startInfo.ArgumentList.Add(trustPath);
        startInfo.ArgumentList.Add("--json");
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("The CLI child process did not start.");
        var standardOutput = process.StandardOutput.ReadToEndAsync();
        var standardError = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            throw new TimeoutException("The CLI child process did not exit within 30 seconds.");
        }

        return new CliResult(process.ExitCode, await standardOutput, await standardError);
    }

    private sealed record TransferOutcome(CommitResult? Result, RegisterException? Error);

    private sealed record EventSemantics(
        long Sequence,
        string Operation,
        KeyReference Actor,
        KeyReference? Recipient,
        EventReason? Reason);

    private sealed record CliResult(int ExitCode, string StandardOutput, string StandardError);
}
