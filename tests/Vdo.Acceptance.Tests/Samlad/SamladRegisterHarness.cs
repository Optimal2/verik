// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Reflection;
using System.Security.Cryptography;
using ScooterCoinSim;
using Vdo.Core;
using Vdo.Crypto;
using Vdo.Register.Abstractions;
using Vdo.Register.Memory;
using Vdo.Register.PostgreSql;
using Vdo.Register.ScooterCoin;
using Vdo.Service.Tests;

namespace Vdo.Acceptance.Tests.Samlad;

internal sealed class SamladSignatureProvider(SyntheticKey key) : ISignatureVerifier, IReceiptSigner
{
    private readonly VdoSigner _signer = new();
    private readonly VdoVerifier _verifier = new();

    public string Suite => key.Public.Suite;

    public string KeyId => key.Public.KeyId;

    public Signature Sign(ReadOnlySpan<byte> preimage) =>
        _signer.SignPreimage(preimage.ToArray(), key.Public, key.PrivateKey);

    public bool Verify(KeyReference reference, Signature signature, ReadOnlySpan<byte> preimage) =>
        _verifier.VerifyPreimage(preimage.ToArray(), reference, signature).IsValid;
}

internal sealed class SamladFixedTimeProvider : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => VdoTime.Parse("2026-12-08T15:00:00.000Z");
}

internal static class SamladRegisterHarness
{
    internal static PostgreSqlRegister PostgreSql(string connectionString, string network, SyntheticKey registerKey) => new(
        connectionString,
        network,
        new SamladSignatureProvider(registerKey),
        new SamladSignatureProvider(registerKey),
        new PostgreSqlRegisterOptions { RetryBaseDelay = TimeSpan.FromMilliseconds(1) },
        new SamladFixedTimeProvider());

    internal static MemoryRegister Memory(string network, SyntheticKey registerKey)
    {
        var signatures = new SamladSignatureProvider(registerKey);
        return new MemoryRegister(network, signatures, signatures, new SamladFixedTimeProvider());
    }

    internal static ScooterCoinRegister ScooterCoin(
        SimulatedChain chain,
        SyntheticKey registerKey,
        out SimulatedScooterCoinChain boundary,
        bool produceBlockOnSubmit = true)
    {
        boundary = new SimulatedScooterCoinChain(chain, produceBlockOnSubmit, initialBlockTime: 100);
        var funding = Assert.Single(chain.GetUnspentOutputs()).OutPoint;
        var options = new ScooterCoinChainOptions
        {
            InitialFundingOutPoint = new ChainOutPoint(funding.TransactionId, funding.OutputIndex),
            RequiredConfirmationDepth = 1,
        };
        var signatures = new SamladSignatureProvider(registerKey);
        return new ScooterCoinRegister(boundary, signatures, signatures, options, new SamladFixedTimeProvider());
    }

    internal static async Task<VdoProof> CreateProofAsync(IRegister register, Guid objectId, SyntheticKey exporter)
    {
        var objectRecord = await register.GetObject(objectId);
        var history = await register.GetHistory(objectId, -1, 1000);
        var head = await register.GetHead(objectId);
        var receipts = new List<VdoReceipt>(history.Events.Count);
        foreach (var historyEvent in history.Events)
        {
            receipts.Add(await register.GetReceipt(objectId, historyEvent.EventHash));
        }

        var unsigned = new VdoProof(
            VdoConstants.ProofFormat,
            Guid.NewGuid(),
            VdoTime.Parse("2026-12-08T15:01:00.000Z"),
            objectRecord.Object,
            history.Events,
            new VdoHead(head.Sequence, head.EventHash, head.State, head.Owner),
            receipts,
            exporter.Public,
            Base64Url.Encode(new byte[32]),
            new Signature(exporter.Public.Suite, exporter.Public.KeyId, Base64Url.Encode(new byte[64])));
        var withHash = unsigned with { ProofHash = Base64Url.Encode(HashBindings.ComputeProofHash(unsigned)) };
        return withHash with { ProofSignature = new VdoSigner().SignProof(withHash, exporter.PrivateKey) };
    }

