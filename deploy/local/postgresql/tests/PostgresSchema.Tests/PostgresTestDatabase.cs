// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Data;

namespace PostgresSchema.Tests;

public sealed class PostgresTestDatabase : IAsyncDisposable
{
    private readonly PostgresClusterFixture cluster;

    private PostgresTestDatabase(PostgresClusterFixture cluster, string databaseName)
    {
        this.cluster = cluster;
        DatabaseName = databaseName;
    }

    public string DatabaseName { get; }
    public static string MigrationDirectory => Path.Combine(AppContext.BaseDirectory, "migrations");

    public static async Task<PostgresTestDatabase> CreateAsync(PostgresClusterFixture cluster)
    {
        string databaseName = $"vdo_test_{Guid.NewGuid():N}";
        await using (NpgsqlConnection administrator = await cluster.OpenSuperuserAsync("postgres"))
        await using (NpgsqlCommand create = administrator.CreateCommand())
        {
            create.CommandText = $"CREATE DATABASE {databaseName};";
            await create.ExecuteNonQueryAsync();
        }

        var database = new PostgresTestDatabase(cluster, databaseName);
        try
        {
            await database.ApplyMigrationsAsync();
            await using NpgsqlConnection connection = await database.OpenSuperuserAsync();
            await using NpgsqlCommand grant = connection.CreateCommand();
            grant.CommandText = $"GRANT vdo_app TO {PostgresClusterFixture.ApplicationLoginName};";
            await grant.ExecuteNonQueryAsync();
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    public async Task ApplyMigrationsAsync(string? directory = null)
    {
        await using NpgsqlConnection connection = await OpenSuperuserAsync();
        await PostgresMigrationRunner.ApplyAsync(connection, directory ?? MigrationDirectory);
    }

    public async Task<NpgsqlConnection> OpenSuperuserAsync() => await cluster.OpenSuperuserAsync(DatabaseName);
    public async Task<NpgsqlConnection> OpenApplicationAsync() => await cluster.OpenApplicationAsync(DatabaseName);

    public static async Task<NpgsqlTransaction> BeginSerializableAsync(NpgsqlConnection connection) =>
        await connection.BeginTransactionAsync(IsolationLevel.Serializable);

    public async ValueTask DisposeAsync()
    {
        await using NpgsqlConnection administrator = await cluster.OpenSuperuserAsync("postgres");
        await using NpgsqlCommand drop = administrator.CreateCommand();
        drop.CommandText = $"DROP DATABASE IF EXISTS {DatabaseName} WITH (FORCE);";
        await drop.ExecuteNonQueryAsync();
    }
}
