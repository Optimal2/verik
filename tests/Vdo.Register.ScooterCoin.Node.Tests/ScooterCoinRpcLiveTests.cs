// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using Vdo.Core;
using Vdo.Register.Abstractions;
using Vdo.Register.Conformance;

namespace Vdo.Register.ScooterCoin.Node.Tests;

public sealed class ScooterCoinRpcLiveTests
{
    [LiveNodeFact]
    [Trait("KraverScooterCoinNod", "true")]
    public async Task Regtest_anchor_reaches_depth_and_verifies_offline()
    {
        LiveNodeConfiguration configuration = LiveNodeConfiguration.FromEnvironment()
            ?? throw new InvalidOperationException("The live node configuration is unavailable.");
        LiveNodeProbe probe = await LiveNodeProbe.Query(configuration, CancellationToken.None);
        Assert.Equal("regtest", probe.ChainName);
        string syntheticRegtestPassword = configuration.Password;
        var rpcOptions = new ScooterCoinRpcOptions
        {
            RpcUrl = configuration.Url,
            RpcUser = configuration.User,
            Password = syntheticRegtestPassword,
            ExpectedChainName = "regtest",
            ExpectedGenesisHash = probe.GenesisHash,
            RequiredConfirmationDepth = 2,
            WalletName = "vdo-regtest",
            MaxAnchorFee = 0.001m,
            MaxReadRetries = 1,
        };
        using ScooterCoinRpcChain chain = await ScooterCoinRpcChain.CreateAsync(rpcOptions);
        ChainOutPoint funding = await chain.GetWalletFundingOutPoint();
        var chainOptions = new ScooterCoinChainOptions
        {
            InitialFundingOutPoint = funding,
            ExpectedGenesisHash = probe.GenesisHash,
            RequiredConfirmationDepth = 2,
        };
        var signatures = new SyntheticSignatureProvider();
        var sourceRegister = new RegisterReference(
            "postgresql",
            "00000000-0000-0000-0000-000000000001",
            "vdo-sql-register-v1");
        IssueCommand source = new SyntheticRegisterFixture(signatures, sourceRegister).Issue("live-regtest-anchor");
        using var anchor = new ScooterCoinAnchor(chain, signatures, signatures, chainOptions);

        VdoReceipt receipt = await anchor.AnchorHead(source.Object, [source.Event]);
        await chain.MineRegtestBlocks(2);
        receipt = await anchor.RefreshReceipt(receipt, source.Event);

        Assert.Equal(FinalityStatus.Final, receipt.Status);
        Assert.True(receipt.Details.GetProperty("confirmation_depth").GetInt32() >= 2);
        string blockHash = receipt.Details.GetProperty("block_hash").GetString()!;
        byte[] rawHeader = await chain.GetRawBlockHeader(blockHash);
        Assert.True(ScooterCoinRpcReceiptVerifier.VerifyAnchor(receipt, rawHeader));
    }
}
