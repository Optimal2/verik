// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vdo.Core;
using Vdo.Crypto;
using Vdo.Register.Abstractions;

namespace Vdo.Service.Tests;

public sealed class ServiceApiTests
{
    [Fact]
    public async Task Issue_read_transfer_and_export_cover_the_final_memory_flow()
    {
        await using var fixture = new ServiceFixture();
        var issue = fixture.Issue("issue-final");
        using var issuedResponse = await fixture.IssueAsync(issue);
        Assert.Equal(HttpStatusCode.Created, issuedResponse.StatusCode);
        var issued = await issuedResponse.Content.ReadCommitAsync();
        Assert.Equal(FinalityStatus.Final, issued.Status);
        Assert.Equal(0, issued.Sequence);

        var stored = await fixture.ObjectAsync(issue.Object.ObjectId);
        Assert.Equal(VdoJson.SerializeObject(issue.Object), VdoJson.SerializeObject(stored.Object));
        var head = await fixture.HeadAsync(issue.Object.ObjectId);
        Assert.Equal(issue.Event.EventHash, head.EventHash);
        Assert.Equal(FinalityStatus.Final, head.ReceiptStatus);
        var transfer = fixture.Transfer(issue.Object, head, fixture.OwnerA, fixture.OwnerB, "transfer-final");
        using var transferredResponse = await fixture.TransferAsync(issue.Object.ObjectId, transfer);
        Assert.Equal(HttpStatusCode.Created, transferredResponse.StatusCode);
        Assert.Equal(1, (await transferredResponse.Content.ReadCommitAsync()).Sequence);
        Assert.Equal(fixture.OwnerB.Public, (await fixture.HeadAsync(issue.Object.ObjectId)).Owner);
        Assert.Equal(2, (await fixture.HistoryAsync(issue.Object.ObjectId)).Count);

        using var proofResponse = await fixture.Client.GetAsync($"/v1/objects/{issue.Object.ObjectId:D}/proof");
        Assert.Equal(HttpStatusCode.OK, proofResponse.StatusCode);
        var proof = VdoJson.DeserializeProof(await proofResponse.Content.ReadAsByteArrayAsync());
        _ = VdoProofValidator.ValidateStructureAndHashes(proof);
        var verification = VdoProofCrypto.Verify(proof, fixture.Archive);
        Assert.True(verification.IsValid, verification.Message);
        Assert.Equal(2, proof.History.Count);
        Assert.Equal(FinalityStatus.Final, Assert.Single(proof.Receipts).Status);
    }

    [Fact]
    public async Task Previous_owner_is_rejected_from_the_new_head()
    {
        await using var fixture = new ServiceFixture();
        var issue = fixture.Issue("old-owner-issue");
        using (var response = await fixture.IssueAsync(issue)) { Assert.Equal(HttpStatusCode.Created, response.StatusCode); }
        var first = fixture.Transfer(issue.Object, await fixture.HeadAsync(issue.Object.ObjectId), fixture.OwnerA, fixture.OwnerB, "old-owner-first");
        using (var response = await fixture.TransferAsync(issue.Object.ObjectId, first)) { Assert.Equal(HttpStatusCode.Created, response.StatusCode); }
        var second = fixture.Transfer(issue.Object, await fixture.HeadAsync(issue.Object.ObjectId), fixture.OwnerA, fixture.OwnerC, "old-owner-second");

        using var rejected = await fixture.TransferAsync(issue.Object.ObjectId, second);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.Equal("wrong_owner", (await rejected.Content.ReadProblemAsync()).GetProperty("code").GetString());
        Assert.Equal(2, (await fixture.HistoryAsync(issue.Object.ObjectId)).Count);
    }

