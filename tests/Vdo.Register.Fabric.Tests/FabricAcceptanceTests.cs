// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using Vdo.Core;
using Vdo.Register.Abstractions;
using Vdo.Register.Conformance;

namespace Vdo.Register.Fabric.Tests;

[Trait("KraverFabricSim", "true")]
public sealed class FabricAcceptanceTests
{
    [Fact]
    public async Task Issue_and_transfer_commit_with_complete_receipt_fields()
    {
        using var environment = new FabricTestEnvironment();
        var issue = environment.Fixture().Issue("acceptance-issue");
        _ = await environment.Register.Issue(issue);
        HeadRecord head = await environment.Register.GetHead(issue.Object.ObjectId);
        var transfer = SyntheticRegisterFixture.Transfer(issue.Object, head,
            SyntheticSignatureProvider.CreateKey("synthetic-owner-b"), "acceptance-transfer");
        FabricSubmission submission = await environment.Gateway.SubmitAsync(new FabricSubmissionRequest("Transfer",
            [System.Text.Encoding.UTF8.GetString(VdoJson.SerializeEvent(transfer.Event)), transfer.ExpectedPreviousHash,
                transfer.IdempotencyKey, RegisterRequestHash.Compute(transfer)], transfer.Event.EventHash));
        CommitResult result = new("final", transfer.Event.EventHash, transfer.Event.Sequence,
            await environment.Register.GetReceipt(transfer.Event.ObjectId, transfer.Event.EventHash));

        Assert.Equal("final", result.Status);
        Assert.Equal("vdo-fabric-chaincode-v1", result.Receipt.ProtocolVersion);
        Assert.Equal(environment.Options.Network, result.Receipt.Network);
        Assert.Equal("VALID", result.Receipt.Details.GetProperty("validation_code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(result.Receipt.Details.GetProperty("txid").GetString()));
        Assert.True(result.Receipt.Details.GetProperty("block_number").GetUInt64() > 0);
        Assert.Equal(64, result.Receipt.Details.GetProperty("block_hash").GetString()!.Length);
        Assert.Equal(2, result.Receipt.Details.GetProperty("endorsing_organizations").GetArrayLength());
        Assert.True(FabricReceiptVerifier.Verify(result.Receipt, environment.TrustArchive()));
    }
}
