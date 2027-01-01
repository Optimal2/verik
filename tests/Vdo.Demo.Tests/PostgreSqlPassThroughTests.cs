// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using Vdo.Register.PostgreSql.Tests;
using Xunit;

namespace Vdo.Demo.Tests;

[CollectionDefinition(PostgreSqlClusterFixture.CollectionName)]
public sealed class DemoPostgresFixtureDefinition : ICollectionFixture<PostgreSqlClusterFixture>
{
}

[Collection(PostgreSqlClusterFixture.CollectionName)]
[Trait("KraverPostgres", "true")]
public sealed class PostgreSqlPassThroughTests(PostgreSqlClusterFixture cluster)
{
    [Fact]
    public async Task Register_postgresql_passes_through_and_reset_never_deletes_existing_rows()
    {
        await using var database = await PostgreSqlTestDatabase.CreateAsync(cluster);
        await using var demo = new DemoFixture("postgresql", database.ApplicationConnectionString);
        var state = await demo.StateAsync();
        Assert.Equal("postgresql", state.GetProperty("register").GetProperty("adapter").GetString());
        Assert.Equal("vdo-sql-register-v1", state.GetProperty("register").GetProperty("protocol_version").GetString());
        Assert.True(state.GetProperty("register").GetProperty("persistent").GetBoolean());
        var first = await demo.IssueAsync();
        var firstId = first.GetProperty("state").GetProperty("object_id").GetGuid();
        Assert.Equal(1, await database.CountAsync("vdo_objects"));
        Assert.Equal(1, await database.CountAsync("vdo_events"));
        var reset = await demo.PostAsync("/demo/api/reset");
        Assert.Equal("postgresql", reset.Body.GetProperty("state").GetProperty("register").GetProperty("adapter").GetString());
        Assert.Equal(1, await database.CountAsync("vdo_objects"));
        Assert.Equal(1, await database.CountAsync("vdo_events"));
        var second = await demo.IssueAsync();
        Assert.NotEqual(firstId, second.GetProperty("state").GetProperty("object_id").GetGuid());
        Assert.Equal(2, await database.CountAsync("vdo_objects"));
        Assert.Equal(2, await database.CountAsync("vdo_events"));
    }
}