    [Fact]
    public async Task Truly_concurrent_transfers_have_one_winner_and_one_conflict_and_export_only_the_winner()
    {
        await using var fixture = new ServiceFixture();
        var issue = fixture.Issue("race-issue");
        using (var response = await fixture.IssueAsync(issue)) { Assert.Equal(HttpStatusCode.Created, response.StatusCode); }
        var head = await fixture.HeadAsync(issue.Object.ObjectId);
        var first = fixture.Transfer(issue.Object, head, fixture.OwnerA, fixture.OwnerB, "race-b");
        var second = fixture.Transfer(issue.Object, head, fixture.OwnerA, fixture.OwnerC, "race-c");

        var responses = await Task.WhenAll(
            fixture.TransferAsync(issue.Object.ObjectId, first),
            fixture.TransferAsync(issue.Object.ObjectId, second));
        using (responses[0])
        using (responses[1])
        {
            Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Created);
            var loser = Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Conflict);
            Assert.Equal("conflicting_transfer", (await loser.Content.ReadProblemAsync()).GetProperty("code").GetString());
            var winner = responses.Single(response => response.StatusCode == HttpStatusCode.Created);
            var committed = await winner.Content.ReadCommitAsync();
            var history = await fixture.HistoryAsync(issue.Object.ObjectId);
            Assert.Equal(2, history.Count);
            Assert.Equal(committed.EventHash, history[^1].EventHash);
            using var proofResponse = await fixture.Client.GetAsync($"/v1/objects/{issue.Object.ObjectId:D}/proof");
            var proof = VdoJson.DeserializeProof(await proofResponse.Content.ReadAsByteArrayAsync());
            Assert.Equal(committed.EventHash, proof.Head.EventHash);
            Assert.DoesNotContain(proof.History, item => item.EventHash != issue.Event.EventHash && item.EventHash != committed.EventHash);
        }
    }

    [Fact]
    public async Task Revoke_is_terminal_and_later_transfer_returns_revoked()
    {
        await using var fixture = new ServiceFixture();
        var issue = fixture.Issue("revoke-issue");
        using (var response = await fixture.IssueAsync(issue)) { Assert.Equal(HttpStatusCode.Created, response.StatusCode); }
        var revoke = fixture.Revoke(issue.Object, await fixture.HeadAsync(issue.Object.ObjectId), "revoke-final");
        using (var response = await fixture.RevokeAsync(issue.Object.ObjectId, revoke)) { Assert.Equal(HttpStatusCode.Created, response.StatusCode); }
        Assert.Equal("revoked", (await fixture.HeadAsync(issue.Object.ObjectId)).State);
        var transfer = fixture.Transfer(issue.Object, await fixture.HeadAsync(issue.Object.ObjectId), fixture.OwnerA, fixture.OwnerB, "transfer-after-revoke");

        using var rejected = await fixture.TransferAsync(issue.Object.ObjectId, transfer);
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        Assert.Equal("revoked", (await rejected.Content.ReadProblemAsync()).GetProperty("code").GetString());
        using var proofResponse = await fixture.Client.GetAsync($"/v1/objects/{issue.Object.ObjectId:D}/proof");
        var proof = VdoJson.DeserializeProof(await proofResponse.Content.ReadAsByteArrayAsync());
        Assert.Equal("revoked", proof.Head.State);
        Assert.True(VdoProofCrypto.Verify(proof, fixture.Archive).IsValid);
    }

    [Theory]
    [InlineData(TestRegisterMode.Pending, "pending")]
    [InlineData(TestRegisterMode.Reorged, "reorged")]
    public async Task Pending_and_reorged_receipts_never_produce_a_proof(TestRegisterMode mode, string status)
    {
        await using var fixture = new ServiceFixture(mode);
        var issue = fixture.Issue("non-final-" + status);
        using (var response = await fixture.IssueAsync(issue))
        {
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            Assert.Equal(status, (await response.Content.ReadCommitAsync()).Status);
        }

        using var proof = await fixture.Client.GetAsync($"/v1/objects/{issue.Object.ObjectId:D}/proof");
        Assert.Equal(HttpStatusCode.Conflict, proof.StatusCode);
        var problem = await proof.Content.ReadProblemAsync();
        Assert.Equal("not_final", problem.GetProperty("code").GetString());
        Assert.Equal(status, problem.GetProperty("details").GetProperty("status").GetString());
    }

    [Fact]
    public async Task Idempotent_issue_and_transfer_retries_return_original_results_without_new_events()
    {
        await using var fixture = new ServiceFixture();
        var issue = fixture.Issue("idempotent-issue");
        using var firstIssue = await fixture.IssueAsync(issue);
        using var repeatedIssue = await fixture.IssueAsync(issue);
        var firstIssueResult = await firstIssue.Content.ReadCommitAsync();
        var repeatedIssueResult = await repeatedIssue.Content.ReadCommitAsync();
        Assert.Equal(firstIssueResult.EventHash, repeatedIssueResult.EventHash);
        Assert.Equal(firstIssueResult.Receipt.ReceiptHash, repeatedIssueResult.Receipt.ReceiptHash);
        var transfer = fixture.Transfer(issue.Object, await fixture.HeadAsync(issue.Object.ObjectId), fixture.OwnerA, fixture.OwnerB, "idempotent-transfer");
        using var firstTransfer = await fixture.TransferAsync(issue.Object.ObjectId, transfer);
        using var repeatedTransfer = await fixture.TransferAsync(issue.Object.ObjectId, transfer);
        var firstTransferResult = await firstTransfer.Content.ReadCommitAsync();
        var repeatedTransferResult = await repeatedTransfer.Content.ReadCommitAsync();
        Assert.Equal(firstTransferResult.EventHash, repeatedTransferResult.EventHash);
        Assert.Equal(firstTransferResult.Receipt.ReceiptHash, repeatedTransferResult.Receipt.ReceiptHash);
        Assert.Equal(2, (await fixture.HistoryAsync(issue.Object.ObjectId)).Count);

        var conflicting = fixture.Issue("idempotent-issue");
        using var conflict = await fixture.IssueAsync(conflicting);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal("idempotency_conflict", (await conflict.Content.ReadProblemAsync()).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Tampered_signature_is_unprocessable_and_never_reaches_the_register()
    {
        await using var fixture = new ServiceFixture(TestRegisterMode.Counting);
        var issue = fixture.Issue("tampered-signature");
        var signature = issue.Event.Signatures[0];
        var tampered = issue with
        {
            Event = issue.Event with { Signatures = [signature with { Value = Base64Url.Encode(new byte[64]) }] },
        };

        using var response = await fixture.IssueAsync(tampered);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("invalid_signature", (await response.Content.ReadProblemAsync()).GetProperty("code").GetString());
        Assert.Equal(0, fixture.Counting!.Issues);
    }

    [Fact]
    public async Task Untrusted_issuer_is_unprocessable_and_never_reaches_the_register()
    {
        await using var fixture = new ServiceFixture(TestRegisterMode.Counting);
        var issue = fixture.Issue("untrusted-issuer", issuer: SyntheticKey.Create());

        using var response = await fixture.IssueAsync(issue);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("invalid_signature", (await response.Content.ReadProblemAsync()).GetProperty("code").GetString());
        Assert.Equal(0, fixture.Counting!.Issues);
    }

    [Fact]
    public async Task Wrong_register_binding_is_unprocessable_and_never_reaches_the_register()
    {
        await using var fixture = new ServiceFixture(TestRegisterMode.Counting);
        var issue = fixture.Issue("wrong-register", network: "another-synthetic-network");

        using var response = await fixture.IssueAsync(issue);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("invalid_object", (await response.Content.ReadProblemAsync()).GetProperty("code").GetString());
        Assert.Equal(0, fixture.Counting!.Issues);
    }

    [Fact]
    public async Task Malformed_duplicate_and_oversized_bodies_have_bounded_problem_details()
    {
        await using var fixture = new ServiceFixture();
        var bodies = new[]
        {
            Encoding.UTF8.GetBytes("{not-json"),
            Encoding.UTF8.GetBytes("{\"object\":null,\"object\":null,\"event\":null}"),
        };
        foreach (var body in bodies)
        {
            using var request = PostRaw(body);
            using var response = await fixture.Client.SendAsync(request);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("invalid_object", (await response.Content.ReadProblemAsync()).GetProperty("code").GetString());
        }

        using var oversizedRequest = PostRaw(new byte[16 * 1024 * 1024 + 1]);
        using var oversized = await fixture.Client.SendAsync(oversizedRequest);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversized.StatusCode);
        Assert.Equal("invalid_object", (await oversized.Content.ReadProblemAsync()).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Health_is_anonymous_register_is_visible_and_development_authentication_is_required()
    {
        await using var fixture = new ServiceFixture();
        using (var health = await fixture.Client.GetAsync("/health")) { Assert.Equal(HttpStatusCode.OK, health.StatusCode); }
        // TestServer does not expose a network socket; a separate client has no development credential.
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/register");
        using var unauthenticated = await fixture.Factory.CreateClient().SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        Assert.Equal("policy_denied", (await unauthenticated.Content.ReadProblemAsync()).GetProperty("code").GetString());
        using var response = await fixture.Client.GetAsync("/v1/register");
        var register = await response.Content.ReadJsonAsync<RegisterResponse>();
        Assert.Equal("memory", register.Adapter);
        Assert.Equal(fixture.Network, register.Network);
        Assert.False(register.Persistent);
        Assert.Contains("Immediate", register.FinalityRule, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Health_rejects_unexpected_query_fields()
    {
        await using var fixture = new ServiceFixture();

        using var response = await fixture.Client.GetAsync("/health?unknown=1");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_object", (await response.Content.ReadProblemAsync()).GetProperty("code").GetString());
    }

    [Fact]
    public async Task History_pagination_is_strict_and_stable()
    {
        await using var fixture = new ServiceFixture();
        var issue = fixture.Issue("paging-issue");
        using (var response = await fixture.IssueAsync(issue)) { Assert.Equal(HttpStatusCode.Created, response.StatusCode); }
        var transfer = fixture.Transfer(issue.Object, await fixture.HeadAsync(issue.Object.ObjectId), fixture.OwnerA, fixture.OwnerB, "paging-transfer");
        using (var response = await fixture.TransferAsync(issue.Object.ObjectId, transfer)) { Assert.Equal(HttpStatusCode.Created, response.StatusCode); }

        using var first = await fixture.Client.GetAsync($"/v1/objects/{issue.Object.ObjectId:D}/history?after_sequence=-1&limit=1");
        using var firstDocument = JsonDocument.Parse(await first.Content.ReadAsByteArrayAsync());
        Assert.True(firstDocument.RootElement.GetProperty("has_more").GetBoolean());
        Assert.Equal(0, firstDocument.RootElement.GetProperty("next_after_sequence").GetInt64());
        using var second = await fixture.Client.GetAsync($"/v1/objects/{issue.Object.ObjectId:D}/history?after_sequence=0&limit=1");
        using var secondDocument = JsonDocument.Parse(await second.Content.ReadAsByteArrayAsync());
        Assert.False(secondDocument.RootElement.GetProperty("has_more").GetBoolean());
        Assert.Equal(JsonValueKind.Null, secondDocument.RootElement.GetProperty("next_after_sequence").ValueKind);
        using var invalid = await fixture.Client.GetAsync($"/v1/objects/{issue.Object.ObjectId:D}/history?after_sequence=zero&limit=1");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    private static HttpRequestMessage PostRaw(byte[] body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/objects");
        request.Headers.Add("Idempotency-Key", "raw-body-test");
        request.Content = new ByteArrayContent(body);
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        return request;
    }

    private sealed record RegisterResponse(string Adapter, string Network, string FinalityRule, bool Persistent);
}
