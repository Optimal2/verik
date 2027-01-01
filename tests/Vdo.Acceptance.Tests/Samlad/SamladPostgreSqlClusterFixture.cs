// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using Vdo.Register.PostgreSql.Tests;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Vdo.Acceptance.Tests.Samlad;

public sealed class SamladPostgreSqlClusterFixture : IAsyncLifetime
{
    public PostgreSqlClusterFixture Cluster { get; } = new();

    public Task InitializeAsync() => Cluster.InitializeAsync();

    public Task DisposeAsync() => Cluster.DisposeAsync();
}
