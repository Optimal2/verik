// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Xunit;

namespace Vdo.Demo.Tests;

public sealed class DemoAcceptanceTests
{
    [Fact]
    public async Task Issue_uses_real_service_and_shows_issuer_register_and_sequence_zero()
    {
        await using var demo = new DemoFixture();
        var action = await demo.IssueAsync();
        var result = action.GetProperty("result");
        var state = action.GetProperty("state");
        Assert.Equal("final", result.GetProperty("status").GetString());
        Assert.Equal(0, result.GetProperty("sequence").GetInt64());
        Assert.Equal("memory", state.GetProperty("register").GetProperty("adapter").GetString());
        Assert.Equal("vdo-memory-register-v1", state.GetProperty("register").GetProperty("protocol_version").GetString());
        Assert.False(state.GetProperty("register").GetProperty("persistent").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(state.GetProperty("register").GetProperty("finality_rule").GetString()));
        Assert.Equal(Guid.Parse(state.GetProperty("object_id").GetString()!), state.GetProperty("object").GetProperty("object_id").GetGuid());
        Assert.Equal("vdo-object-v1", state.GetProperty("object").GetProperty("format").GetString());
        Assert.Equal("DEMO-1", state.GetProperty("object").GetProperty("claims").GetProperty("course").GetString());
        Assert.True(state.GetProperty("object").GetProperty("claims").GetProperty("synthetic").GetBoolean());
        var issuer = Assert.Single(state.GetProperty("identities").EnumerateArray(), identity => identity.GetProperty("label").GetString() == "Utfärdare Demo AB");
        var alice = Assert.Single(state.GetProperty("identities").EnumerateArray(), identity => identity.GetProperty("label").GetString() == "Alice");
        Assert.Equal(issuer.GetProperty("key").GetProperty("key_id").GetString(), state.GetProperty("object").GetProperty("issuer").GetProperty("key_id").GetString());
        Assert.Equal(alice.GetProperty("key").GetProperty("key_id").GetString(), state.GetProperty("head").GetProperty("owner").GetProperty("key_id").GetString());
        Assert.Equal("issue", Assert.Single(state.GetProperty("history").EnumerateArray()).GetProperty("operation").GetString());
        Assert.Equal(1, BodyTechnicalCount(action));
    }

    [Fact]
    public async Task Transfer_keeps_issue_makes_bob_current_and_refuses_old_owner()
    {
        await using var demo = new DemoFixture();
        var issue = await demo.IssueAsync();
        var issueHash = issue.GetProperty("state").GetProperty("history")[0].GetProperty("event_hash").GetString();
        var action = await demo.TransferAsync();
        var result = action.GetProperty("result");
        var state = action.GetProperty("state");
        Assert.Equal("final", result.GetProperty("transfer").GetProperty("status").GetString());
        Assert.Equal(1, result.GetProperty("transfer").GetProperty("sequence").GetInt64());
        Assert.Equal("wrong_owner", DemoJsonAssertions.Code(result.GetProperty("old_owner_attempt")));
        Assert.Equal(422, result.GetProperty("old_owner_status").GetInt32());
        Assert.Equal(2, state.GetProperty("history").GetArrayLength());
        Assert.Equal(issueHash, state.GetProperty("history")[0].GetProperty("event_hash").GetString());
        Assert.Equal("transfer", state.GetProperty("history")[1].GetProperty("operation").GetString());
        var bob = Assert.Single(state.GetProperty("identities").EnumerateArray(), identity => identity.GetProperty("label").GetString() == "Bob");
        Assert.Equal(bob.GetProperty("key").GetProperty("key_id").GetString(), state.GetProperty("head").GetProperty("owner").GetProperty("key_id").GetString());
        Assert.Equal(2, BodyTechnicalCount(action));
    }

