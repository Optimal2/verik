// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text.Json;
using ScooterCoinSim;
using Vdo.Core;
using Vdo.Register.Abstractions;
using Vdo.Register.Conformance;

namespace Vdo.Register.ScooterCoin.Tests;

internal sealed class ScooterCoinTestEnvironment : IDisposable
{
    internal ScooterCoinTestEnvironment(bool produceBlockOnSubmit = true, int requiredConfirmationDepth = 1)
    {
        Signatures = new SyntheticSignatureProvider();
        Chain = new SimulatedChain(ScooterCoinChainOptions.SimnetChainId);
        Boundary = new SimulatedScooterCoinChain(Chain, produceBlockOnSubmit, initialBlockTime: 100);
        OutPoint genesis = Assert.Single(Chain.GetUnspentOutputs()).OutPoint;
        Options = new ScooterCoinChainOptions
        {
            InitialFundingOutPoint = new ChainOutPoint(genesis.TransactionId, genesis.OutputIndex),
            RequiredConfirmationDepth = requiredConfirmationDepth,
        };
        Register = new ScooterCoinRegister(Boundary, Signatures, Signatures, Options, new FixedTimeProvider());
        RegisterReference = new RegisterReference("scootercoin", ScooterCoinChainOptions.SimnetChainId, ScooterCoinRegister.ProtocolVersion);
    }

    internal SyntheticSignatureProvider Signatures { get; }

    internal SimulatedChain Chain { get; }

    internal SimulatedScooterCoinChain Boundary { get; }

    internal ScooterCoinChainOptions Options { get; }

    internal ScooterCoinRegister Register { get; }

    internal RegisterReference RegisterReference { get; }

    internal SyntheticRegisterFixture Fixture() => new(Signatures, RegisterReference);

    internal async Task<ScooterCoinRegister> RestoreFrom(ScooterCoinRegisterBackup backup)
    {
        SimulatedChain restoredChain = SimulatedChain.Restore(Chain.CreateSnapshot());
        var restoredBoundary = new SimulatedScooterCoinChain(restoredChain, produceBlockOnSubmit: false);
        return await ScooterCoinRegister.Restore(
            backup,
            restoredBoundary,
            Signatures,
            Signatures,
            Options,
            new FixedTimeProvider());
    }

    internal static string DetailsJson(VdoReceipt receipt) => receipt.Details.GetRawText();

    internal static VdoReceipt Resign(VdoReceipt receipt, SyntheticSignatureProvider signatures)
    {
        VdoReceipt placeholder = receipt with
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

    internal static VdoProof CreateProof(
        VdoObject value,
        IReadOnlyList<VdoHistoryEvent> history,
        VdoHead head,
        IReadOnlyList<VdoReceipt> receipts,
        SyntheticSignatureProvider signatures)
    {
        KeyReference exporter = SyntheticSignatureProvider.CreateKey("synthetic-exporter");
        var unsigned = new VdoProof(
            VdoConstants.ProofFormat,
            new Guid("99999999-9999-9999-9999-999999999999"),
            new DateTimeOffset(2026, 12, 8, 14, 0, 0, TimeSpan.Zero),
            value,
            history,
            head,
            receipts,
            exporter,
            Base64Url.Encode(new byte[32]),
            SyntheticSignatureProvider.Placeholder(exporter));
        string hash = Base64Url.Encode(HashBindings.ComputeProofHash(unsigned));
        return unsigned with
        {
            ProofHash = hash,
            ProofSignature = SyntheticSignatureProvider.Sign(exporter, HashBindings.ProofSignaturePreimage(Base64Url.DecodeHash(hash))),
        };
    }

    public void Dispose() => Register.Dispose();

    internal sealed class FixedTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 8, 13, 0, 0, TimeSpan.Zero);
    }
}
