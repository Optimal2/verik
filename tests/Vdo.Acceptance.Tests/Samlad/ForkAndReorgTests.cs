// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ScooterCoinSim;
using Vdo.Core;
using Vdo.Crypto;
using Vdo.Register.Abstractions;
using Vdo.Register.Memory;
using Vdo.Register.PostgreSql.Tests;
using Vdo.Register.ScooterCoin;
using Vdo.Service.Tests;

namespace Vdo.Acceptance.Tests.Samlad;

public sealed class ForkAndReorgTests
{
    [Fact]
    [Trait("KraverScooterCoinSim", "true")]
    [Trait("Acceptansrad", "A-REORG")]
    public async Task AReorgRealScooterCoinServiceDeniesNewExportAndKeepsOldProofHistorical()
    {
        await using var service = await SamladServiceHarness.StartAsync("scootercoin");
        var flow = await SamladServiceFlow.IssueAndTransferAsync(service, "a-reorg");
        var oldProofBytes = await service.ProofBytesAsync(flow.Issue.Object.ObjectId);
        var register = service.Application.Services.GetRequiredService<ScooterCoinRegister>();
        var issueReceipt = await register.GetReceipt(flow.Issue.Object.ObjectId, flow.Issue.Event.EventHash);
        var winnerReceipt = await register.GetReceipt(flow.Issue.Object.ObjectId, flow.Transfer.Event.EventHash);
        var competitor = service.Transfer(
            flow.Issue.Object, flow.InitialHead, service.OwnerA, service.OwnerC, "a-reorg-competitor");

        service.ScooterCoinChain().ReorgToCompetingTransfer(issueReceipt, winnerReceipt, competitor);

        var reorged = await register.GetReceipt(flow.Issue.Object.ObjectId, flow.Transfer.Event.EventHash);
        Assert.Equal(FinalityStatus.Reorged, reorged.Status);
        using var denied = await service.ProofResponseAsync(flow.Issue.Object.ObjectId);
        Assert.Equal(HttpStatusCode.Conflict, denied.StatusCode);
        var problem = await denied.Content.ReadProblemAsync();
        Assert.Equal(RegisterErrorCodes.NotFinal, problem.GetProperty("code").GetString());

        var historical = await service.VerifyOfflineAsync(oldProofBytes, "a-reorg-original");
        Assert.True(historical.ExitCode == 0, historical.StandardOutput + historical.StandardError);
        using var document = JsonDocument.Parse(historical.StandardOutput);
        Assert.Equal("VALID_AS_EXPORTED", document.RootElement.GetProperty("result").GetString());
        Assert.False(document.RootElement.GetProperty("current_register_state_checked").GetBoolean());
        Assert.False(document.RootElement.GetProperty("current_best_chain_checked").GetBoolean());
    }

    [Fact]
    [Trait("Acceptansrad", "P11-FORK")]
    public async Task P11ForkMemoryExternalPrefixRestoreNeverReusesOldReceipt()
    {
        await using var service = await SamladServiceHarness.StartAsync("memory");
        var flow = await SamladServiceFlow.IssueAndTransferAsync(service, "p11-fork-memory");
        var oldProof = await SamladRegisterHarness.CreateProofAsync(
            service.Application.Services.GetRequiredService<MemoryRegister>(), flow.Issue.Object.ObjectId, service.Exporter);
        var restored = SamladRegisterHarness.Memory(service.Network, service.RegisterKey);
        _ = await restored.Issue(new IssueCommand(flow.Issue.Object, flow.Issue.Event, "p11-fork-memory-prefix"));
        var competitor = service.Transfer(
            flow.Issue.Object, flow.InitialHead, service.OwnerA, service.OwnerC, "p11-fork-memory-competitor");
        _ = await restored.Transfer(competitor);

        var oldReceiptError = await Assert.ThrowsAsync<RegisterException>(() =>
            restored.GetReceipt(flow.Issue.Object.ObjectId, flow.Transfer.Event.EventHash));
        Assert.Equal(RegisterErrorCodes.NotFound, oldReceiptError.ErrorCode);
        var currentProof = await SamladRegisterHarness.CreateProofAsync(restored, flow.Issue.Object.ObjectId, service.Exporter);
        Assert.Equal([flow.Issue.Event.EventHash, competitor.Event.EventHash], currentProof.History.Select(item => item.EventHash).ToArray());
        Assert.DoesNotContain(currentProof.Receipts, item => item.EventHash == flow.Transfer.Event.EventHash);
        Assert.Equal(competitor.Event.EventHash, currentProof.Head.EventHash);
        Assert.True(VdoProofCrypto.Verify(oldProof, service.Archive).IsValid);
        Assert.True(VdoProofCrypto.Verify(currentProof, service.Archive).IsValid);
    }

