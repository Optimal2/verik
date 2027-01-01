// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Security.Cryptography;
using Vdo.Core;
using Vdo.Register.Abstractions;

namespace Vdo.Register.ScooterCoin;

/// <summary>A prepared anchor whose exact bytes can be persisted before the first broadcast.</summary>
public sealed record PreparedScooterCoinAnchor(
    string RootHash,
    ChainOutPoint FundingOutPoint,
    string TransactionId,
    byte[] RawTransaction,
    int OutputIndex,
    int FundingChangeIndex);

/// <summary>Reuses the v1 on-chain anchor commitment for a batch root and adds versioned off-chain batch details.</summary>
public sealed class ScooterCoinBatchAnchor
{
    public const string PostgreSqlReceiptProtocol = "vdo-postgresql-scootercoin-anchor-v1";

    private readonly IScooterCoinChain _chain;
    private readonly IReceiptSigner _receiptSigner;
    private readonly ScooterCoinChainOptions _options;

    public ScooterCoinBatchAnchor(
        IScooterCoinChain chain,
        IReceiptSigner receiptSigner,
        ScooterCoinChainOptions options)
    {
        ArgumentNullException.ThrowIfNull(chain);
        ArgumentNullException.ThrowIfNull(receiptSigner);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate(chain);
        _chain = chain;
        _receiptSigner = receiptSigner;
        _options = options;
    }

    public async Task<PreparedScooterCoinAnchor> PrepareAsync(
        string rootHash,
        ChainOutPoint fundingOutPoint,
        CancellationToken cancellationToken = default)
    {
        _ = Base64Url.DecodeHash(rootHash);
        ArgumentNullException.ThrowIfNull(fundingOutPoint);
        ChainUnspentOutput funding = await _chain.GetUnspentOutput(fundingOutPoint, cancellationToken).ConfigureAwait(false)
            ?? throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
        BuiltScooterCoinTransaction built = await ScooterCoinTransactions.CreateAnchor(
            _chain,
            fundingOutPoint,
            funding,
            rootHash,
            _options.FundingScript,
            cancellationToken).ConfigureAwait(false);
        return new PreparedScooterCoinAnchor(
            rootHash,
            fundingOutPoint,
            built.TransactionId,
            built.RawTransaction,
            built.OutputIndex,
            built.FundingChangeIndex);
    }

    public static PreparedScooterCoinAnchor Restore(
        string rootHash,
        ChainOutPoint fundingOutPoint,
        string transactionId,
        byte[] rawTransaction)
    {
        _ = Base64Url.DecodeHash(rootHash);
        ArgumentNullException.ThrowIfNull(fundingOutPoint);
        ArgumentNullException.ThrowIfNull(rawTransaction);
        if (transactionId.Length != 64 || transactionId.Any(character => !char.IsAsciiDigit(character) && character is not (>= 'a' and <= 'f')) ||
            rawTransaction.Length == 0)
        {
            throw new RegisterException(RegisterErrorCodes.InvalidEvent);
        }

        return new PreparedScooterCoinAnchor(
            rootHash,
            fundingOutPoint,
            transactionId,
            rawTransaction.ToArray(),
            ScooterCoinTransactions.AnchorOutputIndex,
            0);
    }

    public async Task BroadcastAsync(
        PreparedScooterCoinAnchor prepared,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        ChainSubmissionResult submission = await _chain.SubmitTransaction(prepared.RawTransaction, cancellationToken).ConfigureAwait(false);
        if (submission.Status is ChainSubmissionStatus.Conflicting or ChainSubmissionStatus.Invalid)
        {
            throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
        }
    }

    public Task<ChainTransactionObservation?> ObserveAsync(
        PreparedScooterCoinAnchor prepared,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        return _chain.GetTransaction(prepared.TransactionId, cancellationToken);
    }

    public Task<VdoReceipt> CreateReceiptAsync(
        PreparedScooterCoinAnchor prepared,
        Guid objectId,
        VdoHistoryEvent historyEvent,
        Guid batchId,
        long firstRegisterSequence,
        long lastRegisterSequence,
        int eventCount,
        int eventIndex,
        IReadOnlyList<string> batchMerkleBranch,
        ChainTransactionObservation observation,
        DateTimeOffset observedAt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        ArgumentNullException.ThrowIfNull(historyEvent);
        ArgumentNullException.ThrowIfNull(observation);
        ArgumentNullException.ThrowIfNull(batchMerkleBranch);
        if (observation.TransactionId != prepared.TransactionId ||
            !CryptographicOperations.FixedTimeEquals(observation.RawTransaction.Span, prepared.RawTransaction))
        {
            throw new RegisterException(RegisterErrorCodes.InvalidEvent);
        }

        var batchDetails = new Dictionary<string, object?>
        {
            ["batch_id"] = batchId.ToString("D"),
            ["batch_root"] = prepared.RootHash,
            ["first_register_sequence"] = firstRegisterSequence,
            ["last_register_sequence"] = lastRegisterSequence,
            ["batch_event_count"] = eventCount,
            ["batch_merkle_index"] = eventIndex,
            ["batch_merkle_branch"] = batchMerkleBranch,
        };
        return ReceiptFactory.Create(
            _chain,
            _receiptSigner,
            _options,
            objectId,
            historyEvent,
            "anchor",
            PostgreSqlReceiptProtocol,
            prepared.TransactionId,
            prepared.RawTransaction,
            prepared.OutputIndex,
            observation,
            observedAt,
            cancellationToken,
            batchDetails);
    }
}
