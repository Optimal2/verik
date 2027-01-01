// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Vdo.Core;
using Vdo.Crypto;
using Vdo.Register.Fabric;
using Vdo.Register.PostgreSql;
using Vdo.Register.PostgreSql.Tests;
using Vdo.Register.ScooterCoin;

namespace Vdo.Service.Tests;

public sealed class ServiceAdapterTests
{
    [Fact]
    public async Task ScooterCoin_http_export_verifies_with_real_cli_after_service_and_simulator_stop()
    {
        using var directory = new TemporaryTestDirectory();
        await using var fixture = new ServiceFixture(adapter: "scootercoin");
        var proof = await ExerciseFinalFlowAsync(fixture, transferCount: 2);
        var proofBytes = VdoJson.SerializeProof(proof);
        var proofPath = directory.File("scootercoin-adapter.vdo-proof.json");
        await File.WriteAllBytesAsync(proofPath, proofBytes);
        var sabotagedPath = directory.File("scootercoin-adapter-missing-middle.vdo-proof.json");
        var sabotaged = RemoveMiddleReceiptAndResign(proof, fixture.Exporter);
        await File.WriteAllBytesAsync(sabotagedPath, VdoJson.SerializeProof(sabotaged));

        await fixture.StopHostAsync();

        var valid = await OfflineCliProcess.RunAsync(proofPath, fixture.TrustPath);
        Assert.True(valid.ExitCode == 0, valid.StandardOutput + valid.StandardError);
        Assert.Equal(string.Empty, valid.StandardError);
        using var document = JsonDocument.Parse(valid.StandardOutput);
        Assert.Equal("VALID_AS_EXPORTED", document.RootElement.GetProperty("result").GetString());
        var checks = document.RootElement.GetProperty("anchor_checks").EnumerateArray().ToArray();
        Assert.Equal(3, checks.Length);
        Assert.Equal([0L, 1L, 2L], checks.Select(check => check.GetProperty("sequence").GetInt64()).ToArray());
        Assert.All(checks, check => Assert.True(check.GetProperty("previous_output_link_valid").GetBoolean()));
        Assert.False(document.RootElement.GetProperty("current_best_chain_checked").GetBoolean());
        var invalid = await OfflineCliProcess.RunAsync(sabotagedPath, fixture.TrustPath);
        Assert.Equal(22, invalid.ExitCode);
        using var invalidDocument = JsonDocument.Parse(invalid.StandardOutput);
        Assert.Equal("receipt_event_mismatch", invalidDocument.RootElement.GetProperty("error_code").GetString());
        Assert.DoesNotContain("VALID_AS_EXPORTED", invalid.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Fabric_selection_runs_issue_transfer_and_export_through_the_simulator_gateway()
    {
        await using var fixture = new ServiceFixture(adapter: "fabric");
        var proof = await ExerciseFinalFlowAsync(fixture);

        var receipt = Assert.Single(proof.Receipts);
        Assert.Equal("fabric", receipt.Track);
        Assert.Equal(fixture.Network, receipt.Network);
        Assert.Equal(ServiceFixture.FabricChannel, receipt.Details.GetProperty("channel_id").GetString());
        Assert.Equal(ServiceFixture.FabricGenesis, receipt.Details.GetProperty("genesis_hash").GetString());
        Assert.Equal(ServiceFixture.FabricPackage, receipt.Details.GetProperty("package_id").GetString());
        Assert.Equal("VALID", receipt.Details.GetProperty("validation_code").GetString());
        Assert.IsType<SimulatedFabricGateway>(fixture.Factory.Services.GetRequiredService<IFabricGateway>());
        using var registerResponse = await fixture.Client.GetAsync("/v1/register");
        var descriptor = await registerResponse.Content.ReadJsonAsync<RegisterDescriptor>();
        Assert.Equal("fabric", descriptor.Adapter);
        Assert.Equal(fixture.Network, descriptor.Network);
        Assert.False(descriptor.Persistent);
    }

    [PostgreSqlFact]
    public async Task PostgreSql_selection_runs_the_final_http_flow_and_verifies_offline_after_cluster_shutdown()
    {
        var cluster = new PostgreSqlClusterFixture();
        await cluster.InitializeAsync();
        var clusterDisposed = false;
        PostgreSqlTestDatabase? database = null;
        using var directory = new TemporaryTestDirectory();
        try
        {
            database = await PostgreSqlTestDatabase.CreateAsync(cluster);
            await using var fixture = new ServiceFixture(adapter: "postgresql", connectionString: database.ApplicationConnectionString);
            var proof = await ExerciseFinalFlowAsync(fixture);
            var proofBytes = VdoJson.SerializeProof(proof);
            var proofPath = directory.File("postgresql-adapter.vdo-proof.json");
            await File.WriteAllBytesAsync(proofPath, proofBytes);
            var sabotagedPath = directory.File("postgresql-adapter-sabotaged.vdo-proof.json");
            var sabotaged = JsonNode.Parse(proofBytes)!.AsObject();
            sabotaged["object"]!["claims"]!["course"] = "P07-SABOTAGED";
            await File.WriteAllBytesAsync(sabotagedPath, JsonSerializer.SerializeToUtf8Bytes(sabotaged));

            await fixture.StopHostAsync();
            await database.DisposeAsync();
            database = null;
            await cluster.DisposeAsync();
            clusterDisposed = true;

            var valid = await OfflineCliProcess.RunAsync(proofPath, fixture.TrustPath);
            Assert.True(valid.ExitCode == 0, valid.StandardOutput + valid.StandardError);
            Assert.Contains("VALID_AS_EXPORTED", valid.StandardOutput, StringComparison.Ordinal);
            var invalid = await OfflineCliProcess.RunAsync(sabotagedPath, fixture.TrustPath);
            Assert.NotEqual(0, invalid.ExitCode);
            Assert.DoesNotContain("VALID_AS_EXPORTED", invalid.StandardOutput, StringComparison.Ordinal);
        }
        finally
        {
            try
            {
                if (database is not null)
                {
                    await database.DisposeAsync();
                }
            }
            finally
            {
                if (!clusterDisposed)
                {
                    await cluster.DisposeAsync();
                }
            }
        }
    }

    [PostgreSqlFact]
    [Trait("KraverScooterCoinSim", "true")]
    public async Task PostgreSql_scootercoin_anchoring_exports_every_event_and_verifies_after_shutdown()
    {
        var cluster = new PostgreSqlClusterFixture();
        await cluster.InitializeAsync();
        var clusterDisposed = false;
        PostgreSqlTestDatabase? database = null;
        using var directory = new TemporaryTestDirectory();
        try
        {
            database = await PostgreSqlTestDatabase.CreateAsync(cluster);
            await using var fixture = new ServiceFixture(
                adapter: "postgresql",
                connectionString: database.ApplicationConnectionString,
                additionalConfiguration: new Dictionary<string, string?>
                {
                    ["Register:PostgreSql:Anchoring:Enabled"] = "true",
                    ["Register:PostgreSql:Anchoring:PollIntervalMilliseconds"] = "100",
                });
            var issue = fixture.Issue("anchored-service-issue");
            using (var response = await fixture.IssueAsync(issue))
            {
                Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            }

            var transfer = fixture.Transfer(
                issue.Object, await fixture.HeadAsync(issue.Object.ObjectId), fixture.OwnerA, fixture.OwnerB,
                "anchored-service-transfer");
            using (var response = await fixture.TransferAsync(issue.Object.ObjectId, transfer))
            {
                Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            }

            var runtime = fixture.Factory.Services.GetRequiredService<PostgreSqlAnchoringRuntime>();
            var anchored = await runtime.RunOnceAsync();
            Assert.Equal("final", anchored.State);
            using var proofResponse = await fixture.Client.GetAsync($"/v1/objects/{issue.Object.ObjectId:D}/proof");
            Assert.Equal(HttpStatusCode.OK, proofResponse.StatusCode);
            var proofBytes = await proofResponse.Content.ReadAsByteArrayAsync();
            var proof = VdoJson.DeserializeProof(proofBytes);
            Assert.Equal(3, proof.Receipts.Count);
            Assert.Equal(1, proof.Receipts.Count(item => item.Role == "authoritative"));
            Assert.Equal(2, proof.Receipts.Count(item =>
                item.ProtocolVersion == ScooterCoinBatchAnchor.PostgreSqlReceiptProtocol && item.Status == "final"));
            Assert.True(VdoProofCrypto.Verify(proof, fixture.Archive).IsValid);
            var proofPath = directory.File("postgresql-anchored-service.vdo-proof.json");
            await File.WriteAllBytesAsync(proofPath, proofBytes);

            await fixture.StopHostAsync();
            await database.DisposeAsync();
            database = null;
            await cluster.DisposeAsync();
            clusterDisposed = true;

            var valid = await OfflineCliProcess.RunAsync(proofPath, fixture.TrustPath);
            Assert.True(valid.ExitCode == 0, valid.StandardOutput + valid.StandardError);
            using var document = JsonDocument.Parse(valid.StandardOutput);
            Assert.Equal("VALID_AS_EXPORTED", document.RootElement.GetProperty("result").GetString());
            Assert.Equal(2, document.RootElement.GetProperty("anchor_checks").GetArrayLength());
            Assert.False(document.RootElement.GetProperty("current_best_chain_checked").GetBoolean());
        }
        finally
        {
            if (database is not null)
            {
                await database.DisposeAsync();
            }
            if (!clusterDisposed)
            {
                await cluster.DisposeAsync();
            }
        }
    }

    [PostgreSqlFact]
    [Trait("KraverScooterCoinSim", "true")]
    public async Task PostgreSql_simulator_anchoring_with_depth_two_reaches_final_and_anchors_later_events()
    {
        var cluster = new PostgreSqlClusterFixture();
        await cluster.InitializeAsync();
        PostgreSqlTestDatabase? database = null;
        try
        {
            database = await PostgreSqlTestDatabase.CreateAsync(cluster);
            await using var fixture = new ServiceFixture(
                adapter: "postgresql",
                connectionString: database.ApplicationConnectionString,
                additionalConfiguration: new Dictionary<string, string?>
                {
                    ["Register:PostgreSql:Anchoring:Enabled"] = "true",
                    ["Register:PostgreSql:Anchoring:Backend"] = "simulator",
                    ["Register:PostgreSql:Anchoring:RequiredConfirmationDepth"] = "2",
                    ["Register:PostgreSql:Anchoring:PollIntervalMilliseconds"] = "100",
                });
            var runtime = fixture.Factory.Services.GetRequiredService<PostgreSqlAnchoringRuntime>();
            var issue = fixture.Issue("anchored-depth-two-issue");
            using (var response = await fixture.IssueAsync(issue))
            {
                Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            }

            var first = await RunUntilFinalAsync(runtime);
            var transfer = fixture.Transfer(
                issue.Object, await fixture.HeadAsync(issue.Object.ObjectId), fixture.OwnerA, fixture.OwnerB,
                "anchored-depth-two-transfer");
            using (var response = await fixture.TransferAsync(issue.Object.ObjectId, transfer))
            {
                Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            }

            var second = await RunUntilFinalAsync(runtime, first.BatchId);
            var receipts = await runtime.GetFinalReceiptsAsync(issue.Object.ObjectId);

            Assert.NotEqual(first.TransactionId, second.TransactionId);
            Assert.Equal(2, receipts.Count);
            Assert.All(receipts, receipt =>
            {
                Assert.Equal("final", receipt.Status);
                Assert.Equal(2, receipt.Details.GetProperty("required_confirmation_depth").GetInt32());
                Assert.True(receipt.Details.GetProperty("confirmation_depth").GetInt32() >= 2);
            });
            await fixture.StopHostAsync();
        }
        finally
        {
            if (database is not null)
            {
                await database.DisposeAsync();
            }

            await cluster.DisposeAsync();
        }
    }

    private static async Task<PostgreSqlAnchorRunResult> RunUntilFinalAsync(
        PostgreSqlAnchoringRuntime runtime,
        Guid? previousBatchId = null)
    {
        // Bounded: before the simulator advanced on poll this stayed pending in every iteration.
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var result = await runtime.RunOnceAsync();
            if (result.State == "final" && result.BatchId is not null && result.BatchId != previousBatchId)
            {
                return result;
            }
        }

        throw new Xunit.Sdk.XunitException("The simulator-backed anchor batch never reached final.");
    }

    private static async Task<VdoProof> ExerciseFinalFlowAsync(ServiceFixture fixture, int transferCount = 1)
    {
        var issue = fixture.Issue("adapter-" + fixture.Adapter + "-issue");
        using (var response = await fixture.IssueAsync(issue))
        {
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var result = await response.Content.ReadCommitAsync();
            Assert.Equal(fixture.Track, result.Receipt.Track);
            Assert.Equal(fixture.Protocol, result.Receipt.ProtocolVersion);
        }

        for (var index = 0; index < transferCount; index++)
        {
            var head = await fixture.HeadAsync(issue.Object.ObjectId);
            var actor = index == 0 ? fixture.OwnerA : fixture.OwnerB;
            var recipient = index == 0 ? fixture.OwnerB : fixture.OwnerC;
            var transfer = fixture.Transfer(issue.Object, head, actor, recipient, $"adapter-{fixture.Adapter}-transfer-{index + 1}");
            using var response = await fixture.TransferAsync(issue.Object.ObjectId, transfer);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        }

        using var proofResponse = await fixture.Client.GetAsync($"/v1/objects/{issue.Object.ObjectId:D}/proof");
        Assert.Equal(HttpStatusCode.OK, proofResponse.StatusCode);
        var proof = VdoJson.DeserializeProof(await proofResponse.Content.ReadAsByteArrayAsync());
        Assert.Equal(transferCount + 1, proof.History.Count);
        Assert.Equal(transferCount == 2 ? fixture.OwnerC.Public : fixture.OwnerB.Public, proof.Head.Owner);
        Assert.Equal(fixture.Adapter == "scootercoin" ? proof.History.Count : 1, proof.Receipts.Count);
        if (fixture.Adapter == "scootercoin")
        {
            Assert.Equal(proof.History.Select(item => item.Sequence), proof.Receipts.Select(item => item.Sequence));
            Assert.Equal(proof.History.Select(item => item.EventHash), proof.Receipts.Select(item => item.EventHash));
        }

        var verification = VdoProofCrypto.Verify(proof, fixture.Archive);
        Assert.True(verification.IsValid, verification.Message);
        return proof;
    }

    private static VdoProof RemoveMiddleReceiptAndResign(VdoProof proof, SyntheticKey exporter)
    {
        var changed = proof with { Receipts = proof.Receipts.Where(receipt => receipt.Sequence != 1).ToArray() };
        var unsigned = changed with
        {
            ProofHash = Base64Url.Encode(new byte[32]),
            ProofSignature = new Signature(exporter.Public.Suite, exporter.Public.KeyId, Base64Url.Encode(new byte[64])),
        };
        var withHash = unsigned with { ProofHash = Base64Url.Encode(HashBindings.ComputeProofHash(unsigned)) };
        return withHash with { ProofSignature = new VdoSigner().SignProof(withHash, exporter.PrivateKey) };
    }

    private sealed record RegisterDescriptor(string Adapter, string Network, bool Persistent);
}

public sealed class PostgreSqlFactAttribute : FactAttribute
{
    public PostgreSqlFactAttribute()
    {
        if (!HasBinaries())
        {
            Skip = "Local PostgreSQL service test requires initdb and pg_ctl. Set VDO_PG_BIN to their local bin directory; no existing server is used.";
        }
    }

    private static bool HasBinaries()
    {
        var configured = Environment.GetEnvironmentVariable("VDO_PG_BIN");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Contains(configured);
        }

        if (OperatingSystem.IsWindows())
        {
            return Contains(@"C:\Program Files\PostgreSQL\18\bin");
        }

        return (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(Contains);
    }

    private static bool Contains(string directory)
    {
        var suffix = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
        return File.Exists(Path.Combine(directory, "initdb" + suffix)) && File.Exists(Path.Combine(directory, "pg_ctl" + suffix));
    }
}