    [Fact]
    [Trait("Acceptansrad", "P11-FORK-MEMORY-HOOK")]
    public async Task P11ForkMemoryInPlaceHookRestoresHeadAndDetectsCompetingBranch()
    {
        await using var service = await SamladServiceHarness.StartAsync("memory");
        var flow = await SamladServiceFlow.IssueAndTransferAsync(service, "p11-fork-memory-hook");
        var register = service.Application.Services.GetRequiredService<MemoryRegister>();
        var oldProof = await SamladRegisterHarness.CreateProofAsync(register, flow.Issue.Object.ObjectId, service.Exporter);
        var oldProofBytes = VdoJson.SerializeProof(oldProof);
        var oldObjectBytes = VdoJson.SerializeObject(flow.Issue.Object);
        var oldTransferBytes = VdoJson.SerializeEvent(flow.Transfer.Event);

        register.RollbackToHeadForTest(flow.Issue.Object.ObjectId, flow.InitialHead.EventHash);

        var oldReceipt = await register.GetReceipt(flow.Issue.Object.ObjectId, flow.Transfer.Event.EventHash);
        Assert.Equal(FinalityStatus.Reorged, oldReceipt.Status);
        HashBindings.ValidateReceiptHash(oldReceipt);
        Assert.Equal(flow.InitialHead.EventHash, (await register.GetHead(flow.Issue.Object.ObjectId)).EventHash);
        Assert.Equal(flow.Issue.Event.EventHash, Assert.Single((await register.GetHistory(flow.Issue.Object.ObjectId, -1, 10)).Events).EventHash);
        Assert.Equal(flow.Issue.Event.EventHash, Assert.Single((await register.Replay(null, 10)).Entries).Event.EventHash);

        var competitor = service.Transfer(
            flow.Issue.Object, flow.InitialHead, service.OwnerA, service.OwnerC, "p11-fork-memory-hook-competitor");
        _ = await register.Transfer(competitor);

        Assert.Equal(FinalityStatus.Reorged, (await register.GetReceipt(flow.Issue.Object.ObjectId, flow.Transfer.Event.EventHash)).Status);
        var currentProof = await SamladRegisterHarness.CreateProofAsync(register, flow.Issue.Object.ObjectId, service.Exporter);
        Assert.Equal([flow.Issue.Event.EventHash, competitor.Event.EventHash], currentProof.History.Select(item => item.EventHash).ToArray());
        Assert.DoesNotContain(currentProof.Receipts, item => item.EventHash == flow.Transfer.Event.EventHash);
        Assert.Equal(competitor.Event.EventHash, currentProof.Head.EventHash);
        var divergent = flow.Transfer with { IdempotencyKey = "p11-fork-memory-hook-divergence" };
        var fork = await Assert.ThrowsAsync<RegisterException>(() => register.Transfer(divergent));
        Assert.Equal(RegisterErrorCodes.ConflictingTransfer, fork.ErrorCode);
        Assert.Equal(competitor.Event.EventHash, fork.Details["actual_head_event_hash"]);
        Assert.Equal(flow.InitialHead.EventHash, fork.Details["expected_previous_hash"]);
        Assert.True(VdoProofCrypto.Verify(oldProof, service.Archive).IsValid);
        Assert.True(VdoProofCrypto.Verify(currentProof, service.Archive).IsValid);
        Assert.Equal(oldProofBytes, VdoJson.SerializeProof(oldProof));
        Assert.Equal(oldObjectBytes, VdoJson.SerializeObject(flow.Issue.Object));
        Assert.Equal(oldTransferBytes, VdoJson.SerializeEvent(flow.Transfer.Event));
    }

