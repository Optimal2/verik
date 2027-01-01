// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using Vdo.Register.PostgreSql.Migrations;

namespace Vdo.Register.PostgreSql.Tests;

public sealed class PostgreSqlTestDatabase : IAsyncDisposable
{
    private readonly PostgreSqlClusterFixture _cluster;

    private PostgreSqlTestDatabase(PostgreSqlClusterFixture cluster, string databaseName)
    {
        _cluster = cluster;
        DatabaseName = databaseName;
    }

    public string DatabaseName { get; }
    public string ApplicationConnectionString => _cluster.ConnectionString(DatabaseName, application: true);
    public static string MigrationDirectory => Path.Combine(AppContext.BaseDirectory, "migrations");

    public static async Task<PostgreSqlTestDatabase> CreateAsync(PostgreSqlClusterFixture cluster)
    {
        var database = await CreateEmptyAsync(cluster);
        try
        {
            await database.ApplyMigrationsAsync(MigrationDirectory);
            await database.GrantApplicationAccessAsync();
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    public static async Task<PostgreSqlTestDatabase> CreateEmptyAsync(PostgreSqlClusterFixture cluster)
    {
        var databaseName = $"vdo_adapter_{Guid.NewGuid():N}";
        await using var administrator = await cluster.OpenSuperuserAsync("postgres");
        await using var create = administrator.CreateCommand();
        create.CommandText = $"CREATE DATABASE {databaseName};";
        await create.ExecuteNonQueryAsync();
        return new PostgreSqlTestDatabase(cluster, databaseName);
    }

    public static async Task<PostgreSqlTestDatabase> RestoreAsync(
        PostgreSqlClusterFixture cluster,
        string backupPath)
    {
        var database = await CreateEmptyAsync(cluster);
        try
        {
            await cluster.RunDatabaseBinaryAsync(
                "pg_restore", database.DatabaseName, ["--exit-on-error", backupPath]);
            await database.GrantApplicationAccessAsync();
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    public Task ApplyMigrationsAsync(string directory) => ApplyMigrationsCoreAsync(directory);

    public Task BackupAsync(string destination) =>
        _cluster.RunDatabaseBinaryAsync(
            "pg_dump", DatabaseName, ["--format=custom", "--file", destination]);

    private async Task ApplyMigrationsCoreAsync(string directory)
    {
        await using var connection = await OpenSuperuserAsync();
        await PostgresMigrationRunner.ApplyAsync(connection, directory);
    }

    public async Task GrantApplicationAccessAsync()
    {
        await using var connection = await OpenSuperuserAsync();
        await using var grant = connection.CreateCommand();
        grant.CommandText = $"GRANT vdo_app TO {PostgreSqlClusterFixture.ApplicationLoginName};";
        await grant.ExecuteNonQueryAsync();
    }

    public Task<NpgsqlConnection> OpenSuperuserAsync() => _cluster.OpenSuperuserAsync(DatabaseName);
    public Task<NpgsqlConnection> OpenApplicationAsync() => _cluster.OpenApplicationAsync(DatabaseName);

    public async Task<long> CountAsync(string tableName)
    {
        if (tableName is not ("vdo_events" or "vdo_objects" or "vdo_idempotency" or "vdo_receipts"))
        {
            throw new ArgumentOutOfRangeException(nameof(tableName));
        }
        await using var connection = await OpenSuperuserAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT count(*) FROM vdo.{tableName};";
        return (long)(await command.ExecuteScalarAsync())!;
    }

    public async ValueTask DisposeAsync()
    {
        await using var administrator = await _cluster.OpenSuperuserAsync("postgres");
        await using var drop = administrator.CreateCommand();
        drop.CommandText = $"DROP DATABASE IF EXISTS {DatabaseName} WITH (FORCE);";
        await drop.ExecuteNonQueryAsync();
    }
}
