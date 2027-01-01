// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Net;
using Vdo.Core;
using Xunit;

namespace Vdo.Demo.Tests;

public sealed class HybridDemoTests
{
    [Fact]
    public async Task Explicit_hybrid_option_issues_exports_and_verifies_offline_without_anchoring()
    {
        await using var demo = new DemoFixture(hybridSignature: true);
        var issued = await demo.IssueAsync();
        var state = issued.GetProperty("state");
        Assert.Equal(VdoConstants.Ed25519MLDsa44V1, state.GetProperty("object").GetProperty("issuer").GetProperty("suite").GetString());
        Assert.Equal(VdoConstants.Ed25519MLDsa44V1, state.GetProperty("object").GetProperty("issuer_signature").GetProperty("suite").GetString());

        var exported = await demo.ExportAsync();
        var result = exported.GetProperty("result");
        Assert.Equal(VdoConstants.Ed25519MLDsa44V1, result.GetProperty("proof").GetProperty("proof_signature").GetProperty("suite").GetString());
        Assert.Equal("VALID_AS_EXPORTED", result.GetProperty("verification").GetProperty("result").GetString());

        var offline = await demo.PostAsync("/demo/api/verify", new { proof = "original", stop_service = true });
        Assert.Equal(HttpStatusCode.OK, offline.Status);
        Assert.Equal(0, offline.VerifierExitCode);
        Assert.False(offline.ServiceRunning);
        Assert.Equal("VALID_AS_EXPORTED", offline.Body.GetProperty("result").GetString());
    }

    [Fact]
    public async Task Hybrid_profile_keeps_the_existing_isolated_anchoring_flow_valid()
    {
        await using var demo = new DemoFixture(hybridSignature: true);
        await PostOk(demo, "/demo/api/sql-anchor/object");
        await PostOk(demo, "/demo/api/sql-anchor/transfer");
        await PostOk(demo, "/demo/api/sql-anchor/anchor");

        var exported = await PostOk(demo, "/demo/api/sql-anchor/export");
        var result = exported.GetProperty("result");
        var proof = result.GetProperty("proof");

        Assert.Equal(VdoConstants.Ed25519MLDsa44V1, proof.GetProperty("object").GetProperty("issuer_signature").GetProperty("suite").GetString());
        Assert.Equal(VdoConstants.Ed25519MLDsa44V1, proof.GetProperty("proof_signature").GetProperty("suite").GetString());
        Assert.Equal("VALID_AS_EXPORTED", result.GetProperty("verification").GetProperty("result").GetString());
        Assert.All(result.GetProperty("verification").GetProperty("anchor_checks").EnumerateArray(), check =>
        {
            Assert.True(check.GetProperty("batch_inclusion_path_valid").GetBoolean());
            Assert.True(check.GetProperty("inclusion_path_valid").GetBoolean());
            Assert.True(check.GetProperty("header_hash_valid").GetBoolean());
        });
    }

    private static async Task<System.Text.Json.JsonElement> PostOk(DemoFixture demo, string path)
    {
        var response = await demo.PostAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.Status);
        return response.Body;
    }
}
