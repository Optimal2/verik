// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using Vdo.Core;

namespace Vdo.Register.ScooterCoin;

/// <summary>
/// Optional construction boundary for chains whose node must create and decode transactions.
/// The register never interprets a node-specific wire representation through this interface.
/// </summary>
public interface IScooterCoinTransactionBuilder
{
    Task<BuiltScooterCoinTransaction> BuildAnchor(
        ChainOutPoint fundingOutPoint,
        ChainUnspentOutput funding,
        string eventHash,
        string fundingScript,
        CancellationToken cancellationToken = default);

    Task<BuiltScooterCoinTransaction> BuildIssue(
        ChainOutPoint fundingOutPoint,
        ChainUnspentOutput funding,
        Guid objectId,
        string eventHash,
        KeyReference recipient,
        string fundingScript,
        CancellationToken cancellationToken = default);

    Task<BuiltScooterCoinTransaction> BuildNext(
        ChainOutPoint previousObjectOutPoint,
        ChainOutPoint fundingOutPoint,
        ChainUnspentOutput funding,
        Guid objectId,
        string eventHash,
        KeyReference recipient,
        string fundingScript,
        CancellationToken cancellationToken = default);
}

/// <summary>A node-built transaction and the output positions confirmed by the node decoder.</summary>
public sealed record BuiltScooterCoinTransaction(
    string TransactionId,
    byte[] RawTransaction,
    int OutputIndex,
    int FundingChangeIndex);