    internal static async Task<RegisterStateDigest> DigestAsync(IRegister register, Guid objectId)
    {
        var objectRecord = await register.GetObject(objectId);
        var history = await register.GetHistory(objectId, -1, 1000);
        var head = await register.GetHead(objectId);
        var replay = await register.Replay(null, 1000);
        using var content = new MemoryStream();
        void Add(byte[] bytes)
        {
            content.Write(BitConverter.GetBytes(bytes.Length));
            content.Write(bytes);
        }

        Add(VdoJson.SerializeObject(objectRecord.Object));
        foreach (var historyEvent in history.Events)
        {
            Add(VdoJson.SerializeEvent(historyEvent));
            Add(System.Text.Encoding.ASCII.GetBytes((await register.GetReceipt(objectId, historyEvent.EventHash)).ReceiptHash));
        }

        Add(System.Text.Encoding.ASCII.GetBytes($"{head.Sequence}|{head.EventHash}|{head.State}|{head.Owner.KeyId}|{head.ReceiptStatus}"));
        foreach (var entry in replay.Entries)
        {
            Add(System.Text.Encoding.ASCII.GetBytes(entry.Cursor));
            Add(VdoJson.SerializeEvent(entry.Event));
        }

        return new RegisterStateDigest(
            Convert.ToHexString(SHA256.HashData(content.ToArray())),
            objectRecord.ObjectHash,
            history.Events.Select(item => item.EventHash).ToArray(),
            head,
            replay.Entries.Select(item => item.Event.EventHash).ToArray());
    }

    internal static async Task ReplayProofAsync(IRegister register, VdoProof proof, string keyPrefix)
    {
        _ = await register.Issue(new IssueCommand(proof.Object, proof.History[0], keyPrefix + "-issue"));
        foreach (var historyEvent in proof.History.Skip(1))
        {
            switch (historyEvent.Operation)
            {
                case "transfer":
                    _ = await register.Transfer(new TransferCommand(
                        historyEvent, historyEvent.PreviousHash!, $"{keyPrefix}-transfer-{historyEvent.Sequence}"));
                    break;
                case "revoke":
                    _ = await register.Revoke(new RevokeCommand(
                        historyEvent, historyEvent.PreviousHash!, $"{keyPrefix}-revoke-{historyEvent.Sequence}"));
                    break;
                default:
                    throw new InvalidOperationException($"Unsupported synthetic replay operation {historyEvent.Operation}.");
            }
        }
    }

    internal static async Task ReplayProofTwiceAsync(IRegister register, VdoProof proof, string keyPrefix)
    {
        await ReplayProofAsync(register, proof, keyPrefix);
        await ReplayProofAsync(register, proof, keyPrefix);
    }
}

internal sealed record RegisterStateDigest(
    string Digest,
    string ObjectHash,
    IReadOnlyList<string> EventHashes,
    HeadRecord Head,
    IReadOnlyList<string> ReplayEventHashes);

internal sealed class SimulatedChainAccessor
{
    internal SimulatedChainAccessor(ScooterCoinRegister register)
    {
        var boundaryField = typeof(ScooterCoinRegister).GetField("_chain", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("The ScooterCoin register chain field is unavailable.");
        var boundary = (IScooterCoinChain)(boundaryField.GetValue(register)
            ?? throw new InvalidOperationException("The ScooterCoin register chain is null."));
        var chainField = typeof(SimulatedScooterCoinChain).GetField("_chain", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("The simulator boundary chain field is unavailable.");
        Chain = (SimulatedChain)(chainField.GetValue(boundary)
            ?? throw new InvalidOperationException("The simulated chain is null."));
    }

    internal SimulatedChain Chain { get; }

    internal void ReorgToCompetingTransfer(VdoReceipt issueReceipt, VdoReceipt winnerReceipt, TransferCommand competitor)
    {
        var winningTransaction = Transaction.FromCanonicalBytes(
            Base64Url.Decode(winnerReceipt.Details.GetProperty("raw_transaction").GetString()!));
        var competingTransaction = new Transaction(
            winningTransaction.Inputs,
            [
                TransactionOutput.PayToSyntheticKey(
                    1,
                    "simkey:vdo1_" + competitor.Event.ObjectId.ToString("N") + "_" + competitor.Event.EventHash + "_" +
                    competitor.Event.Recipient!.KeyId["vdo-key:".Length..]),
                winningTransaction.Outputs[1],
            ]);
        var issueBlock = issueReceipt.Details.GetProperty("block_hash").GetString()!;
        var side1 = Chain.ProduceBlockOn(issueBlock, 200, [competingTransaction]);
        Assert.False(side1.BecameActiveTip);
        var side2 = Chain.ProduceBlockOn(side1.Block.Hash, 201, []);
        Assert.True(side2.BecameActiveTip);
        Assert.NotNull(side2.Reorganization);
    }
}
