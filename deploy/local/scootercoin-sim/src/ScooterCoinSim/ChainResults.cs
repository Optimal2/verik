// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

namespace ScooterCoinSim;

public enum MempoolSubmissionStatus
{
    Accepted,
    AlreadyKnown,
    Conflicting,
    Invalid,
}

public sealed record MempoolSubmissionResult(
    MempoolSubmissionStatus Status,
    string? ConflictingTransactionId,
    string? Error);

public enum TransactionChainStatus
{
    Unknown,
    Pending,
    Confirmed,
    Reorged,
}

public sealed record TransactionObservation(
    TransactionChainStatus Status,
    int ConfirmationDepth,
    string? BlockHash,
    long? BlockHeight);

public sealed record UnspentOutput(OutPoint OutPoint, TransactionOutput Output);

/// <summary>Describes the active-chain change caused by a longer competing branch.</summary>
public sealed record ReorganizationReport(
    string PreviousTipHash,
    string NewTipHash,
    string CommonAncestorHash,
    IReadOnlyList<string> DisconnectedBlockHashes,
    IReadOnlyList<string> ConnectedBlockHashes,
    IReadOnlyList<string> DisconnectedTransactionIds,
    IReadOnlyList<string> ConnectedTransactionIds,
    IReadOnlyList<UnspentOutput> UnspentOutputsAfterReorganization);

public sealed record BlockProductionResult(
    Block Block,
    bool BecameActiveTip,
    IReadOnlyList<string> IncludedTransactionIds,
    ReorganizationReport? Reorganization);

/// <summary>Describes a deterministic tip reorganization and any explicit remining step.</summary>
public sealed record ScriptedReorganizationResult(
    ReorganizationReport Reorganization,
    IReadOnlyList<Block> CompetingBlocks,
    IReadOnlyList<string> ReturnedTransactionIds,
    Block? ReminingBlock);
