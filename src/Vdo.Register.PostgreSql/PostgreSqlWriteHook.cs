// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using Npgsql;

namespace Vdo.Register.PostgreSql;

/// <summary>Internal test seam for real transaction boundaries. Production construction uses no hook.</summary>
internal interface IPostgreSqlWriteHook
{
    Task BeforeTransactionAsync(
        string operation,
        int attempt,
        NpgsqlConnection connection,
        CancellationToken cancellationToken) => Task.CompletedTask;

    Task BeforeExecuteAsync(
        string operation,
        int attempt,
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken) => Task.CompletedTask;

    Task BeforeCommitAsync(
        string operation,
        int attempt,
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken) => Task.CompletedTask;

    Task AfterCommitAsync(
        string operation,
        int attempt,
        CancellationToken cancellationToken) => Task.CompletedTask;
}
