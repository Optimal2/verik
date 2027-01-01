// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

namespace Vdo.Demo;

internal sealed partial class DemoRuntime
{
    internal Task<DemoAction> CreateSqlAnchorObjectAsync(CancellationToken cancellationToken) =>
        SqlAnchorActionAsync(demo => demo.CreateObjectAsync(cancellationToken), cancellationToken);

    internal Task<DemoAction> AppendSqlAnchorTransferAsync(CancellationToken cancellationToken) =>
        SqlAnchorActionAsync(demo => demo.AppendTransferAsync(cancellationToken), cancellationToken);

    internal Task<DemoAction> AnchorSqlBatchAsync(CancellationToken cancellationToken) =>
        SqlAnchorActionAsync(demo => demo.AnchorBatchAsync(cancellationToken), cancellationToken);

    internal Task<DemoAction> ExportSqlAnchorProofAsync(CancellationToken cancellationToken) =>
        SqlAnchorActionAsync(demo => demo.ExportAndVerifyAsync(cancellationToken), cancellationToken);

    internal Task<DemoAction> TamperSqlAnchorEventAsync(CancellationToken cancellationToken) =>
        SqlAnchorActionAsync(demo => demo.TamperStoredTransferAndVerifyAsync(cancellationToken), cancellationToken);

    internal Task<DemoAction> VerifySqlAnchorOriginalAsync(CancellationToken cancellationToken) =>
        SqlAnchorActionAsync(demo => demo.VerifyOriginalAsync(cancellationToken), cancellationToken);

    internal byte[] SqlAnchorProofBytes(string kind) => RequireSqlAnchoring().ProofBytes(kind);

    internal byte[] SqlAnchorTrustBytes() => RequireSqlAnchoring().TrustBytes();

    private async Task<DemoAction> SqlAnchorActionAsync(
        Func<SqlAnchoringDemo, Task<System.Text.Json.JsonElement>> action,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var result = await action(RequireSqlAnchoring()).ConfigureAwait(false);
            return new DemoAction(BuildState(), result, []);
        }
        finally
        {
            _ = _gate.Release();
        }
    }
}
