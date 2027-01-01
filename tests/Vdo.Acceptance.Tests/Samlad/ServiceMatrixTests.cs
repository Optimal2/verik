// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vdo.Core;
using Vdo.Crypto;
using Vdo.Register.Abstractions;
using Vdo.Service.Tests;
using Xunit.Sdk;

namespace Vdo.Acceptance.Tests.Samlad;

public sealed class ServiceMatrixTests(SamladPostgreSqlClusterFixture fixture) : IClassFixture<SamladPostgreSqlClusterFixture>
{
    [PostgreSqlFact]
    [Trait("KraverPostgres", "true")]
    [Trait("Acceptansrad", "A-ISSUE")]
    public async Task AIssuePostgreSqlServiceIssueIsFinalAndVerifiable()
    {
        await SamladPostgreSql.RunDatabaseAsync(fixture.Cluster, async (_, database) =>
        {
            var network = Guid.NewGuid().ToString("D");
            await using var service = await SamladServiceHarness.StartAsync(
                "postgresql", database.ApplicationConnectionString, network);
            var issue = await SamladServiceFlow.IssueOnlyAsync(service, "a-issue");
            var head = await service.HeadAsync(issue.Object.ObjectId);
            var history = await service.HistoryAsync(issue.Object.ObjectId);

            Assert.Equal(FinalityStatus.Final, head.ReceiptStatus);
            Assert.Equal(VdoConstants.ObjectFormat, issue.Object.Format);
            Assert.Equal(0, head.Sequence);
            Assert.Equal(issue.Event.EventHash, head.EventHash);
            Assert.Equal("issue", Assert.Single(history).Operation);
            var objectHash = Base64Url.Encode(HashBindings.ComputeObjectHash(issue.Object));
            Assert.Equal(objectHash, issue.Event.ObjectHash);
            Assert.True(new VdoVerifier().VerifyObjectHash(
                Base64Url.DecodeHash(objectHash), issue.Object.Issuer, issue.Object.IssuerSignature).IsValid);
        });
    }

    [PostgreSqlFact]
    [Trait("KraverPostgres", "true")]
    [Trait("Acceptansrad", "A-TRANSFER")]
    public async Task ATransferPostgreSqlServiceMovesOwnerAndRejectsOldHead()
    {
        await SamladPostgreSql.RunDatabaseAsync(fixture.Cluster, async (_, database) =>
        {
            var network = Guid.NewGuid().ToString("D");
            await using var service = await SamladServiceHarness.StartAsync(
                "postgresql", database.ApplicationConnectionString, network);
            var flow = await SamladServiceFlow.IssueAndTransferAsync(service, "a-transfer");

            Assert.Equal(FinalityStatus.Final, flow.TransferResult.Status);
            Assert.Equal(1, flow.FinalHead.Sequence);
            Assert.Equal(service.OwnerB.Public, flow.FinalHead.Owner);
            Assert.Equal(["issue", "transfer"], (await service.HistoryAsync(flow.Issue.Object.ObjectId)).Select(item => item.Operation).ToArray());

            var stale = service.Transfer(
                flow.Issue.Object, flow.InitialHead, service.OwnerA, service.OwnerC, "a-transfer-stale");
            using var rejected = await service.TransferAsync(flow.Issue.Object.ObjectId, stale);
            Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
            var problem = await rejected.Content.ReadProblemAsync();
            Assert.Equal(RegisterErrorCodes.ConflictingTransfer, problem.GetProperty("code").GetString());
        });
    }

