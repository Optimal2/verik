// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vdo.Core;
using Vdo.Register.Abstractions;
using Vdo.Register.Conformance;
using Vdo.Register.ScooterCoin;
using Vdo.Register.ScooterCoin.Node.Tests;

namespace Vdo.Service.Tests;

[Trait("Adapter", "ScooterCoinRpcService")]
public sealed class ServiceScooterCoinRpcConformanceTests : RegisterConformanceTests, IDisposable
{
    private readonly ServiceScooterCoinRpcRegisterAdapterFactory _factory;

    public ServiceScooterCoinRpcConformanceTests()
        : this(new ServiceScooterCoinRpcRegisterAdapterFactory())
    {
    }

    private ServiceScooterCoinRpcConformanceTests(ServiceScooterCoinRpcRegisterAdapterFactory factory)
        : base(factory)
    {
        _factory = factory;
    }

    public void Dispose() => _factory.Dispose();
}

public sealed class ServiceScooterCoinRpcRegisterAdapterFactory : IRegisterAdapterFactory, IDisposable
{
    private readonly ConcurrentBag<ServiceFixture> _fixtures = [];

    public RegisterReference Register { get; } = new(
        "scootercoin",
        "regtest",
        ScooterCoinRegister.ProtocolVersion);

    public IRegister Create()
    {
        var node = new FakeScooterCoinNode();
        var fixture = new ServiceFixture(
            adapter: "scootercoin",
            configureServices: UseConformanceSignatures,
            rpc: ServiceRpcTestEnvironment.Settings(node),
            rpcHandler: ServiceRpcTestEnvironment.Handler(node));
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
