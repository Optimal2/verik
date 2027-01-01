// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

namespace Vdo.Register.ScooterCoin;

/// <summary>The complete chain boundary used by both ScooterCoin register protocols.</summary>
public interface IScooterCoinChain
{
    string ChainId { get; }

    string GenesisHash { get; }

    Task<ChainSubmissionResult> SubmitTransaction(
        ReadOnlyMemory<byte> rawTransaction,
        CancellationToken cancellationToken = default);

    Task<ChainTransactionObservation?> GetTransaction(
        string transactionId,
        CancellationToken cancellationToken = default);

    Task<ChainBlockHeader?> GetBlockHeader(
        string blockHash,
        CancellationToken cancellationToken = default);

    Task<ChainMerkleProof?> GetMerkleBranch(
        string blockHash,
        string transactionId,
        CancellationToken cancellationToken = default);

    Task<ChainUnspentOutput?> GetUnspentOutput(
        ChainOutPoint outPoint,
        CancellationToken cancellationToken = default);

    Task<ChainTip> GetTip(CancellationToken cancellationToken = default);
}

public sealed record ChainOutPoint(string TransactionId, int OutputIndex)
{
    public override string ToString() => $"{TransactionId}:{OutputIndex.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
}

public enum ChainSubmissionStatus
{
    Accepted,
    AlreadyKnown,
    Conflicting,
    Invalid,
}

public sealed record ChainSubmissionResult(
    ChainSubmissionStatus Status,
    string? ConflictingTransactionId);

public enum ChainTransactionStatus
{
    Unknown,
    Pending,
    Confirmed,
    Reorged,
}

public sealed record ChainTransactionObservation(
    string TransactionId,
    ReadOnlyMemory<byte> RawTransaction,
    ChainTransactionStatus Status,
    int ConfirmationDepth,
    string? BlockHash,
    long? BlockHeight);

public sealed record ChainBlockHeader(
    int Version,
    string PreviousBlockHash,
    string MerkleRoot,
    long Time,
    long Height);

public sealed record ChainMerkleProof(
    IReadOnlyList<string> Branch,
    int TransactionIndex);

public sealed record ChainUnspentOutput(long Value, string Script);

public sealed record ChainTip(string BlockHash, long Height);

/// <summary>
/// Implemented by a chain whose transaction Merkle tree does not use the simulator's byte order. A real
/// Bitcoin-family node hashes the little-endian form of the displayed hashes, so its branches can only be
/// checked by the adapter that produced them.
/// </summary>
public interface IScooterCoinMerkleVerifier
{
    bool VerifyTransactionInclusion(
        string transactionId,
        IReadOnlyList<string> branch,
        int transactionIndex,
        string merkleRoot);
}