    [PostgreSqlBackupFact]
    [Trait("KraverPostgres", "true")]
    [Trait("Acceptansrad", "P11-FORK")]
    public async Task P11ForkPostgreSqlBackupRollbackAndCompetingHistoryDoNotMixBranches()
    {
        var scratch = Environment.GetEnvironmentVariable("VERIK_TEST_SCRATCH") ?? Path.GetTempPath();
        var directory = Path.Combine(scratch, $"vdo-p11-pg-fork-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var backupPath = Path.Combine(directory, "old-head.backup");
        var sourceCluster = new PostgreSqlClusterFixture();
        var targetCluster = new PostgreSqlClusterFixture();
        await sourceCluster.InitializeAsync();
        string? targetDatabase = null;
        var targetStarted = false;
        try
        {
            await using var source = await PostgreSqlTestDatabase.CreateAsync(sourceCluster);
            var network = Guid.NewGuid().ToString("D");
            await using var service = await SamladServiceHarness.StartAsync(
                "postgresql", source.ApplicationConnectionString, network);
            var issue = await SamladServiceFlow.IssueOnlyAsync(service, "p11-fork-pg");
            var initialHead = await service.HeadAsync(issue.Object.ObjectId);
            await SamladPostgreSql.BackupAsync(sourceCluster, source.DatabaseName, backupPath);
            var winner = service.Transfer(issue.Object, initialHead, service.OwnerA, service.OwnerB, "p11-fork-pg-winner");
            using (var response = await service.TransferAsync(issue.Object.ObjectId, winner))
            {
                _ = await service.ReadCommitAsync(response);
            }
            var sourceRegister = SamladRegisterHarness.PostgreSql(source.ApplicationConnectionString, network, service.RegisterKey);
            var oldProof = await SamladRegisterHarness.CreateProofAsync(sourceRegister, issue.Object.ObjectId, service.Exporter);

            await targetCluster.InitializeAsync();
            targetStarted = true;
            targetDatabase = await SamladPostgreSql.CreateEmptyDatabaseAsync(targetCluster);
            await SamladPostgreSql.RestoreBackupAsync(targetCluster, targetDatabase, backupPath);
            var restored = SamladRegisterHarness.PostgreSql(
                targetCluster.ConnectionString(targetDatabase, application: true), network, service.RegisterKey);
            var oldReceiptError = await Assert.ThrowsAsync<RegisterException>(() =>
                restored.GetReceipt(issue.Object.ObjectId, winner.Event.EventHash));
            Assert.Equal(RegisterErrorCodes.NotFound, oldReceiptError.ErrorCode);
            var competitor = service.Transfer(issue.Object, initialHead, service.OwnerA, service.OwnerC, "p11-fork-pg-competitor");
            _ = await restored.Transfer(competitor);
            var currentProof = await SamladRegisterHarness.CreateProofAsync(restored, issue.Object.ObjectId, service.Exporter);

            Assert.Equal([issue.Event.EventHash, competitor.Event.EventHash], currentProof.History.Select(item => item.EventHash).ToArray());
            Assert.DoesNotContain(currentProof.Receipts, item => item.EventHash == winner.Event.EventHash);
            Assert.Equal(competitor.Event.EventHash, currentProof.Head.EventHash);
            Assert.True(VdoProofCrypto.Verify(oldProof, service.Archive).IsValid);
            Assert.True(VdoProofCrypto.Verify(currentProof, service.Archive).IsValid);
        }
        finally
        {
            if (targetStarted)
            {
                if (targetDatabase is not null)
                {
                    await SamladPostgreSql.DropDatabaseAsync(targetCluster, targetDatabase);
                }
                await targetCluster.DisposeAsync();
            }
            else
            {
                await targetCluster.DisposeAsync();
            }
            await sourceCluster.DisposeAsync();
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    [Trait("KraverScooterCoinSim", "true")]
    [Trait("Acceptansrad", "P11-FORK")]
    public async Task P11ForkScooterCoinCompetingReorgIsNotExportedOrReplayedAsCurrent()
    {
        await using var service = await SamladServiceHarness.StartAsync("scootercoin");
        var flow = await SamladServiceFlow.IssueAndTransferAsync(service, "p11-fork-scooter");
        var register = service.Application.Services.GetRequiredService<ScooterCoinRegister>();
        var oldProof = await SamladRegisterHarness.CreateProofAsync(register, flow.Issue.Object.ObjectId, service.Exporter);
        var issueReceipt = await register.GetReceipt(flow.Issue.Object.ObjectId, flow.Issue.Event.EventHash);
        var winnerReceipt = await register.GetReceipt(flow.Issue.Object.ObjectId, flow.Transfer.Event.EventHash);
        var competitor = service.Transfer(
            flow.Issue.Object, flow.InitialHead, service.OwnerA, service.OwnerC, "p11-fork-scooter-competitor");

        service.ScooterCoinChain().ReorgToCompetingTransfer(issueReceipt, winnerReceipt, competitor);

        Assert.Equal(
            FinalityStatus.Reorged,
            (await register.GetReceipt(flow.Issue.Object.ObjectId, flow.Transfer.Event.EventHash)).Status);
        var error = await Assert.ThrowsAsync<RegisterException>(() => register.GetHead(flow.Issue.Object.ObjectId));
        Assert.Equal(RegisterErrorCodes.NotFinal, error.ErrorCode);
        var history = await register.GetHistory(flow.Issue.Object.ObjectId, -1, 10);
        Assert.Equal(flow.Issue.Event.EventHash, Assert.Single(history.Events).EventHash);
        var replay = await register.Replay(null, 10);
        Assert.Equal(flow.Issue.Event.EventHash, Assert.Single(replay.Entries).Event.EventHash);
        Assert.True(VdoProofCrypto.Verify(oldProof, service.Archive).IsValid);
    }
}
