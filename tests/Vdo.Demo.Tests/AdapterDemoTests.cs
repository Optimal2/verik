// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Net;
using System.Text.Json;
using Xunit;

namespace Vdo.Demo.Tests;

public sealed class AdapterDemoTests
{
    [Fact]
    public async Task Adapter_switch_restarts_real_service_and_resets_identities_and_objects()
    {
        await using var demo = new DemoFixture();
        var issued = await demo.IssueAsync();
        var oldState = issued.GetProperty("state");
        var oldObject = oldState.GetProperty("object_id").GetGuid();
        var oldIssuer = oldState.GetProperty("object").GetProperty("issuer").GetProperty("key_id").GetString();

        var switched = await demo.PostAsync("/demo/api/adapter", new { adapter = "fabric" });
        Assert.Equal(HttpStatusCode.OK, switched.Status);
        var state = switched.Body.GetProperty("state");
        Assert.Equal("fabric", state.GetProperty("adapter").GetString());
        Assert.True(state.GetProperty("service_running").GetBoolean());
        Assert.Equal(JsonValueKind.Null, state.GetProperty("object").ValueKind);
        Assert.Equal(JsonValueKind.Null, state.GetProperty("history").ValueKind);
        Assert.Equal(JsonValueKind.Null, state.GetProperty("receipt").ValueKind);
        var newIssuer = state.GetProperty("identities").EnumerateArray()
            .Single(identity => identity.GetProperty("label").GetString() == "Utfärdare Demo AB")
            .GetProperty("key").GetProperty("key_id").GetString();
        Assert.NotEqual(oldIssuer, newIssuer);

        var next = await demo.IssueAsync();
        Assert.NotEqual(oldObject, next.GetProperty("state").GetProperty("object_id").GetGuid());
        Assert.Equal("fabric", next.GetProperty("state").GetProperty("register").GetProperty("adapter").GetString());
    }

