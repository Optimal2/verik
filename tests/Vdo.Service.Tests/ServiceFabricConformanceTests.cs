// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vdo.Core;
using Vdo.Register.Abstractions;
using Vdo.Register.Conformance;
using Vdo.Register.Fabric;

namespace Vdo.Service.Tests;

[Trait("Adapter", "FabricService")]
public sealed class ServiceFabricConformanceTests : RegisterConformanceTests, IDisposable
{
    private readonly ServiceFabricRegisterAdapterFactory _factory;

    public ServiceFabricConformanceTests()
        : this(new ServiceFabricRegisterAdapterFactory())
    {
    }

    private ServiceFabricConformanceTests(ServiceFabricRegisterAdapterFactory factory)
        : base(factory)
    {
        _factory = factory;
    }

    public void Dispose() => _factory.Dispose();
}

public sealed class ServiceFabricRegisterAdapterFactory : IRegisterAdapterFactory, IDisposable
{
    private readonly ConcurrentBag<ServiceFixture> _fixtures = [];

    public RegisterReference Register { get; } = new(
        FabricRegisterOptions.Track,
        ServiceFixture.FabricChannel + ":" + ServiceFixture.FabricGenesis,
        FabricRegister.ProtocolVersion);

    public IRegister Create()
    {
        var fixture = new ServiceFixture(adapter: "fabric", configureServices: UseConformanceSignatures);
        _fixtures.Add(fixture);
        return fixture.Factory.Services.GetRequiredService<IRegister>();
    }

    private static void UseConformanceSignatures(IServiceCollection services)
    {
        var signatures = new SyntheticSignatureProvider();
        services.RemoveAll<ISignatureVerifier>();
        services.RemoveAll<IReceiptSigner>();
        services.AddSingleton<ISignatureVerifier>(signatures);
        services.AddSingleton<IReceiptSigner>(signatures);
    }

    public void Dispose()
    {
        foreach (ServiceFixture fixture in _fixtures)
        {
            fixture.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}