    [Fact]
    public async Task Export_runs_real_offline_verifier_and_downloads_vdo_proof_v1()
    {
        await using var demo = new DemoFixture();
        await demo.IssueAsync();
        await demo.TransferAsync();
        var action = await demo.ExportAsync();
        var result = action.GetProperty("result");
        var proof = result.GetProperty("proof");
        var verification = result.GetProperty("verification");
        Assert.Equal("vdo-proof-v1", proof.GetProperty("format").GetString());
        Assert.Equal(2, proof.GetProperty("history").GetArrayLength());
        Assert.Equal("final", Assert.Single(proof.GetProperty("receipts").EnumerateArray()).GetProperty("status").GetString());
        Assert.False(string.IsNullOrWhiteSpace(proof.GetProperty("proof_signature").GetProperty("value").GetString()));
        Assert.Equal("VALID_AS_EXPORTED", verification.GetProperty("result").GetString());
        Assert.Equal(JsonValueKind.Null, verification.GetProperty("error_code").ValueKind);
        Assert.Equal(1, verification.GetProperty("head_sequence").GetInt64());
        Assert.Equal(proof.GetProperty("proof_id").GetGuid(), action.GetProperty("state").GetProperty("proof").GetProperty("proof_id").GetGuid());
        Assert.False(verification.GetProperty("current_register_state_checked").GetBoolean());
        Assert.Equal("verification.historical", verification.GetProperty("historical_notice").GetString());
        Assert.Equal("verification.validMessage", verification.GetProperty("message").GetString());
        var downloaded = await demo.Client.GetByteArrayAsync("/demo/api/proof/original");
        Assert.Equal(proof.GetProperty("proof_id").GetGuid(), JsonDocument.Parse(downloaded).RootElement.GetProperty("proof_id").GetGuid());
    }

    [Fact]
    public async Task Offline_verification_succeeds_after_real_service_is_stopped_until_explicit_reset()
    {
        await using var demo = new DemoFixture();
        await demo.IssueAsync();
        await demo.TransferAsync();
        var exported = await demo.ExportAsync();
        Assert.Equal("vdo-proof-v1", exported.GetProperty("result").GetProperty("proof").GetProperty("format").GetString());
        var response = await demo.PostAsync("/demo/api/verify", new { proof = "original", stop_service = true });
        Assert.Equal(HttpStatusCode.OK, response.Status);
        Assert.Equal(0, response.VerifierExitCode);
        Assert.False(response.ServiceRunning);
        Assert.Equal("VALID_AS_EXPORTED", response.Body.GetProperty("result").GetString());
        Assert.False((await demo.StateAsync()).GetProperty("service_running").GetBoolean());
        var refused = await demo.PostAsync("/demo/api/race");
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Equal("register_unavailable", DemoJsonAssertions.Code(refused.Body));
        Assert.Equal("register_unavailable", refused.Body.GetProperty("title").GetString());
        var repeated = await demo.PostAsync("/demo/api/verify", new { proof = "original", stop_service = true });
        Assert.Equal("VALID_AS_EXPORTED", repeated.Body.GetProperty("result").GetString());
        Assert.False((await demo.StateAsync()).GetProperty("service_running").GetBoolean());
        var reset = await demo.PostAsync("/demo/api/reset");
        Assert.Equal(HttpStatusCode.OK, reset.Status);
        Assert.True(reset.Body.GetProperty("state").GetProperty("service_running").GetBoolean());
        Assert.Equal(JsonValueKind.Null, reset.Body.GetProperty("state").GetProperty("object").ValueKind);
    }