    [PostgreSqlFact]
    [Trait("KraverPostgres", "true")]
    [Trait("Acceptansrad", "A-EXPORT")]
    public async Task AExportPostgreSqlServiceExportsSignedFinalProof()
    {
        await SamladPostgreSql.RunDatabaseAsync(fixture.Cluster, async (_, database) =>
        {
            var network = Guid.NewGuid().ToString("D");
            await using var service = await SamladServiceHarness.StartAsync(
                "postgresql", database.ApplicationConnectionString, network);
            var flow = await SamladServiceFlow.IssueAndTransferAsync(service, "a-export");
            var proofBytes = await service.ProofBytesAsync(flow.Issue.Object.ObjectId);
            var proof = VdoJson.DeserializeProof(proofBytes);

            Assert.Equal(VdoConstants.ProofFormat, proof.Format);
            Assert.Equal(VdoJson.SerializeObject(flow.Issue.Object), VdoJson.SerializeObject(proof.Object));
            Assert.Equal(2, proof.History.Count);
            Assert.Equal(1, proof.Head.Sequence);
            Assert.Equal(flow.TransferResult.EventHash, proof.Head.EventHash);
            var receipt = Assert.Single(proof.Receipts);
            Assert.Equal("postgresql", receipt.Track);
            Assert.Equal("authoritative", receipt.Role);
            Assert.Equal(FinalityStatus.Final, receipt.Status);
            Assert.Equal(service.Exporter.Public, proof.Exporter);
            var verification = VdoProofCrypto.Verify(proof, service.Archive);
            Assert.True(verification.IsValid, verification.Message);
        });
    }

