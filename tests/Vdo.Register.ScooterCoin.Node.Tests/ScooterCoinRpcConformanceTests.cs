// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using Vdo.Core;
using Vdo.Register.Abstractions;
using Vdo.Register.Conformance;

namespace Vdo.Register.ScooterCoin.Node.Tests;

[Trait("Adapter", "ScooterCoinRpcFake")]
public sealed class ScooterCoinRpcConformanceTests : RegisterConformanceTests
{
    public ScooterCoinRpcConformanceTests()
        : base(new ScooterCoinRpcRegisterAdapterFactory())
    {
    }
}

public sealed class ScooterCoinRpcRegisterAdapterFactory : IRegisterAdapterFactory
{
    public RegisterReference Register { get; } = new(
        "scootercoin",
        "regtest",
        ScooterCoinRegister.ProtocolVersion);

    public IRegister Create()
    {
        FakeNodeEnvironment environment = FakeNodeEnvironment.Create().GetAwaiter().GetResult();
        var chain = new RpcConformanceChain(environment.Chain);
        return new ScooterCoinRegister(
            chain,
            environment.Signatures,
            environment.Signatures,
            environment.Options,
            new FakeNodeEnvironment.FixedTimeProvider());
    }
}
