// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Diagnostics.CodeAnalysis;
using Vdo.Core;

namespace Vdo.Register.ScooterCoin;

/// <summary>A versioned, secret-free logical index backup; the chain snapshot is held separately.</summary>
public sealed record ScooterCoinRegisterBackup(
    string Format,
    ChainOutPoint NextFundingOutPoint,
    IReadOnlyList<ScooterCoinObjectBackup> Objects,
    IReadOnlyList<ScooterCoinIdempotencyBackup> Idempotency,
    IReadOnlyList<ScooterCoinReplayBackup> Replay)
{
    public const string CurrentFormat = "vdo-scootercoin-index-backup-v1";
}

public sealed record ScooterCoinObjectBackup(
    [SuppressMessage("Design", "CA1720:Identifier contains type name", Justification = "Object is the protocol field name.")]
    VdoObject Object,
    IReadOnlyList<VdoHistoryEvent> Events,
    IReadOnlyList<string> TransactionIds);

public sealed record ScooterCoinIdempotencyBackup(
    string Key,
    string RequestHash,
    Guid ObjectId,
    string EventHash);

public sealed record ScooterCoinReplayBackup(Guid ObjectId, string EventHash);
