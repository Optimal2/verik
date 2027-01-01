// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

namespace Vdo.Register.Abstractions;

public interface IRegister
{
    Task<CommitResult> Issue(IssueCommand command, CancellationToken cancellationToken = default);

    Task<CommitResult> Transfer(TransferCommand command, CancellationToken cancellationToken = default);

    Task<CommitResult> Revoke(RevokeCommand command, CancellationToken cancellationToken = default);

    Task<ObjectRecord> GetObject(Guid objectId, CancellationToken cancellationToken = default);

    Task<HistoryPage> GetHistory(
        Guid objectId,
        long afterSequence,
        int limit,
        CancellationToken cancellationToken = default);

    Task<HeadRecord> GetHead(Guid objectId, CancellationToken cancellationToken = default);

    Task<Vdo.Core.VdoReceipt> GetReceipt(
        Guid objectId,
        string eventHash,
        CancellationToken cancellationToken = default);

    Task<ReplayPage> Replay(
        string? afterCursor,
        int limit,
        CancellationToken cancellationToken = default);
}