    [PostgreSqlFact]
    [Trait("KraverPostgres", "true")]
    [Trait("Acceptansrad", "A-TAMPER")]
    public async Task ATamperSixRealCliCopiesAreRejectedWithoutChangingOriginal()
    {
        await SamladPostgreSql.RunDatabaseAsync(fixture.Cluster, async (_, database) =>
        {
            var network = Guid.NewGuid().ToString("D");
            await using var service = await SamladServiceHarness.StartAsync(
                "postgresql", database.ApplicationConnectionString, network);
            var flow = await SamladServiceFlow.IssueAndTransferAsync(service, "a-tamper");
            var original = await service.ProofBytesAsync(flow.Issue.Object.ObjectId);
            var originalHash = SHA256.HashData(original);
            await service.StopAsync();
            var cases = new (string Name, Action<JsonObject> Change, string ErrorCode)[]
            {
                ("claim", root => root["object"]!["claims"]!["course"] = "DEMO-2", VdoErrorCodes.InvalidEvent),
                ("recipient", root => root["history"]![1]!["recipient"] = JsonNode.Parse(JsonSerializer.Serialize(service.OwnerC.Public, JsonOptions)), VdoErrorCodes.InvalidEvent),
                ("previous-hash", root => root["history"]![1]!["previous_hash"] = Base64Url.Encode(new byte[32]), VdoErrorCodes.InvalidEvent),
                ("event-hash", root => root["history"]![1]!["event_hash"] = Base64Url.Encode(new byte[32]), VdoErrorCodes.InvalidEvent),
                ("receipt", root => root["receipts"]![0]!["details"]!["isolation"] = "read committed", VdoErrorCodes.InvalidObject),
                ("proof-signature", root => root["proof_signature"]!["value"] = Base64Url.Encode(new byte[64]), VdoErrorCodes.InvalidSignature),
            };
            foreach (var testCase in cases)
            {
                var root = JsonNode.Parse(original)!.AsObject();
                testCase.Change(root);
                var tampered = JsonSerializer.SerializeToUtf8Bytes(root, IndentedJson);
                var result = await service.VerifyOfflineAsync(tampered, "a-tamper-" + testCase.Name);
                Assert.NotEqual(0, result.ExitCode);
                Assert.DoesNotContain("VALID_AS_EXPORTED", result.StandardOutput, StringComparison.Ordinal);
                using var document = JsonDocument.Parse(result.StandardOutput);
                Assert.Equal("INVALID", document.RootElement.GetProperty("result").GetString());
                Assert.Equal(testCase.ErrorCode, document.RootElement.GetProperty("error_code").GetString());
                Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("head_sequence").ValueKind);
            }

            Assert.Equal(originalHash, SHA256.HashData(original));
            var untouched = await service.VerifyOfflineAsync(original, "a-tamper-original");
            Assert.Equal(0, untouched.ExitCode);
        });
    }

    [PostgreSqlFact]
    [Trait("KraverPostgres", "true")]
    [Trait("Acceptansrad", "A-RACE")]
    public async Task ARaceTwoRealHttpTransfersHaveExactlyOneWinner()
    {
        await SamladPostgreSql.RunDatabaseAsync(fixture.Cluster, async (_, database) =>
        {
            var network = Guid.NewGuid().ToString("D");
            await using var service = await SamladServiceHarness.StartAsync(
                "postgresql", database.ApplicationConnectionString, network);
            var issue = await SamladServiceFlow.IssueOnlyAsync(service, "a-race");
            var head = await service.HeadAsync(issue.Object.ObjectId);
            var toB = service.Transfer(issue.Object, head, service.OwnerA, service.OwnerB, "a-race-b");
            var toC = service.Transfer(issue.Object, head, service.OwnerA, service.OwnerC, "a-race-c");
            using var barrier = new Barrier(2);

            async Task<(TransferCommand Command, HttpResponseMessage Response)> Run(TransferCommand command)
            {
                await Task.Yield();
                if (!barrier.SignalAndWait(TimeSpan.FromSeconds(30)))
                {
                    throw new XunitException("The real HTTP race barrier timed out.");
                }
                return (command, await service.TransferAsync(issue.Object.ObjectId, command));
            }

            var outcomes = await Task.WhenAll(Run(toB), Run(toC));
            foreach (var outcome in outcomes)
            {
                using var response = outcome.Response;
                if (response.StatusCode == HttpStatusCode.Created)
                {
                    var result = await response.Content.ReadCommitAsync();
                    Assert.Equal(outcome.Command.Event.EventHash, result.EventHash);
                }
                else
                {
                    Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
                    var problem = await response.Content.ReadProblemAsync();
                    Assert.Equal(RegisterErrorCodes.ConflictingTransfer, problem.GetProperty("code").GetString());
                }
            }

            Assert.Equal(1, outcomes.Count(item => item.Response.StatusCode == HttpStatusCode.Created));
            var history = await service.HistoryAsync(issue.Object.ObjectId);
            Assert.Equal(2, history.Count);
            var finalHead = await service.HeadAsync(issue.Object.ObjectId);
            Assert.Equal(history[^1].EventHash, finalHead.EventHash);
            Assert.True(finalHead.Owner == service.OwnerB.Public || finalHead.Owner == service.OwnerC.Public);
        });
    }

    [PostgreSqlFact]
    [Trait("KraverPostgres", "true")]
    [Trait("Acceptansrad", "A-REVOKE")]
    public async Task ARevokePostgreSqlServiceTerminatesHistoryAndExportsRevokedState()
    {
        await SamladPostgreSql.RunDatabaseAsync(fixture.Cluster, async (_, database) =>
        {
            var network = Guid.NewGuid().ToString("D");
            await using var service = await SamladServiceHarness.StartAsync(
                "postgresql", database.ApplicationConnectionString, network);
            var flow = await SamladServiceFlow.IssueAndTransferAsync(service, "a-revoke");
            var revoke = service.Revoke(flow.Issue.Object, flow.FinalHead, "a-revoke-revoke");
            using (var response = await service.RevokeAsync(flow.Issue.Object.ObjectId, revoke))
            {
                var result = await service.ReadCommitAsync(response);
                Assert.Equal(FinalityStatus.Final, result.Status);
                Assert.Equal(2, result.Sequence);
            }

            var head = await service.HeadAsync(flow.Issue.Object.ObjectId);
            Assert.Equal(ObjectState.Revoked, head.State);
            var after = service.Transfer(flow.Issue.Object, head, service.OwnerB, service.OwnerC, "a-revoke-after");
            using (var response = await service.TransferAsync(flow.Issue.Object.ObjectId, after))
            {
                Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
                var problem = await response.Content.ReadProblemAsync();
                Assert.Equal(RegisterErrorCodes.Revoked, problem.GetProperty("code").GetString());
            }

            var proof = VdoJson.DeserializeProof(await service.ProofBytesAsync(flow.Issue.Object.ObjectId));
            Assert.Equal(ObjectState.Revoked, proof.Head.State);
            Assert.Equal("revoke", proof.History[^1].Operation);
            Assert.Equal("demo_revoked", proof.History[^1].Reason!.Code);
        });
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };
}
