// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using Vdo.Register.Conformance;

namespace Vdo.Register.ScooterCoin.Tests;

public sealed class ChainPolicyTests
{
    [Fact]
    public void Non_simnet_chain_requires_explicit_matching_genesis_binding()
    {
        var signatures = new SyntheticSignatureProvider();
        var options = new ScooterCoinChainOptions
        {
            InitialFundingOutPoint = new ChainOutPoint(new string('0', 64), 0),
        };
        var unbound = new PolicyChain("synthetic-future-chain", new string('1', 64));
        Assert.Throws<ArgumentException>(() => new ScooterCoinRegister(unbound, signatures, signatures, options));
        var wrongGenesis = new PolicyChain("synthetic-future-chain", new string('1', 64));
        Assert.Throws<ArgumentException>(() => new ScooterCoinRegister(
            wrongGenesis,
            signatures,
            signatures,
            options with { ExpectedGenesisHash = new string('2', 64) }));
        var bound = new PolicyChain("synthetic-future-chain", new string('1', 64));
        using ScooterCoinRegister register = new(
            bound,
            signatures,
            signatures,
            options with { ExpectedGenesisHash = new string('1', 64) });
        Assert.Equal("synthetic-future-chain", register.Network);
    }

    private sealed class PolicyChain(string chainId, string genesisHash) : IScooterCoinChain
    {
        public string ChainId { get; } = chainId;

        public string GenesisHash { get; } = genesisHash;

        public Task<ChainSubmissionResult> SubmitTransaction(ReadOnlyMemory<byte> rawTransaction, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ChainTransactionObservation?> GetTransaction(string transactionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ChainBlockHeader?> GetBlockHeader(string blockHash, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ChainMerkleProof?> GetMerkleBranch(string blockHash, string transactionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ChainUnspentOutput?> GetUnspentOutput(ChainOutPoint outPoint, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ChainTip> GetTip(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