    [Fact]
    public async Task Tampered_copy_is_red_nonzero_and_original_bytes_remain_valid()
    {
        await using var demo = new DemoFixture();
        await demo.IssueAsync();
        await demo.TransferAsync();
        await demo.ExportAsync();
        var before = await demo.Client.GetByteArrayAsync("/demo/api/proof/original");
        var originalHash = SHA256.HashData(before);
        var tampered = await demo.PostAsync("/demo/api/tamper");
        Assert.Equal(HttpStatusCode.OK, tampered.Status);
        Assert.NotEqual(0, tampered.VerifierExitCode);
        Assert.Equal("INVALID", tampered.Body.GetProperty("result").GetString());
        Assert.False(string.IsNullOrWhiteSpace(tampered.Body.GetProperty("error_code").GetString()));
        Assert.False(tampered.Body.GetProperty("current_register_state_checked").GetBoolean());
        var copy = await demo.Client.GetByteArrayAsync("/demo/api/proof/tampered");
        var after = await demo.Client.GetByteArrayAsync("/demo/api/proof/original");
        Assert.Equal(originalHash, SHA256.HashData(after));
        Assert.Equal(before, after);
        Assert.Equal(before.Length, copy.Length);
        Assert.Equal(1, before.Zip(copy).Count(pair => pair.First != pair.Second));
        Assert.Equal("DEMO-1", JsonDocument.Parse(after).RootElement.GetProperty("object").GetProperty("claims").GetProperty("course").GetString());
        Assert.Equal("DEMO-2", JsonDocument.Parse(copy).RootElement.GetProperty("object").GetProperty("claims").GetProperty("course").GetString());
        var original = await demo.PostAsync("/demo/api/verify", new { proof = "original", stop_service = false });
        Assert.Equal(0, original.VerifierExitCode);
        Assert.Equal("VALID_AS_EXPORTED", original.Body.GetProperty("result").GetString());
    }

    [Fact]
    public async Task Competing_transfers_have_one_winner_conflicting_transfer_and_one_current_owner()
    {
        await using var demo = new DemoFixture();
        await demo.IssueAsync();
        await demo.TransferAsync();
        var response = await demo.PostAsync("/demo/api/race");
        Assert.Equal(HttpStatusCode.OK, response.Status);
        var attempts = response.Body.GetProperty("result").GetProperty("attempts").EnumerateArray().ToArray();
        var winner = Assert.Single(attempts, attempt => attempt.GetProperty("status").GetInt32() == 201);
        var loser = Assert.Single(attempts, attempt => attempt.GetProperty("status").GetInt32() == 409);
        Assert.Equal("final", winner.GetProperty("body").GetProperty("status").GetString());
        Assert.Equal("conflicting_transfer", DemoJsonAssertions.Code(loser.GetProperty("body")));
        var state = response.Body.GetProperty("state");
        Assert.Equal(3, state.GetProperty("history").GetArrayLength());
        Assert.Equal(winner.GetProperty("body").GetProperty("event_hash").GetString(), state.GetProperty("head").GetProperty("event_hash").GetString());
        Assert.Equal(winner.GetProperty("body").GetProperty("event_hash").GetString(), state.GetProperty("history")[2].GetProperty("event_hash").GetString());
        var winnerLabel = winner.GetProperty("recipient").GetString();
        var expectedOwner = Assert.Single(state.GetProperty("identities").EnumerateArray(), identity => identity.GetProperty("label").GetString() == winnerLabel);
        Assert.Equal(expectedOwner.GetProperty("key").GetProperty("key_id").GetString(), state.GetProperty("head").GetProperty("owner").GetProperty("key_id").GetString());
        Assert.Single(state.GetProperty("history").EnumerateArray(), item => item.GetProperty("sequence").GetInt64() == 2);
    }

