// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Security.Cryptography;
using Npgsql;

namespace Vdo.Register.PostgreSql.Migrations;

/// <summary>Applies numbered SQL files once and refuses changes to applied files.</summary>
public static class PostgresMigrationRunner
{
    public static async Task ApplyAsync(
        NpgsqlConnection connection,
        string migrationsDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(migrationsDirectory);
        if (connection.State != System.Data.ConnectionState.Open)
        {
            throw new InvalidOperationException("The migration connection must be open.");
        }

        string[] paths = Directory.GetFiles(migrationsDirectory, "*.sql", SearchOption.TopDirectoryOnly)
            .OrderBy(path => Path.GetFileName(path), StringComparer.Ordinal)
            .ToArray();
        if (paths.Length == 0)
        {
            throw new InvalidOperationException($"No SQL migrations were found in '{migrationsDirectory}'.");
        }

        var migrations = paths.Select(path => new MigrationFile(
            Path.GetFileName(path),
            Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant(),
            path)).ToArray();

        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (NpgsqlCommand lockCommand = connection.CreateCommand())
        {
            lockCommand.Transaction = transaction;
            lockCommand.CommandText = "SELECT pg_advisory_xact_lock(514550482539857921);";
            await lockCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (NpgsqlCommand createLedger = connection.CreateCommand())
        {
            createLedger.Transaction = transaction;
            createLedger.CommandText = """
                CREATE TABLE IF NOT EXISTS public.schema_migrations (
                    version text PRIMARY KEY,
                    checksum text NOT NULL,
                    applied_at timestamp with time zone NOT NULL DEFAULT transaction_timestamp(),
                    CONSTRAINT schema_migrations_checksum_format
                        CHECK (checksum ~ '^[0-9a-f]{64}$')
                );
                """;
            await createLedger.ExecuteNonQueryAsync(cancellationToken);
        }

        var applied = new Dictionary<string, string>(StringComparer.Ordinal);
        await using (NpgsqlCommand readLedger = connection.CreateCommand())
        {
            readLedger.Transaction = transaction;
            readLedger.CommandText = "SELECT version, checksum FROM public.schema_migrations;";
            await using NpgsqlDataReader reader = await readLedger.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                applied.Add(reader.GetString(0), reader.GetString(1));
            }
        }

        foreach (MigrationFile migration in migrations)
        {
            if (applied.TryGetValue(migration.Version, out string? checksum)
                && !string.Equals(checksum, migration.Checksum, StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"Applied migration '{migration.Version}' has changed; refusing to continue.");
            }
        }

        foreach (MigrationFile migration in migrations)
        {
            if (applied.ContainsKey(migration.Version))
            {
                continue;
            }

            await using (NpgsqlCommand applyMigration = connection.CreateCommand())
            {
                applyMigration.Transaction = transaction;
                applyMigration.CommandText = await File.ReadAllTextAsync(migration.Path, cancellationToken);
                await applyMigration.ExecuteNonQueryAsync(cancellationToken);
            }

            await using NpgsqlCommand insertLedger = connection.CreateCommand();
            insertLedger.Transaction = transaction;
            insertLedger.CommandText = """
                INSERT INTO public.schema_migrations (version, checksum)
                VALUES ($1, $2);
                """;
            insertLedger.Parameters.AddWithValue(migration.Version);
            insertLedger.Parameters.AddWithValue(migration.Checksum);
            await insertLedger.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private sealed record MigrationFile(string Version, string Checksum, string Path);
}