    [Fact]
    public async Task Scootercoin_receipt_goes_from_pending_to_final_after_two_mined_blocks()
    {
        await using var demo = new DemoFixture("scootercoin");
        var issued = await demo.IssueAsync();
        var initial = Receipt(issued);
        Assert.Equal("pending", initial.GetProperty("status").GetString());
        Assert.Equal(0, Details(initial).GetProperty("confirmation_depth").GetInt32());

        var first = await demo.PostAsync("/demo/api/scootercoin/mine");
        Assert.Equal(HttpStatusCode.OK, first.Status);
        var pending = Receipt(first.Body);
        Assert.Equal("pending", pending.GetProperty("status").GetString());
        Assert.Equal(1, Details(pending).GetProperty("confirmation_depth").GetInt32());
        Assert.Equal(2, Details(pending).GetProperty("required_confirmation_depth").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(Details(pending).GetProperty("txid").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(Details(pending).GetProperty("block_hash").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(Details(pending).GetProperty("block_height").ToString()));

        var second = await demo.PostAsync("/demo/api/scootercoin/mine");
        Assert.Equal(HttpStatusCode.OK, second.Status);
        var final = Receipt(second.Body);
        Assert.Equal("final", final.GetProperty("status").GetString());
        Assert.Equal(2, Details(final).GetProperty("confirmation_depth").GetInt32());
        Assert.Equal(
            Details(pending).GetProperty("txid").GetString(),
            Details(final).GetProperty("txid").GetString());
        Assert.Contains(second.Body.GetProperty("state").GetProperty("receipt").GetProperty("fields").EnumerateArray(),
            field => field.GetProperty("label_key").GetString() == "receipt.merkleBranchLength");
    }

    [Fact]
    public async Task Reorganised_anchor_returns_to_pending_and_becomes_final_on_replacement_branch()
    {
        await using var demo = new DemoFixture("scootercoin");
        await demo.IssueAsync();
        await demo.PostAsync("/demo/api/scootercoin/mine");
        var beforeResponse = await demo.PostAsync("/demo/api/scootercoin/mine");
        var before = Receipt(beforeResponse.Body);
        var transactionId = Details(before).GetProperty("txid").GetString();
        var orphanedBlock = Details(before).GetProperty("block_hash").GetString();
        Assert.Equal("final", before.GetProperty("status").GetString());

        var reorganised = await demo.PostAsync("/demo/api/scootercoin/reorganise");
        Assert.Equal(HttpStatusCode.OK, reorganised.Status);
        var pending = Receipt(reorganised.Body);
        Assert.Equal("pending", pending.GetProperty("status").GetString());
        Assert.Equal(0, Details(pending).GetProperty("confirmation_depth").GetInt32());
        Assert.Equal(JsonValueKind.Null, Details(pending).GetProperty("block_hash").ValueKind);
        Assert.Empty(Details(pending).GetProperty("merkle_branch").EnumerateArray());

        var reminedResponse = await demo.PostAsync("/demo/api/scootercoin/mine");
        var remined = Receipt(reminedResponse.Body);
        Assert.Equal("pending", remined.GetProperty("status").GetString());
        Assert.Equal(transactionId, Details(remined).GetProperty("txid").GetString());
        Assert.NotEqual(orphanedBlock, Details(remined).GetProperty("block_hash").GetString());

        var recoveredResponse = await demo.PostAsync("/demo/api/scootercoin/mine");
        var recovered = Receipt(recoveredResponse.Body);
        Assert.Equal("final", recovered.GetProperty("status").GetString());
        Assert.Equal(2, Details(recovered).GetProperty("confirmation_depth").GetInt32());
        Assert.Equal(transactionId, Details(recovered).GetProperty("txid").GetString());
    }

    [Fact]
    public async Task Fabric_receipt_exposes_validation_block_and_endorsing_organisations()
    {
        await using var demo = new DemoFixture("fabric");
        var issued = await demo.IssueAsync();
        var receipt = Receipt(issued);
        Assert.Equal("final", receipt.GetProperty("status").GetString());
        Assert.Equal("VALID", Details(receipt).GetProperty("validation_code").GetString());
        Assert.True(Details(receipt).GetProperty("block_number").GetInt64() >= 0);
        Assert.False(string.IsNullOrWhiteSpace(Details(receipt).GetProperty("txid").GetString()));
        Assert.Equal(
            ["Org1MSP", "Org2MSP"],
            Details(receipt).GetProperty("endorsing_organizations").EnumerateArray().Select(item => item.GetString()!).ToArray());
        var fields = issued.GetProperty("state").GetProperty("receipt").GetProperty("fields").EnumerateArray()
            .ToDictionary(field => field.GetProperty("label_key").GetString()!, field => field.GetProperty("value").GetString());
        Assert.Equal("VALID", fields["receipt.validationCode"]);
        Assert.Equal("Org1MSP, Org2MSP", fields["receipt.endorsingOrganisations"]);
        Assert.True(fields.ContainsKey("receipt.blockNumber"));
    }

    [Fact]
    public async Task PostgreSQL_is_disabled_with_a_local_configuration_reason_and_cannot_be_selected()
    {
        await using var demo = new DemoFixture();
        var state = await demo.StateAsync();
        var postgresql = state.GetProperty("adapter_choices").EnumerateArray()
            .Single(choice => choice.GetProperty("id").GetString() == "postgresql");
        Assert.False(postgresql.GetProperty("enabled").GetBoolean());
        Assert.Equal("adapter.postgresql.disabled", postgresql.GetProperty("disabled_reason_key").GetString());

        var refused = await demo.PostAsync("/demo/api/adapter", new { adapter = "postgresql" });
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Equal("register_unavailable", DemoJsonAssertions.Code(refused.Body));
        Assert.Equal("memory", (await demo.StateAsync()).GetProperty("adapter").GetString());
    }

    private static JsonElement Receipt(JsonElement action) => action.GetProperty("state").GetProperty("last_receipt");

    private static JsonElement Details(JsonElement receipt) => receipt.GetProperty("details");
}
