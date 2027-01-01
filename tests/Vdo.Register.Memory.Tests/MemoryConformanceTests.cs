// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using Vdo.Core;
using Vdo.Register.Abstractions;
using Vdo.Register.Conformance;
using Vdo.Register.Memory;

namespace Vdo.Register.Memory.Tests;

[Trait("Adapter", "Memory")]
public sealed class MemoryConformanceTests : RegisterConformanceTests
{
    public MemoryConformanceTests()
        : base(new MemoryRegisterAdapterFactory())
    {
    }
}

public sealed class MemoryRegisterAdapterFactory : IRegisterAdapterFactory
{
    public RegisterReference Register { get; } =
        new("memory", "synthetic-memory-conformance", MemoryRegister.ProtocolVersion);

    public IRegister Create()
    {
        var signatures = new SyntheticSignatureProvider();
        return new MemoryRegister(Register.Network, signatures, signatures, new FixedTimeProvider());
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
    }
}
