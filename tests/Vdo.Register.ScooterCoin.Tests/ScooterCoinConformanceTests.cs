// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using Vdo.Core;
using Vdo.Register.Abstractions;
using Vdo.Register.Conformance;

namespace Vdo.Register.ScooterCoin.Tests;

[Trait("Adapter", "ScooterCoinSim")]
public sealed class ScooterCoinConformanceTests : RegisterConformanceTests
{
    public ScooterCoinConformanceTests()
        : base(new ScooterCoinRegisterAdapterFactory())
    {
    }
}

public sealed class ScooterCoinRegisterAdapterFactory : IRegisterAdapterFactory
{
    public RegisterReference Register { get; } = new(
        ScooterCoinTransactionsForTests.Track,
        ScooterCoinChainOptions.SimnetChainId,
        ScooterCoinRegister.ProtocolVersion);

    public IRegister Create() => new ScooterCoinTestEnvironment().Register;
}

internal static class ScooterCoinTransactionsForTests
{
    internal const string Track = "scootercoin";
}
