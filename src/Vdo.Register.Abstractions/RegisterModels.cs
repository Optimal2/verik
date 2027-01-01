// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Diagnostics.CodeAnalysis;
using Vdo.Core;

namespace Vdo.Register.Abstractions;

public static class FinalityStatus
{
    public const string Pending = "pending";
    public const string Final = "final";
    public const string Reorged = "reorged";
}

public static class ObjectState
{
    public const string Active = "active";
    public const string Revoked = "revoked";
}

public sealed record IssueCommand(
    [SuppressMessage("Design", "CA1720:Identifier contains type name", Justification = "Object is the protocol field name.")]
    VdoObject Object,
    VdoHistoryEvent Event,
    string IdempotencyKey);

public sealed record TransferCommand(
    VdoHistoryEvent Event,
    string ExpectedPreviousHash,
    string IdempotencyKey);

public sealed record RevokeCommand(
    VdoHistoryEvent Event,
    string ExpectedPreviousHash,
    string IdempotencyKey);

public sealed record CommitResult(
    string Status,
    string EventHash,
    long Sequence,
    VdoReceipt Receipt);

public sealed record ObjectRecord(
    [SuppressMessage("Design", "CA1720:Identifier contains type name", Justification = "Object is the protocol field name.")]
    VdoObject Object,
    string ObjectHash);

public sealed record HeadRecord(
    long Sequence,
    string EventHash,
    string State,
    KeyReference Owner,
    string ReceiptStatus);

public sealed record HistoryPage(
    IReadOnlyList<VdoHistoryEvent> Events,
    long? NextAfterSequence);

public sealed record ReplayEntry(
    string Cursor,
    [SuppressMessage("Design", "CA1720:Identifier contains type name", Justification = "Object is the protocol field name.")]
    VdoObject Object,
    VdoHistoryEvent Event);

public sealed record ReplayPage(
    IReadOnlyList<ReplayEntry> Entries,
    string? NextCursor);
