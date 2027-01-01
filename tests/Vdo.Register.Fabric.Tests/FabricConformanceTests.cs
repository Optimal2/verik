// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using Vdo.Core;
using Vdo.Register.Abstractions;
using Vdo.Register.Conformance;

namespace Vdo.Register.Fabric.Tests;

[Trait("Adapter", "Fabric")]
[Trait("KraverFabricSim", "true")]
public sealed class FabricConformanceTests : RegisterConformanceTests
{
    public FabricConformanceTests()
        : base(new FabricRegisterAdapterFactory())
    {
    }
}

public sealed class FabricRegisterAdapterFactory : IRegisterAdapterFactory
{
    public RegisterReference Register { get; } = new("fabric", FabricTestEnvironment.Channel + ":" + FabricTestEnvironment.Genesis, FabricRegister.ProtocolVersion);

    public IRegister Create() => new FabricTestEnvironment().Register;
}
