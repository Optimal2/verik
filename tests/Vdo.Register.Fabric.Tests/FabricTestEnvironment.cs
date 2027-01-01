// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using Vdo.Core;
using Vdo.Register.Abstractions;
using Vdo.Register.Conformance;

namespace Vdo.Register.Fabric.Tests;

internal sealed class FabricTestEnvironment : IDisposable
{
    internal const string Channel = "vdo-synthetic-channel";
    internal const string Genesis = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";
    internal const string PackageId = "vdo-fabric-chaincode-v1:00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";

    internal FabricTestEnvironment()
    {
        Signatures = new SyntheticSignatureProvider();
        Org1 = new SimulatedFabricIdentity("Org1MSP");
        Org2 = new SimulatedFabricIdentity("Org2MSP");
        Org3 = new SimulatedFabricIdentity("Org3MSP");
        Options = new FabricRegisterOptions
        {
            ChannelId = Channel,
            GenesisHash = Genesis,
            PackageId = PackageId,
        };
        Ledger = new FabricLedgerSimulator(Options, [Org1, Org2], Signatures);
        Gateway = new SimulatedFabricGateway(Ledger, Org1);
        Register = new FabricRegister(Gateway, Signatures, Signatures, Options, new FixedTimeProvider());
    }

    internal SyntheticSignatureProvider Signatures { get; }
    internal SimulatedFabricIdentity Org1 { get; }
    internal SimulatedFabricIdentity Org2 { get; }
    internal SimulatedFabricIdentity Org3 { get; }
    internal FabricRegisterOptions Options { get; }
    internal FabricLedgerSimulator Ledger { get; }
    internal SimulatedFabricGateway Gateway { get; }
    internal FabricRegister Register { get; }
    internal RegisterReference RegisterReference => new("fabric", Options.Network, FabricRegister.ProtocolVersion);
    internal SyntheticRegisterFixture Fixture() => new(Signatures, RegisterReference);

    internal SimulatedFabricGateway UnauthorizedGateway() => new(Ledger, Org3);

    internal FabricMspTrustArchive TrustArchive() => new(
        Channel, Genesis, Options.ChaincodeName, Options.ChaincodeVersion, PackageId,
        ["Org1MSP", "Org2MSP"], ["Org1MSP", "Org2MSP"],
        [Anchor(Org1), Anchor(Org2)]);

    internal static FabricMspTrustAnchor Anchor(SimulatedFabricIdentity identity) => new(
        identity.MspId, identity.CertificatePem,
        new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero),
        new DateTimeOffset(2035, 1, 1, 0, 0, 0, TimeSpan.Zero));

    public void Dispose()
    {
        Org1.Dispose();
        Org2.Dispose();
        Org3.Dispose();
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 8, 13, 0, 0, TimeSpan.Zero);
    }
}
