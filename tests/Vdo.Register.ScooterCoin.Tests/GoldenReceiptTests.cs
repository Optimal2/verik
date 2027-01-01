// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text;
using System.Text.Json;
using Vdo.Core;
using Vdo.Register.Abstractions;
using Vdo.Register.Conformance;

namespace Vdo.Register.ScooterCoin.Tests;

public sealed class GoldenReceiptTests
{
    private static readonly Guid ObjectId = new("11111111-1111-1111-1111-111111111111");
    private static readonly DateTimeOffset EventTime = new(2026, 12, 8, 10, 15, 30, 123, TimeSpan.Zero);

    [Fact]
    public async Task Anchor_golden_receipt_is_stable_and_verifiable()
    {
        using var environment = new ScooterCoinTestEnvironment();
        var sql = new RegisterReference("postgresql", "00000000-0000-0000-0000-000000000001", "vdo-sql-register-v1");
        IssueCommand issue = FixedIssue(environment.Signatures, sql);
        using var anchor = new ScooterCoinAnchor(
            environment.Boundary,
            environment.Signatures,
            environment.Signatures,
            environment.Options,
            new ScooterCoinTestEnvironment.FixedTimeProvider());

        VdoReceipt receipt = await anchor.AnchorHead(issue.Object, [issue.Event]);

        Assert.True(ScooterCoinReceiptVerifier.VerifyAnchor(receipt));
        VerifyGolden("anchor.json", CanonicalGoldenBytes(receipt));
    }

    [Fact]
    public async Task Transfer_golden_receipt_is_stable_and_verifiable_with_history()
    {
        using var environment = new ScooterCoinTestEnvironment();
        IssueCommand issue = FixedIssue(environment.Signatures, environment.RegisterReference);
        _ = await environment.Register.Issue(issue);
        HeadRecord head = await environment.Register.GetHead(issue.Object.ObjectId);
        TransferCommand transfer = SyntheticRegisterFixture.Transfer(
            issue.Object,
            head,
            SyntheticSignatureProvider.CreateKey("synthetic-owner-b"),
            "golden-transfer");
        _ = await environment.Register.Transfer(transfer);

        VdoReceipt issueReceipt = await environment.Register.GetReceipt(issue.Object.ObjectId, issue.Event.EventHash);
        VdoReceipt transferReceipt = await environment.Register.GetReceipt(issue.Object.ObjectId, transfer.Event.EventHash);
        Assert.True(ScooterCoinReceiptVerifier.VerifyTransferHistory(
            issue.Object,
            [issue.Event, transfer.Event],
            [issueReceipt, transferReceipt],
            environment.Signatures));
        VerifyGolden("transfer.json", CanonicalGoldenBytes(transferReceipt));
    }

    private static IssueCommand FixedIssue(SyntheticSignatureProvider signatures, RegisterReference register)
    {
        KeyReference issuer = SyntheticSignatureProvider.CreateKey("synthetic-issuer");
        KeyReference owner = SyntheticSignatureProvider.CreateKey("synthetic-owner-a");
        var unsignedObject = new VdoObject(
            VdoConstants.ObjectFormat,
            ObjectId,
            issuer,
            owner,
            EventTime,
            JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["course"] = "DEMO-1" }),
            null,
            register,
            VdoConstants.HashAlgorithm,
            SyntheticSignatureProvider.Placeholder(issuer));
        byte[] objectHash = HashBindings.ComputeObjectHash(unsignedObject);
        VdoObject value = unsignedObject with
        {
            IssuerSignature = SyntheticSignatureProvider.Sign(issuer, HashBindings.ObjectSignaturePreimage(objectHash)),
        };
        var unsignedEvent = new VdoHistoryEvent(
            VdoConstants.EventVersion,
            0,
            "issue",
            value.ObjectId,
            Base64Url.Encode(objectHash),
            null,
            issuer,
            owner,
            EventTime,
            null,
            Base64Url.Encode(new byte[32]),
            [SyntheticSignatureProvider.Placeholder(issuer)]);
        byte[] eventHash = HashBindings.ComputeEventHash(unsignedEvent);
        VdoHistoryEvent withHash = unsignedEvent with { EventHash = Base64Url.Encode(eventHash) };
        VdoHistoryEvent signed = withHash with
        {
            Signatures = [SyntheticSignatureProvider.Sign(issuer, HashBindings.EventSignaturePreimage(eventHash))],
        };
        return new IssueCommand(value, signed, "golden-issue");
    }

    private static byte[] CanonicalGoldenBytes(VdoReceipt receipt)
    {
        string json = Encoding.UTF8.GetString(VdoJson.SerializeReceipt(receipt, indented: true));
        return Encoding.UTF8.GetBytes(json.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n");
    }

    private static void VerifyGolden(string name, byte[] actual)
    {
        byte[] expected = File.ReadAllBytes(GoldenPath(name));
        Assert.False(expected.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }));
        Assert.DoesNotContain((byte)'\r', expected);
        Assert.Equal(expected, actual);
    }

    private static string GoldenPath(string name) => Path.Combine(
        AppContext.BaseDirectory,
        "..", "..", "..", "..", "..",
        "test-vectors", "registers", "scootercoin", name);
}
