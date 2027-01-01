// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vdo.Service.Tests;

public sealed class OfflineExportTests
{
    [Fact]
    public async Task Exported_proof_passes_the_real_cli_after_host_stop_and_a_sabotaged_copy_fails()
    {
        using var directory = new TemporaryTestDirectory();
        await using var fixture = new ServiceFixture();
        var issue = fixture.Issue("offline-issue");
        using (var response = await fixture.IssueAsync(issue)) { Assert.Equal(System.Net.HttpStatusCode.Created, response.StatusCode); }
        var transfer = fixture.Transfer(issue.Object, await fixture.HeadAsync(issue.Object.ObjectId), fixture.OwnerA, fixture.OwnerB, "offline-transfer");
        using (var response = await fixture.TransferAsync(issue.Object.ObjectId, transfer)) { Assert.Equal(System.Net.HttpStatusCode.Created, response.StatusCode); }
        using var proofResponse = await fixture.Client.GetAsync($"/v1/objects/{issue.Object.ObjectId:D}/proof");
        Assert.Equal(System.Net.HttpStatusCode.OK, proofResponse.StatusCode);
        var proofBytes = await proofResponse.Content.ReadAsByteArrayAsync();
        var proofPath = directory.File("export.vdo-proof.json");
        await File.WriteAllBytesAsync(proofPath, proofBytes);
        var sabotagedPath = directory.File("sabotaged.vdo-proof.json");
        var sabotaged = JsonNode.Parse(proofBytes)!.AsObject();
        sabotaged["object"]!["claims"]!["course"] = "P07-SABOTAGED";
        await File.WriteAllBytesAsync(sabotagedPath, JsonSerializer.SerializeToUtf8Bytes(sabotaged));
        await fixture.StopHostAsync();

        var valid = await OfflineCliProcess.RunAsync(proofPath, fixture.TrustPath);
        Assert.True(valid.ExitCode == 0, valid.StandardOutput + valid.StandardError);
        Assert.Contains("VALID_AS_EXPORTED", valid.StandardOutput, StringComparison.Ordinal);
        var invalid = await OfflineCliProcess.RunAsync(sabotagedPath, fixture.TrustPath);
        Assert.NotEqual(0, invalid.ExitCode);
        Assert.DoesNotContain("VALID_AS_EXPORTED", invalid.StandardOutput, StringComparison.Ordinal);
    }

}
