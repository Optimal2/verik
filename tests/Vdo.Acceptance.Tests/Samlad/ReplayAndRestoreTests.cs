// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using Vdo.Core;
using Vdo.Register.Abstractions;
using Vdo.Register.PostgreSql;
using Vdo.Register.PostgreSql.Tests;

namespace Vdo.Acceptance.Tests.Samlad;

public sealed class ReplayAndRestoreTests
{
    [PostgreSqlBackupFact]
    [Trait("KraverPostgres", "true")]
    [Trait("Acceptansrad", "A-RESTORE")]
    public async Task ARestoreBackupIntoEmptyInstancePreservesHeadAndIdempotency()
    {
        await RunRestoreDrillAsync("a-restore", independentRestores: false);
    }

    [PostgreSqlBackupFact]
    [Trait("KraverPostgres", "true")]
    [Trait("Acceptansrad", "P11-RESTORE")]
    public async Task P11RestoreTwoEmptyInstancesPreserveObjectEventHeadAndReceiptHashes()
    {
        await RunRestoreDrillAsync("p11-restore", independentRestores: true);
    }

    internal static async Task RunReplayComparisonAsync(string keyPrefix, PostgreSqlClusterFixture sharedCluster)
    {
        await SamladPostgreSql.RunDatabaseAsync(sharedCluster, async (cluster, source) =>
        {
            var network = Guid.NewGuid().ToString("D");
            await using var service = await SamladServiceHarness.StartAsync(
                "postgresql", source.ApplicationConnectionString, network);
            var flow = await SamladServiceFlow.IssueAndTransferAsync(service, keyPrefix + "-source");
            var proofBytes = await service.ProofBytesAsync(flow.Issue.Object.ObjectId);
            var proof = VdoJson.DeserializeProof(proofBytes);
            await using var first = await PostgreSqlTestDatabase.CreateAsync(cluster);
            await using var second = await PostgreSqlTestDatabase.CreateAsync(cluster);
            var firstRegister = SamladRegisterHarness.PostgreSql(first.ApplicationConnectionString, network, service.RegisterKey);
            var secondRegister = SamladRegisterHarness.PostgreSql(second.ApplicationConnectionString, network, service.RegisterKey);

            await SamladRegisterHarness.ReplayProofTwiceAsync(firstRegister, proof, keyPrefix + "-first");
            await SamladRegisterHarness.ReplayProofTwiceAsync(secondRegister, proof, keyPrefix + "-second");
            var firstDigest = await SamladRegisterHarness.DigestAsync(firstRegister, flow.Issue.Object.ObjectId);
            var secondDigest = await SamladRegisterHarness.DigestAsync(secondRegister, flow.Issue.Object.ObjectId);

            Assert.Equal(firstDigest.Digest, secondDigest.Digest);
            Assert.Equal(firstDigest.ObjectHash, secondDigest.ObjectHash);
            Assert.Equal(firstDigest.EventHashes, secondDigest.EventHashes);
            Assert.Equal(firstDigest.Head, secondDigest.Head);
            Assert.Equal(firstDigest.ReplayEventHashes, secondDigest.ReplayEventHashes);
            Assert.Equal(2, firstDigest.EventHashes.Count);
            Assert.Equal(2, await SamladPostgreSql.CountEventsAsync(cluster, first.DatabaseName));
            Assert.Equal(2, await SamladPostgreSql.CountEventsAsync(cluster, second.DatabaseName));

            var firstError = await InvalidBranchErrorAsync(firstRegister, service, flow, keyPrefix + "-first-invalid");
            var secondError = await InvalidBranchErrorAsync(secondRegister, service, flow, keyPrefix + "-second-invalid");
            Assert.Equal(firstError.ErrorCode, secondError.ErrorCode);
            Assert.Equal(RegisterErrorCodes.ConflictingTransfer, firstError.ErrorCode);
            Assert.Equal(firstDigest.Digest, (await SamladRegisterHarness.DigestAsync(firstRegister, flow.Issue.Object.ObjectId)).Digest);
            Assert.Equal(secondDigest.Digest, (await SamladRegisterHarness.DigestAsync(secondRegister, flow.Issue.Object.ObjectId)).Digest);
        });
    }