    [Fact]
    public async Task Revoke_refuses_later_transfer_and_exports_revoked_proof_without_continued_approval()
    {
        await using var demo = new DemoFixture();
        await demo.IssueAsync();
        await demo.TransferAsync();
        var response = await demo.PostAsync("/demo/api/revoke");
        Assert.Equal(HttpStatusCode.OK, response.Status);
        var result = response.Body.GetProperty("result");
        Assert.Equal("final", result.GetProperty("revocation").GetProperty("status").GetString());
        Assert.Equal(409, result.GetProperty("transfer_status").GetInt32());
        Assert.Equal("revoked", DemoJsonAssertions.Code(result.GetProperty("transfer_attempt")));
        Assert.Equal("revoked", result.GetProperty("proof").GetProperty("head").GetProperty("state").GetString());
        Assert.Equal("revoked", result.GetProperty("verification").GetProperty("state").GetString());
        Assert.Equal("VALID_AS_EXPORTED", result.GetProperty("verification").GetProperty("result").GetString());
        Assert.Equal("verification.revoked", result.GetProperty("verification").GetProperty("revocation_notice").GetString());
        Assert.Equal("revoked", response.Body.GetProperty("state").GetProperty("head").GetProperty("state").GetString());
        Assert.Equal(3, response.Body.GetProperty("state").GetProperty("history").GetArrayLength());
    }

    [Fact]
    public async Task Reset_creates_new_synthetic_session_and_new_object_ids()
    {
        await using var demo = new DemoFixture();
        var issued = await demo.IssueAsync();
        var oldObject = issued.GetProperty("state").GetProperty("object_id").GetGuid();
        var oldIssuer = issued.GetProperty("state").GetProperty("object").GetProperty("issuer").GetProperty("key_id").GetString();
        var reset = await demo.PostAsync("/demo/api/reset");
        Assert.Equal(HttpStatusCode.OK, reset.Status);
        var empty = reset.Body.GetProperty("state");
        Assert.Equal(JsonValueKind.Null, empty.GetProperty("object").ValueKind);
        Assert.Equal(JsonValueKind.Null, empty.GetProperty("history").ValueKind);
        Assert.Equal(JsonValueKind.Null, empty.GetProperty("proof").ValueKind);
        var next = await demo.IssueAsync();
        Assert.NotEqual(oldObject, next.GetProperty("state").GetProperty("object_id").GetGuid());
        Assert.NotEqual(oldIssuer, next.GetProperty("state").GetProperty("object").GetProperty("issuer").GetProperty("key_id").GetString());
    }

    [Fact]
    public async Task Receipt_panel_uses_real_fields_and_starts_scootercoin_as_pending()
    {
        await using var memory = new DemoFixture();
        Assert.Equal(JsonValueKind.Null, (await memory.StateAsync()).GetProperty("receipt").ValueKind);
        var memoryIssue = await memory.IssueAsync();
        var memoryReceipt = memoryIssue.GetProperty("state").GetProperty("receipt");
        Assert.Equal("receipt.memory.description", memoryReceipt.GetProperty("description_key").GetString());
        Assert.Equal("final", memoryReceipt.GetProperty("status").GetString());

        await using var scooter = new DemoFixture("scootercoin");
        var state = await scooter.StateAsync();
        Assert.Equal("scootercoin", state.GetProperty("register").GetProperty("adapter").GetString());
        Assert.Equal(JsonValueKind.Null, state.GetProperty("receipt").ValueKind);
        var issued = await scooter.IssueAsync();
        var receipt = issued.GetProperty("state").GetProperty("last_receipt");
        Assert.Equal("authoritative", receipt.GetProperty("role").GetString());
        Assert.Equal("vdo-scootercoin-transfer-v1", receipt.GetProperty("protocol_version").GetString());
        Assert.Equal("pending", receipt.GetProperty("status").GetString());
        Assert.Equal(0, receipt.GetProperty("details").GetProperty("confirmation_depth").GetInt32());
        Assert.Equal(JsonValueKind.Null, receipt.GetProperty("details").GetProperty("block_hash").ValueKind);
        var labels = issued.GetProperty("state").GetProperty("receipt").GetProperty("fields").EnumerateArray()
            .Select(field => field.GetProperty("label_key").GetString()).ToArray();
        Assert.Contains("receipt.transaction", labels);
        Assert.Contains("receipt.confirmations", labels);
        Assert.Contains("receipt.merkleBranchLength", labels);
    }

    private static int BodyTechnicalCount(JsonElement action) => action.GetProperty("technical").GetArrayLength();
}
