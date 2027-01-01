// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text.Json;
using Hyperledger.Fabric.Protos;
using Vdo.Core;
using Vdo.Register.Abstractions;
using Vdo.Register.Conformance;

namespace Vdo.Register.Fabric.Tests;

[Trait("KraverFabricSim", "true")]
public sealed class FabricSecurityTests
{
    [Fact]
    public async Task Competing_endorsed_transfers_validate_mvcc_with_one_winner()
    {
        using var environment = new FabricTestEnvironment();
        var issue = environment.Fixture().Issue("mvcc-issue");
        _ = await environment.Register.Issue(issue);
        HeadRecord oldHead = await environment.Register.GetHead(issue.Object.ObjectId);
        var first = SyntheticRegisterFixture.Transfer(issue.Object, oldHead, SyntheticSignatureProvider.CreateKey("synthetic-owner-b"), "mvcc-first");
        var second = SyntheticRegisterFixture.Transfer(issue.Object, oldHead, SyntheticSignatureProvider.CreateKey("synthetic-owner-c"), "mvcc-second");
        using var barrier = new Barrier(2);
        environment.Gateway.BeforeCommit = async cancellationToken =>
        {
            await Task.Yield();
            if (!barrier.SignalAndWait(TimeSpan.FromSeconds(30), cancellationToken))
            {
                throw new TimeoutException("The MVCC simulation barrier timed out.");
            }
        };

        Task<CommitResult>[] writes = [environment.Register.Transfer(first), environment.Register.Transfer(second)];
        Task<RegisterException>[] failures = writes.Select(async write =>
        {
            try
            {
                _ = await write;
                return null!;
            }
            catch (RegisterException exception)
            {
                return exception;
            }
        }).ToArray();
        RegisterException?[] errors = await Task.WhenAll(failures);
        CommitResult[] results = await Task.WhenAll(writes.Where(item => item.IsCompletedSuccessfully).Select(item => item));
        CommitResult winner = Assert.Single(results);
        RegisterException loser = Assert.Single(errors, item => item is not null)!;
        Assert.Equal(RegisterErrorCodes.ConflictingTransfer, loser.ErrorCode);
        Assert.Equal(2, (await environment.Register.GetHistory(issue.Object.ObjectId, -1, 10)).Events.Count);
        Assert.Equal(TxValidationCode.MvccReadConflict, environment.Ledger.Blocks[^1].ValidationCode);
        Assert.Contains(environment.Ledger.Blocks, item => item.TransactionId == environment.Ledger.Blocks[^2].TransactionId || item.ValidationCode == TxValidationCode.Valid);
        Assert.Equal(winner.EventHash, (await environment.Register.GetHead(issue.Object.ObjectId)).EventHash);
    }

    [Fact]
    public async Task Unauthorized_msp_gets_policy_denied_without_validated_event()
    {
        using var environment = new FabricTestEnvironment();
        var issue = environment.Fixture().Issue("policy-denied");
        int originalBlocks = environment.Ledger.Blocks.Count;
        var gateway = environment.UnauthorizedGateway();
        var error = await Assert.ThrowsAsync<FabricGatewayException>(() => gateway.SubmitAsync(new FabricSubmissionRequest("Issue",
            [Text(VdoJson.SerializeObject(issue.Object)), Text(VdoJson.SerializeEvent(issue.Event)), issue.IdempotencyKey,
                RegisterRequestHash.Compute(issue)], issue.Event.EventHash)));
        Assert.Equal(RegisterErrorCodes.PolicyDenied, error.ErrorCode);
        Assert.Equal(originalBlocks, environment.Ledger.Blocks.Count);
        var missing = await Assert.ThrowsAsync<RegisterException>(() => environment.Register.GetObject(issue.Object.ObjectId));
        Assert.Equal(RegisterErrorCodes.NotFound, missing.ErrorCode);
    }

    [Fact]
    public async Task Offline_verifier_rejects_tampering_and_untrusted_or_incomplete_policy()
    {
        using var environment = new FabricTestEnvironment();
        var issue = environment.Fixture().Issue("offline-issue");
        CommitResult result = await environment.Register.Issue(issue);
        var archive = environment.TrustArchive();
        Assert.True(FabricReceiptVerifier.Verify(result.Receipt, archive));
        Assert.Contains("Organisationernas oberoende har inte bedömts", FabricReceiptVerifier.VerifiedGuarantee, StringComparison.Ordinal);
        Assert.DoesNotContain("oberoende organisationer", FabricReceiptVerifier.VerifiedGuarantee, StringComparison.OrdinalIgnoreCase);

        VdoReceipt changedHash = Resign(result.Receipt with
        {
            Details = Changed(result.Receipt.Details, "block_hash", new string('0', 64)),
        }, environment.Signatures);
        Assert.False(FabricReceiptVerifier.Verify(changedHash, archive));
        VdoReceipt changedValidation = Resign(result.Receipt with
        {
            Details = Changed(result.Receipt.Details, "validation_code", "MVCC_READ_CONFLICT"),
        }, environment.Signatures);
        Assert.False(FabricReceiptVerifier.Verify(changedValidation, archive));

        var incomplete = new FabricMspTrustArchive(archive.ChannelId, archive.GenesisHash, archive.ChaincodeName,
            archive.ChaincodeVersion, archive.PackageId, ["Org3MSP"], archive.RequiredCommittingOrganizations, archive.Anchors);
        Assert.False(FabricReceiptVerifier.Verify(result.Receipt, incomplete));
        var wrongPackage = new FabricMspTrustArchive(archive.ChannelId, archive.GenesisHash, archive.ChaincodeName,
            archive.ChaincodeVersion, "wrong-package", archive.RequiredEndorsingOrganizations,
            archive.RequiredCommittingOrganizations, archive.Anchors);
        Assert.False(FabricReceiptVerifier.Verify(result.Receipt, wrongPackage));
    }

    private static JsonElement Changed(JsonElement details, string name, object value)
    {
        var map = details.EnumerateObject().ToDictionary(item => item.Name, item => (object?)item.Value, StringComparer.Ordinal);
        map[name] = value;
        return JsonSerializer.SerializeToElement(map);
    }

    private static VdoReceipt Resign(VdoReceipt receipt, SyntheticSignatureProvider signatures)
    {
        var placeholder = receipt with
        {
            ReceiptHash = Base64Url.Encode(new byte[32]),
            ReceiptSignature = SyntheticSignatureProvider.Placeholder(SyntheticSignatureProvider.CreateKey("synthetic-register")),
        };
        string hash = Base64Url.Encode(HashBindings.ComputeReceiptHash(placeholder));
        return placeholder with
        {
            ReceiptHash = hash,
            ReceiptSignature = signatures.Sign(HashBindings.ReceiptSignaturePreimage(Base64Url.DecodeHash(hash))),
        };
    }

    private static string Text(byte[] bytes) => System.Text.Encoding.UTF8.GetString(bytes);
}
