// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Vdo.Register.PostgreSql;
using Xunit;

namespace Vdo.Demo.Tests;

public sealed class SqlAnchoringDemoTests
{
    [Fact]
    public async Task Guided_flow_builds_a_real_batch_anchor_and_verifies_both_merkle_levels_offline()
    {
        await using var demo = new DemoFixture();
        var initial = (await demo.StateAsync()).GetProperty("sql_anchoring");
        Assert.Equal("in-memory-postgresql-simulation", initial.GetProperty("storage").GetString());
        Assert.Equal("in-process-scootercoin-simulator", initial.GetProperty("chain").GetString());
        Assert.Equal("vdo-postgresql-scootercoin-anchor-v1", initial.GetProperty("protocol_version").GetString());
        Assert.Empty(initial.GetProperty("events").EnumerateArray());

        var created = await PostOk(demo, "/demo/api/sql-anchor/object");
        var createdResult = created.GetProperty("result");
        var objectId = createdResult.GetProperty("object_id").GetGuid();
        var createdState = SqlState(created);
        var issue = Assert.Single(createdState.GetProperty("events").EnumerateArray());
        Assert.Equal(1, issue.GetProperty("register_sequence").GetInt64());
        Assert.Equal(0, issue.GetProperty("sequence").GetInt64());
        Assert.Equal("issue", issue.GetProperty("operation").GetString());
        Assert.True(issue.GetProperty("hash_valid").GetBoolean());
        Assert.Equal(issue.GetProperty("event_hash").GetString(), createdResult.GetProperty("event_hash").GetString());
        Assert.Equal(JsonValueKind.Null, createdState.GetProperty("batch").ValueKind);

        var appended = await PostOk(demo, "/demo/api/sql-anchor/transfer");
        var appendedResult = appended.GetProperty("result");
        Assert.Equal(1, appendedResult.GetProperty("sequence").GetInt64());
        Assert.Equal(2, appendedResult.GetProperty("register_sequence").GetInt64());
        var events = SqlState(appended).GetProperty("events").EnumerateArray().ToArray();
        Assert.Equal(2, events.Length);
        Assert.All(events, item => Assert.True(item.GetProperty("hash_valid").GetBoolean()));

        var anchored = await PostOk(demo, "/demo/api/sql-anchor/anchor");
        var anchorResult = anchored.GetProperty("result");
        var batch = SqlState(anchored).GetProperty("batch");
        var expectedRoot = PostgreSqlAnchorMerkle.ComputeRoot(events.Select(item => item.GetProperty("event_hash").GetString()!).ToArray());
        Assert.Equal(expectedRoot, batch.GetProperty("merkle_root").GetString());
        Assert.Equal(expectedRoot, anchorResult.GetProperty("merkle_root").GetString());
        Assert.Equal(1, batch.GetProperty("first_register_sequence").GetInt64());
        Assert.Equal(2, batch.GetProperty("last_register_sequence").GetInt64());
        Assert.Equal(2, batch.GetProperty("event_count").GetInt32());
        Assert.Equal("final", batch.GetProperty("status").GetString());
        Assert.Equal(1, batch.GetProperty("confirmation_depth").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(batch.GetProperty("transaction_id").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(batch.GetProperty("block_hash").GetString()));
        var branchViews = batch.GetProperty("receipts").EnumerateArray().ToArray();
        Assert.Equal(2, branchViews.Length);
        Assert.All(branchViews, receipt =>
        {
            Assert.Equal("vdo-postgresql-scootercoin-anchor-v1", receipt.GetProperty("protocol_version").GetString());
            Assert.Single(receipt.GetProperty("batch_merkle_branch").EnumerateArray());
        });

        var exported = await PostOk(demo, "/demo/api/sql-anchor/export");
        var exportResult = exported.GetProperty("result");
        var proof = exportResult.GetProperty("proof");
        var verification = exportResult.GetProperty("verification");
        Assert.Equal(0, exportResult.GetProperty("exit_code").GetInt32());
        Assert.Equal("VALID_AS_EXPORTED", verification.GetProperty("result").GetString());
        Assert.Equal("vdo-proof-v1", proof.GetProperty("format").GetString());
        Assert.Equal(objectId, proof.GetProperty("object").GetProperty("object_id").GetGuid());
        Assert.Equal("postgresql", proof.GetProperty("object").GetProperty("register").GetProperty("track").GetString());
        Assert.Equal("vdo-sql-register-v1", proof.GetProperty("object").GetProperty("register").GetProperty("protocol_version").GetString());
        Assert.Equal(3, proof.GetProperty("receipts").GetArrayLength());
        Assert.Equal(2, proof.GetProperty("receipts").EnumerateArray().Count(receipt =>
            receipt.GetProperty("protocol_version").GetString() == "vdo-postgresql-scootercoin-anchor-v1"));
        var checks = verification.GetProperty("anchor_checks").EnumerateArray().ToArray();
        Assert.Equal(2, checks.Length);
        Assert.All(checks, check =>
        {
            Assert.True(check.GetProperty("batch_inclusion_path_valid").GetBoolean());
            Assert.True(check.GetProperty("inclusion_path_valid").GetBoolean());
            Assert.True(check.GetProperty("header_hash_valid").GetBoolean());
            Assert.Equal(expectedRoot, check.GetProperty("batch_root").GetString());
        });
        Assert.False(verification.GetProperty("current_register_state_checked").GetBoolean());
        Assert.False(verification.GetProperty("current_best_chain_checked").GetBoolean());
        Assert.Equal("verification.sqlAnchorNotice", verification.GetProperty("sql_anchor_notice").GetString());

        var download = await demo.Client.GetByteArrayAsync("/demo/api/sql-anchor/proof/original");
        Assert.Equal(proof.GetProperty("proof_id").GetGuid(), JsonDocument.Parse(download).RootElement.GetProperty("proof_id").GetGuid());
        var trust = await demo.Client.GetByteArrayAsync("/demo/api/sql-anchor/trust-archive");
        Assert.Equal(7, JsonDocument.Parse(trust).RootElement.GetProperty("keys").GetArrayLength());
        using var guideResponse = await demo.Client.GetAsync("/docs/en/sql-anchoring.md");
        Assert.Equal(HttpStatusCode.OK, guideResponse.StatusCode);
    }

    [Fact]
    public async Task Tampering_one_stored_transfer_returns_invalid_event_t02_and_preserves_the_original()
    {
        await using var demo = new DemoFixture();
        await PostOk(demo, "/demo/api/sql-anchor/object");
        await PostOk(demo, "/demo/api/sql-anchor/transfer");
        await PostOk(demo, "/demo/api/sql-anchor/anchor");
        var exported = await PostOk(demo, "/demo/api/sql-anchor/export");
        var originalProofId = exported.GetProperty("result").GetProperty("proof").GetProperty("proof_id").GetGuid();
        var before = await demo.Client.GetByteArrayAsync("/demo/api/sql-anchor/proof/original");
        var originalHash = SHA256.HashData(before);

        var tampered = await PostOk(demo, "/demo/api/sql-anchor/tamper");
        var result = tampered.GetProperty("result");
        var verification = result.GetProperty("verification");
        Assert.Equal("INVALID", verification.GetProperty("result").GetString());
        Assert.Equal("invalid_event", verification.GetProperty("error_code").GetString());
        Assert.Equal(11, result.GetProperty("exit_code").GetInt32());
        Assert.Equal(2, result.GetProperty("changed_register_sequence").GetInt64());
        Assert.Equal("T02", result.GetProperty("threat_id").GetString());
        Assert.Equal("/docs/en/threat-model.md#t02", result.GetProperty("threat_url").GetString());
        Assert.Equal("error.invalid_event", verification.GetProperty("message").GetString());
        var state = SqlState(tampered);
        Assert.True(state.GetProperty("tampered").GetBoolean());
        var changed = state.GetProperty("events")[1];
        Assert.False(changed.GetProperty("hash_valid").GetBoolean());
        Assert.NotEqual(exported.GetProperty("state").GetProperty("sql_anchoring").GetProperty("events")[1].GetProperty("recipient").GetString(),
            changed.GetProperty("recipient").GetString());

        var rejectedBytes = await demo.Client.GetByteArrayAsync("/demo/api/sql-anchor/proof/tampered");
        var rejected = JsonDocument.Parse(rejectedBytes).RootElement;
        Assert.Equal(originalProofId, rejected.GetProperty("proof_id").GetGuid());
        var after = await demo.Client.GetByteArrayAsync("/demo/api/sql-anchor/proof/original");
        Assert.Equal(before, after);
        Assert.Equal(originalHash, SHA256.HashData(after));

        var original = await PostOk(demo, "/demo/api/sql-anchor/verify-original");
        Assert.Equal(0, original.GetProperty("result").GetProperty("exit_code").GetInt32());
        Assert.Equal("VALID_AS_EXPORTED", original.GetProperty("result").GetProperty("verification").GetProperty("result").GetString());
        var threatDocument = await demo.Client.GetStringAsync("/docs/en/threat-model.md");
        Assert.Contains("<a id=\"t02\"></a>T02", threatDocument, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Guided_steps_fail_closed_out_of_order_and_global_reset_clears_the_sql_simulation()
    {
        await using var demo = new DemoFixture();
        var early = await demo.PostAsync("/demo/api/sql-anchor/transfer");
        Assert.Equal(HttpStatusCode.Conflict, early.Status);
        Assert.Equal("not_found", DemoJsonAssertions.Code(early.Body));
        await PostOk(demo, "/demo/api/sql-anchor/object");
        await PostOk(demo, "/demo/api/sql-anchor/transfer");
        var reset = await PostOk(demo, "/demo/api/reset");
        var state = SqlState(reset);
        Assert.Empty(state.GetProperty("events").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, state.GetProperty("object_id").ValueKind);
        Assert.Equal(JsonValueKind.Null, state.GetProperty("batch").ValueKind);
        Assert.False(state.GetProperty("proof_available").GetBoolean());
        Assert.False(state.GetProperty("tampered").GetBoolean());
        var missing = await demo.GetAsync("/demo/api/sql-anchor/proof/original");
        Assert.Equal(HttpStatusCode.Conflict, missing.Status);
        Assert.Equal("not_found", DemoJsonAssertions.Code(missing.Body));
    }

    private static async Task<JsonElement> PostOk(DemoFixture demo, string path)
    {
        var response = await demo.PostAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.Status);
        return response.Body;
    }

    private static JsonElement SqlState(JsonElement action) => action.GetProperty("state").GetProperty("sql_anchoring");
}
