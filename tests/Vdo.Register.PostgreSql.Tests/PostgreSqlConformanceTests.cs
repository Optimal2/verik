// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using Vdo.Core;
using Vdo.Register.Abstractions;
using Vdo.Register.Conformance;

namespace Vdo.Register.PostgreSql.Tests;

[Collection(PostgreSqlClusterFixture.CollectionName)]
[Trait("Adapter", "PostgreSql")]
public sealed class PostgreSqlConformanceTests : RegisterConformanceTests, IAsyncLifetime
{
    private readonly PostgreSqlRegisterAdapterFactory _factory;

    public PostgreSqlConformanceTests(PostgreSqlClusterFixture cluster)
        : this(new PostgreSqlRegisterAdapterFactory(cluster))
    {
    }

    private PostgreSqlConformanceTests(PostgreSqlRegisterAdapterFactory factory)
        : base(factory)
    {
        _factory = factory;
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _factory.DisposeAsync();
}

public sealed class PostgreSqlRegisterAdapterFactory : IRegisterAdapterFactory, IAsyncDisposable
{
    private readonly PostgreSqlClusterFixture _cluster;
    private readonly Lazy<Task<PostgreSqlTestDatabase>> _database;

    public PostgreSqlRegisterAdapterFactory(PostgreSqlClusterFixture cluster)
    {
        _cluster = cluster;
        Register = new RegisterReference(
            "postgresql", Guid.NewGuid().ToString("D"), PostgreSqlRegister.ProtocolVersion);
        _database = new Lazy<Task<PostgreSqlTestDatabase>>(
            () => PostgreSqlTestDatabase.CreateAsync(_cluster), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public RegisterReference Register { get; }

    public IRegister Create()
    {
        var database = _database.Value.GetAwaiter().GetResult();
        return PostgreSqlAdapterTestData.CreateRegister(database, Register.Network);
    }

    public async ValueTask DisposeAsync()
    {
        if (_database.IsValueCreated)
        {
            await (await _database.Value).DisposeAsync();
        }
    }
}

internal static class PostgreSqlAdapterTestData
{
    private static readonly DateTimeOffset FixedTime = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

    public static PostgreSqlRegister CreateRegister(
        PostgreSqlTestDatabase database,
        string network,
        IPostgreSqlWriteHook? writeHook = null,
        PostgreSqlRegisterOptions? options = null,
        RegisterReference? registerBindingOverride = null)
    {
        var signatures = new SyntheticSignatureProvider();
        return new PostgreSqlRegister(
            database.ApplicationConnectionString,
            network,
            signatures,
            signatures,
            options ?? new PostgreSqlRegisterOptions { RetryBaseDelay = TimeSpan.FromMilliseconds(1) },
            new FixedTimeProvider(),
            writeHook,
            registerBindingOverride);
    }

    public static RegisterReference Register(string network) =>
        new("postgresql", network, PostgreSqlRegister.ProtocolVersion);

    private sealed class FixedTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => FixedTime;
    }
}
