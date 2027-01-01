// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using Vdo.Core;

namespace Vdo.Register.PostgreSql;

public sealed record PostgreSqlAnchoringOptions
{
    public int BatchSize { get; init; } = 1_000;

    public int CommandTimeoutSeconds { get; init; } = 30;

    internal void Validate()
    {
        if (BatchSize is < 1 or > PostgreSqlAnchorMerkle.MaxBatchSize || CommandTimeoutSeconds is < 1 or > 300)
        {
            throw new ArgumentException("The PostgreSQL anchoring options are outside their permitted ranges.");
        }
    }
}

public sealed record PostgreSqlAnchorRunResult(
    Guid? BatchId,
    string State,
    int EventCount,
    string? TransactionId);

/// <summary>Supplies only currently final, signed batch-anchor receipts for proof export.</summary>
public interface IPostgreSqlAnchorReceiptSource
{
    Task<IReadOnlyList<VdoReceipt>> GetFinalReceiptsAsync(
        Guid objectId,
        CancellationToken cancellationToken = default);
}
