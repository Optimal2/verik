// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using Vdo.Core;
using Vdo.Crypto;
using Vdo.Register.Abstractions;

namespace Vdo.Acceptance.Tests;

public sealed class CoreFlowTests
{
    [Fact]
    public async Task IssueTwoTransfersRevokeExportAndVerifyFromBytesAlone()
    {
        var harness = new CoreAcceptanceHarness();
        var issue = harness.CreateIssue("core-flow-issue");

        var issueResult = await harness.Register.Issue(issue);
        Assert.Equal(FinalityStatus.Final, issueResult.Status);
        var firstHead = await harness.Register.GetHead(issue.Object.ObjectId);
        var firstTransfer = CoreAcceptanceHarness.CreateTransfer(issue.Object, firstHead, harness.OwnerA, harness.OwnerB, "core-flow-transfer-b");
        var firstTransferResult = await harness.Register.Transfer(firstTransfer);
        Assert.Equal(FinalityStatus.Final, firstTransferResult.Status);

        var secondHead = await harness.Register.GetHead(issue.Object.ObjectId);
        var secondTransfer = CoreAcceptanceHarness.CreateTransfer(issue.Object, secondHead, harness.OwnerB, harness.OwnerC, "core-flow-transfer-c");
        var secondTransferResult = await harness.Register.Transfer(secondTransfer);
        Assert.Equal(FinalityStatus.Final, secondTransferResult.Status);

        var activeHead = await harness.Register.GetHead(issue.Object.ObjectId);
        var revoke = harness.CreateRevoke(issue.Object, activeHead, "core-flow-revoke");
        var revokeResult = await harness.Register.Revoke(revoke);
        Assert.Equal(FinalityStatus.Final, revokeResult.Status);

        var revokedHead = await harness.Register.GetHead(issue.Object.ObjectId);
        Assert.Equal(3, revokedHead.Sequence);
        Assert.Equal(ObjectState.Revoked, revokedHead.State);
        Assert.Equal(harness.OwnerC.Public, revokedHead.Owner);

        var proof = await harness.ExportProofAsync(harness.Register, issue.Object.ObjectId);
        Assert.Equal(["issue", "transfer", "transfer", "revoke"], proof.History.Select(item => item.Operation).ToArray());
        var exportedBytes = VdoJson.SerializeProof(proof);

        // Only exported bytes and the explicit trust archive participate from this point onward.
        var decodedProof = VdoJson.DeserializeProof(exportedBytes);
        var verification = VdoProofCrypto.Verify(decodedProof, harness.Archive);
        Assert.True(verification.IsValid, verification.Message);
        Assert.Equal(revokeResult.EventHash, verification.Head!.EventHash);
        Assert.Equal(3, verification.Head.Sequence);
        Assert.Equal(ObjectState.Revoked, verification.Head.State);
        Assert.Equal(exportedBytes, VdoJson.SerializeProof(decodedProof));

        var afterRevoke = CoreAcceptanceHarness.CreateTransfer(
            issue.Object,
            revokedHead,
            harness.OwnerC,
            harness.OwnerA,
            "core-flow-after-revoke");
        var error = await Assert.ThrowsAsync<RegisterException>(() => harness.Register.Transfer(afterRevoke));
        Assert.Equal(RegisterErrorCodes.Revoked, error.ErrorCode);
    }
}
