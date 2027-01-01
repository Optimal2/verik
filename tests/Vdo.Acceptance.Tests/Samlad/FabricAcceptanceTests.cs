// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text.Json;
using Hyperledger.Fabric.Protos;
using Vdo.Core;
using Vdo.Register.Abstractions;
using Vdo.Register.Conformance;
using Vdo.Register.Fabric;
using Vdo.Register.Fabric.Tests;

namespace Vdo.Acceptance.Tests.Samlad;

public sealed class FabricAcceptanceTests
{
    [Fact]
    [Trait("Acceptansrad", "A-FABRIC-FORK")]
    public async Task AFabricForkWrongChannelOrUnvalidatedTransactionIsRejectedAndReplayConverges()
    {
        using var environment = new FabricTestEnvironment();
        var issue = environment.Fixture().Issue("a-fabric-fork-issue");
        CommitResult issueResult = await environment.Register.Issue(issue);
        var trustArchive = environment.TrustArchive();
        Assert.True(FabricReceiptVerifier.Verify(issueResult.Receipt, trustArchive));

        VdoReceipt wrongChannel = ChangedReceipt(
            issueResult.Receipt, "channel_id", "vdo-wrong-channel", environment.Signatures);
        VdoReceipt wrongGenesis = ChangedReceipt(
            issueResult.Receipt, "genesis_hash", new string('f', 64), environment.Signatures);
        HashBindings.ValidateReceiptHash(wrongChannel);
        HashBindings.ValidateReceiptHash(wrongGenesis);
        Assert.False(FabricReceiptVerifier.Verify(wrongChannel, trustArchive));
        Assert.False(FabricReceiptVerifier.Verify(wrongGenesis, trustArchive));

        HeadRecord initialHead = await environment.Register.GetHead(issue.Object.ObjectId);
        var first = SyntheticRegisterFixture.Transfer(issue.Object, initialHead,
            SyntheticSignatureProvider.CreateKey("synthetic-owner-b"), "a-fabric-fork-first");
        var second = SyntheticRegisterFixture.Transfer(issue.Object, initialHead,
            SyntheticSignatureProvider.CreateKey("synthetic-owner-c"), "a-fabric-fork-second");
        FabricCompetition competition = await CompeteAsync(environment, first, second);

        Assert.Equal(RegisterErrorCodes.ConflictingTransfer, competition.LoserError.ErrorCode);
        var missingReceipt = await Assert.ThrowsAsync<RegisterException>(() =>
            environment.Register.GetReceipt(issue.Object.ObjectId, competition.Loser.Event.EventHash));
        Assert.Equal(RegisterErrorCodes.NotFound, missingReceipt.ErrorCode);
        Assert.Equal(TxValidationCode.MvccReadConflict, environment.Ledger.Blocks[^1].ValidationCode);

        HeadRecord originalHead = await environment.Register.GetHead(issue.Object.ObjectId);
        HistoryPage originalHistory = await environment.Register.GetHistory(issue.Object.ObjectId, -1, 10);
        FabricLedgerSimulator replayed = environment.Ledger.CreateReplayedPeer(environment.Options.GenesisHash);
        var replayedRegister = new FabricRegister(new SimulatedFabricGateway(replayed, environment.Org1),
            environment.Signatures, environment.Signatures, environment.Options);
        HeadRecord replayedHead = await replayedRegister.GetHead(issue.Object.ObjectId);
        HistoryPage replayedHistory = await replayedRegister.GetHistory(issue.Object.ObjectId, -1, 10);

        Assert.Equal(originalHead.EventHash, replayedHead.EventHash);
        Assert.Equal(originalHead.Sequence, replayedHead.Sequence);
        Assert.Equal(originalHead.Owner, replayedHead.Owner);
        Assert.Equal(originalHistory.Events.Select(item => item.EventHash), replayedHistory.Events.Select(item => item.EventHash));
        Assert.Equal(originalHistory.Events.Select(item => VdoJson.SerializeEvent(item)),
            replayedHistory.Events.Select(item => VdoJson.SerializeEvent(item)));
        Assert.True(FabricReceiptVerifier.Verify(issueResult.Receipt, trustArchive));
        Assert.True(FabricReceiptVerifier.Verify(competition.Winner.Receipt, trustArchive));
        Assert.True(FabricReceiptVerifier.Verify(
            await replayedRegister.GetReceipt(issue.Object.ObjectId, issue.Event.EventHash), trustArchive));
        Assert.True(FabricReceiptVerifier.Verify(
            await replayedRegister.GetReceipt(issue.Object.ObjectId, competition.Winner.EventHash), trustArchive));

        var wrongPeerGenesis = Assert.Throws<FabricGatewayException>(() =>
            environment.Ledger.CreateReplayedPeer(new string('f', 64)));
        Assert.Equal(RegisterErrorCodes.PolicyDenied, wrongPeerGenesis.ErrorCode);
    }