    private static async Task<RegisterException> InvalidBranchErrorAsync(
        PostgreSqlRegister register,
        SamladServiceHarness service,
        IssuedAndTransferred flow,
        string key)
    {
        var invalid = service.Transfer(flow.Issue.Object, flow.InitialHead, service.OwnerA, service.OwnerC, key);
        return await Assert.ThrowsAsync<RegisterException>(() => register.Transfer(invalid));
    }

    private static async Task RunRestoreDrillAsync(string keyPrefix, bool independentRestores)
    {
        var scratch = Environment.GetEnvironmentVariable("VERIK_TEST_SCRATCH") ?? Path.GetTempPath();
        var directory = Path.Combine(scratch, $"vdo-p11-restore-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var backupPath = Path.Combine(directory, "vdo.backup");
        var sourceCluster = new PostgreSqlClusterFixture();
        await sourceCluster.InitializeAsync();
        var targetCluster = new PostgreSqlClusterFixture();
        var sourceStopped = false;
        var targetStarted = false;
        var targetDatabases = new List<string>();
        try
        {
            var source = await PostgreSqlTestDatabase.CreateAsync(sourceCluster);
            var network = Guid.NewGuid().ToString("D");
            await using var service = await SamladServiceHarness.StartAsync(
                "postgresql", source.ApplicationConnectionString, network);
            var flow = await SamladServiceFlow.IssueAndTransferAsync(service, keyPrefix);
            var sourceRegister = SamladRegisterHarness.PostgreSql(source.ApplicationConnectionString, network, service.RegisterKey);
            var expected = await SamladRegisterHarness.DigestAsync(sourceRegister, flow.Issue.Object.ObjectId);
            await SamladPostgreSql.BackupAsync(sourceCluster, source.DatabaseName, backupPath);
            await service.StopAsync();
            await sourceCluster.DisposeAsync();
            sourceStopped = true;

            await targetCluster.InitializeAsync();
            targetStarted = true;
            var restoreCount = independentRestores ? 2 : 1;
            for (var index = 0; index < restoreCount; index++)
            {
                var empty = await SamladPostgreSql.CreateEmptyDatabaseAsync(targetCluster);
                targetDatabases.Add(empty);
                await SamladPostgreSql.RestoreBackupAsync(targetCluster, empty, backupPath);
                var restored = SamladRegisterHarness.PostgreSql(
                    targetCluster.ConnectionString(empty, application: true), network, service.RegisterKey);
                var actual = await SamladRegisterHarness.DigestAsync(restored, flow.Issue.Object.ObjectId);
                Assert.Equal(expected.Digest, actual.Digest);
                Assert.Equal(expected.ObjectHash, actual.ObjectHash);
                Assert.Equal(expected.EventHashes, actual.EventHashes);
                Assert.Equal(expected.Head, actual.Head);
                Assert.Equal(expected.ReplayEventHashes, actual.ReplayEventHashes);

                var repeated = await restored.Transfer(flow.Transfer);
                Assert.Equal(flow.TransferResult.EventHash, repeated.EventHash);
                Assert.Equal(FinalityStatus.Final, repeated.Status);
                Assert.Equal(2, await SamladPostgreSql.CountEventsAsync(targetCluster, empty));
                Assert.Equal(actual.Digest, (await SamladRegisterHarness.DigestAsync(restored, flow.Issue.Object.ObjectId)).Digest);
            }
        }
        finally
        {
            if (!sourceStopped)
            {
                await sourceCluster.DisposeAsync();
            }
            if (targetStarted)
            {
                foreach (var database in targetDatabases)
                {
                    await SamladPostgreSql.DropDatabaseAsync(targetCluster, database);
                }
                await targetCluster.DisposeAsync();
            }
            else
            {
                await targetCluster.DisposeAsync();
            }
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }
}
