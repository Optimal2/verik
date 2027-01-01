// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text.Json;
using Vdo.Core;
using Vdo.Crypto;
using Vdo.Register.Abstractions;

namespace Vdo.Acceptance.Tests;

public sealed class TamperTests
{
    public enum TamperField
    {
        Claim,
        Recipient,
        PreviousHash,
        EventHash,
        ReceiptDetails,
        ProofSignature,
    }

    [Theory]
    [InlineData(TamperField.Claim, VdoErrorCodes.InvalidEvent)]
    [InlineData(TamperField.Recipient, VdoErrorCodes.InvalidEvent)]
    [InlineData(TamperField.PreviousHash, VdoErrorCodes.InvalidEvent)]
    [InlineData(TamperField.EventHash, VdoErrorCodes.InvalidEvent)]
    [InlineData(TamperField.ReceiptDetails, VdoErrorCodes.InvalidObject)]
    [InlineData(TamperField.ProofSignature, VdoErrorCodes.InvalidSignature)]
    public async Task EveryFieldClassRejectsTheWholeExportedProof(TamperField field, string expectedError)
    {
        var harness = new CoreAcceptanceHarness();
        var issue = harness.CreateIssue($"tamper-issue-{field}");
        _ = await harness.Register.Issue(issue);
        var head = await harness.Register.GetHead(issue.Object.ObjectId);
        var transfer = CoreAcceptanceHarness.CreateTransfer(issue.Object, head, harness.OwnerA, harness.OwnerB, $"tamper-transfer-{field}");
        _ = await harness.Register.Transfer(transfer);
        var original = await harness.ExportProofAsync(harness.Register, issue.Object.ObjectId);
        var tampered = Change(original, field, harness);

        var result = VdoProofCrypto.Verify(tampered, harness.Archive);

        Assert.False(result.IsValid, result.Message);
        Assert.Equal(expectedError, result.ErrorCode);
        Assert.Null(result.Head);
        Assert.True(VdoProofCrypto.Verify(original, harness.Archive).IsValid, "The original proof must remain unchanged and valid.");
    }

    private static VdoProof Change(VdoProof proof, TamperField field, CoreAcceptanceHarness harness)
    {
        switch (field)
        {
            case TamperField.Claim:
                return proof with
                {
                    Object = proof.Object with
                    {
                        Claims = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
                        {
                            ["course"] = "DEMO-2",
                            ["synthetic"] = true,
                        }),
                    },
                };
            case TamperField.Recipient:
                var historyWithRecipient = proof.History.ToArray();
                historyWithRecipient[1] = historyWithRecipient[1] with { Recipient = harness.OwnerC.Public };
                return proof with { History = historyWithRecipient };
            case TamperField.PreviousHash:
                var historyWithPrevious = proof.History.ToArray();
                historyWithPrevious[1] = historyWithPrevious[1] with { PreviousHash = Base64Url.Encode(new byte[32]) };
                return proof with { History = historyWithPrevious };
            case TamperField.EventHash:
                var historyWithHash = proof.History.ToArray();
                historyWithHash[0] = historyWithHash[0] with { EventHash = Base64Url.Encode(new byte[32]) };
                return proof with { History = historyWithHash };
            case TamperField.ReceiptDetails:
                var receipts = proof.Receipts.ToArray();
                receipts[^1] = receipts[^1] with
                {
                    Details = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
                    {
                        ["register_sequence"] = 999,
                        ["test_only"] = true,
                    }),
                };
                return proof with { Receipts = receipts };
            case TamperField.ProofSignature:
                return proof with
                {
                    ProofSignature = proof.ProofSignature with { Value = Base64Url.Encode(new byte[64]) },
                };
            default:
                throw new ArgumentOutOfRangeException(nameof(field), field, null);
        }
    }
}
