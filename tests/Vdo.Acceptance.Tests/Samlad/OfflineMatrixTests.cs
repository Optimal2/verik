// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text.Json;

namespace Vdo.Acceptance.Tests.Samlad;

public sealed class OfflineMatrixTests
{
    [PostgreSqlFact]
    [Trait("KraverPostgres", "true")]
    [Trait("Acceptansrad", "A-OFFLINE")]
    public async Task AOfflineRealCliVerifiesAfterServiceAndPostgreSqlStop()
    {
        await SamladPostgreSql.RunAsync(async (cluster, database) =>
        {
            var network = Guid.NewGuid().ToString("D");
            await using var service = await SamladServiceHarness.StartAsync(
                "postgresql", database.ApplicationConnectionString, network);
            var flow = await SamladServiceFlow.IssueAndTransferAsync(service, "a-offline");
            var proofBytes = await service.ProofBytesAsync(flow.Issue.Object.ObjectId);

            await service.StopAsync();
            await cluster.DisposeAsync();
            var verified = await service.VerifyOfflineAsync(proofBytes, "a-offline");

            Assert.True(verified.ExitCode == 0, verified.StandardOutput + verified.StandardError);
            Assert.Equal(string.Empty, verified.StandardError);
            using var document = JsonDocument.Parse(verified.StandardOutput);
            Assert.Equal("VALID_AS_EXPORTED", document.RootElement.GetProperty("result").GetString());
            Assert.Equal("active", document.RootElement.GetProperty("state").GetString());
            Assert.Equal(1, document.RootElement.GetProperty("head_sequence").GetInt64());
            Assert.False(document.RootElement.GetProperty("current_register_state_checked").GetBoolean());
            Assert.Contains("exporttiden", document.RootElement.GetProperty("historical_notice").GetString(), StringComparison.Ordinal);
        }, clusterStopsDuringBody: true);
    }
}
