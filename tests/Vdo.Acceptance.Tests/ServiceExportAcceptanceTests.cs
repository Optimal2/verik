// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Net;
using System.Text.Json;
using Vdo.Core;
using Vdo.Register.Abstractions;
using Vdo.Service.Tests;

namespace Vdo.Acceptance.Tests;

public sealed class ServiceExportAcceptanceTests
{
    [Fact]
    public async Task ServiceIssueTransferRevokeExportVerifiesOfflineAfterHostStop()
    {
        using var directory = new TemporaryTestDirectory();
        await using var fixture = new ServiceFixture();
        var issue = fixture.Issue("service-acceptance-issue");
        using (var response = await fixture.IssueAsync(issue))
        {
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        }

        var head = await fixture.HeadAsync(issue.Object.ObjectId);
        var transfer = fixture.Transfer(issue.Object, head, fixture.OwnerA, fixture.OwnerB, "service-acceptance-transfer");
        using (var response = await fixture.TransferAsync(issue.Object.ObjectId, transfer))
        {
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        }

        head = await fixture.HeadAsync(issue.Object.ObjectId);
        var revoke = fixture.Revoke(issue.Object, head, "service-acceptance-revoke");
        using (var response = await fixture.RevokeAsync(issue.Object.ObjectId, revoke))
        {
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        }

        using var proofResponse = await fixture.Client.GetAsync($"/v1/objects/{issue.Object.ObjectId:D}/proof");
        Assert.Equal(HttpStatusCode.OK, proofResponse.StatusCode);
        var proofBytes = await proofResponse.Content.ReadAsByteArrayAsync();
        var proof = VdoJson.DeserializeProof(proofBytes);
        Assert.Equal(["issue", "transfer", "revoke"], proof.History.Select(item => item.Operation).ToArray());
        Assert.Equal(ObjectState.Revoked, proof.Head.State);
        Assert.Equal(2, proof.Head.Sequence);
        var proofPath = directory.File("service-acceptance.vdo-proof.json");
        await File.WriteAllBytesAsync(proofPath, proofBytes);

        await fixture.StopHostAsync();
        var verified = await OfflineCliProcess.RunAsync(proofPath, fixture.TrustPath);
        Assert.True(verified.ExitCode == 0, verified.StandardOutput + verified.StandardError);
        Assert.Equal(string.Empty, verified.StandardError);
        using var document = JsonDocument.Parse(verified.StandardOutput);
        Assert.Equal("VALID_AS_EXPORTED", document.RootElement.GetProperty("result").GetString());
        Assert.Equal("revoked", document.RootElement.GetProperty("state").GetString());
        Assert.Equal(2, document.RootElement.GetProperty("head_sequence").GetInt64());
        Assert.False(document.RootElement.GetProperty("current_register_state_checked").GetBoolean());
    }
}