    [Fact]
    [Trait("Acceptansrad", "P11-FORK-FABRIC")]
    public async Task P11ForkFabricCompetingHistoryIsDetectedWithoutLoserReceipt()
    {
        using var environment = new FabricTestEnvironment();
        var issue = environment.Fixture().Issue("p11-fork-fabric-issue");
        _ = await environment.Register.Issue(issue);
        HeadRecord initialHead = await environment.Register.GetHead(issue.Object.ObjectId);
        var first = SyntheticRegisterFixture.Transfer(issue.Object, initialHead,
            SyntheticSignatureProvider.CreateKey("synthetic-owner-b"), "p11-fork-fabric-first");
        var second = SyntheticRegisterFixture.Transfer(issue.Object, initialHead,
            SyntheticSignatureProvider.CreateKey("synthetic-owner-c"), "p11-fork-fabric-second");

        FabricCompetition competition = await CompeteAsync(environment, first, second);

        Assert.Equal(RegisterErrorCodes.ConflictingTransfer, competition.LoserError.ErrorCode);
        Assert.Equal(TxValidationCode.MvccReadConflict, environment.Ledger.Blocks[^1].ValidationCode);
        HeadRecord head = await environment.Register.GetHead(issue.Object.ObjectId);
        HistoryPage history = await environment.Register.GetHistory(issue.Object.ObjectId, -1, 10);
        ReplayPage replay = await environment.Register.Replay(null, 10);
        Assert.Equal(competition.Winner.EventHash, head.EventHash);
        Assert.Equal([issue.Event.EventHash, competition.Winner.EventHash],
            history.Events.Select(item => item.EventHash).ToArray());
        Assert.Equal([issue.Event.EventHash, competition.Winner.EventHash],
            replay.Entries.Select(item => item.Event.EventHash).ToArray());
        var missingReceipt = await Assert.ThrowsAsync<RegisterException>(() =>
            environment.Register.GetReceipt(issue.Object.ObjectId, competition.Loser.Event.EventHash));
        Assert.Equal(RegisterErrorCodes.NotFound, missingReceipt.ErrorCode);
        Assert.True(FabricReceiptVerifier.Verify(competition.Winner.Receipt, environment.TrustArchive()));

        FabricLedgerSimulator replayed = environment.Ledger.CreateReplayedPeer(environment.Options.GenesisHash);
        var replayedRegister = new FabricRegister(new SimulatedFabricGateway(replayed, environment.Org1),
            environment.Signatures, environment.Signatures, environment.Options);
        HeadRecord replayedHead = await replayedRegister.GetHead(issue.Object.ObjectId);
        HistoryPage replayedHistory = await replayedRegister.GetHistory(issue.Object.ObjectId, -1, 10);
        Assert.Equal(head.EventHash, replayedHead.EventHash);
        Assert.Equal(history.Events.Select(item => item.EventHash), replayedHistory.Events.Select(item => item.EventHash));
        Assert.DoesNotContain(replayedHistory.Events, item => item.EventHash == competition.Loser.Event.EventHash);
    }

    private static async Task<FabricCompetition> CompeteAsync(
        FabricTestEnvironment environment,
        TransferCommand first,
        TransferCommand second)
    {
        using var barrier = new Barrier(2);
        environment.Gateway.BeforeCommit = async cancellationToken =>
        {
            await Task.Yield();
            if (!barrier.SignalAndWait(TimeSpan.FromSeconds(30), cancellationToken))
            {
                throw new TimeoutException("The Fabric acceptance MVCC barrier timed out.");
            }
        };
        Task<CommitResult>[] writes = [environment.Register.Transfer(first), environment.Register.Transfer(second)];
        RegisterException?[] errors = await Task.WhenAll(writes.Select(async write =>
        {
            try
            {
                _ = await write;
                return null;
            }
            catch (RegisterException exception)
            {
                return exception;
            }
        }));
        CommitResult winner = Assert.Single(writes.Where(item => item.IsCompletedSuccessfully).Select(item => item.Result));
        RegisterException loserError = Assert.Single(errors, item => item is not null)!;
        TransferCommand loser = writes[0].IsCompletedSuccessfully ? second : first;
        return new FabricCompetition(winner, loser, loserError);
    }

    private static VdoReceipt ChangedReceipt(
        VdoReceipt receipt,
        string detailName,
        object value,
        SyntheticSignatureProvider signatures)
    {
        var details = receipt.Details.EnumerateObject()
            .ToDictionary(item => item.Name, item => (object?)item.Value, StringComparer.Ordinal);
        details[detailName] = value;
        var placeholder = receipt with
        {
            Details = JsonSerializer.SerializeToElement(details),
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

    private sealed record FabricCompetition(
        CommitResult Winner,
        TransferCommand Loser,
        RegisterException LoserError);
}
