// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using Vdo.Core;
using Vdo.Register.Abstractions;

namespace Vdo.Register.ScooterCoin;

/// <summary>Anchors another register's head hash without asserting ownership or authoritative transfer validity.</summary>
public sealed class ScooterCoinAnchor : IDisposable
{
    private readonly IScooterCoinChain _chain;
    private readonly ISignatureVerifier _signatureVerifier;
    private readonly IReceiptSigner _receiptSigner;
    private readonly ScooterCoinChainOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ChainOutPoint _nextFundingOutPoint;
    private PendingAnchor? _pendingAnchor;

    public ScooterCoinAnchor(
        IScooterCoinChain chain,
        ISignatureVerifier signatureVerifier,
        IReceiptSigner receiptSigner,
        ScooterCoinChainOptions options,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(chain);
        ArgumentNullException.ThrowIfNull(signatureVerifier);
        ArgumentNullException.ThrowIfNull(receiptSigner);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate(chain);
        _chain = chain;
        _signatureVerifier = signatureVerifier;
        _receiptSigner = receiptSigner;
        _options = options;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _nextFundingOutPoint = options.InitialFundingOutPoint;
    }

    public async Task<VdoReceipt> AnchorHead(
        VdoObject value,
        IReadOnlyList<VdoHistoryEvent> history,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(history);
        try
        {
            if (value.Register.Track == ScooterCoinTransactions.Track)
            {
                throw new RegisterException(RegisterErrorCodes.PolicyDenied);
            }

            VdoHead head = VdoHistory.Replay(value, history);
            SignatureRules.VerifyHistory(value, history, _signatureVerifier);
            VdoHistoryEvent headEvent = history[^1];
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                BuiltScooterCoinTransaction transaction;
                ChainTransactionObservation observation;
                if (_pendingAnchor is not null)
                {
                    if (_pendingAnchor.ObjectId != value.ObjectId || _pendingAnchor.EventHash != head.EventHash)
                    {
                        throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
                    }

                    transaction = _pendingAnchor.Transaction;
                    ChainTransactionObservation? existing = await _chain.GetTransaction(
                        transaction.TransactionId,
                        cancellationToken).ConfigureAwait(false);
                    if (existing is null)
                    {
                        await Submit(transaction, cancellationToken).ConfigureAwait(false);
                    }

                    observation = existing ?? await GetObservation(transaction.TransactionId, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    ChainUnspentOutput funding = await GetFunding(cancellationToken).ConfigureAwait(false);
                    transaction = await ScooterCoinTransactions.CreateAnchor(
                        _chain,
                        _nextFundingOutPoint,
                        funding,
                        head.EventHash,
                        _options.FundingScript,
                        cancellationToken).ConfigureAwait(false);
                    _pendingAnchor = new PendingAnchor(value.ObjectId, head.EventHash, transaction);
                    await Submit(transaction, cancellationToken).ConfigureAwait(false);
                    observation = await GetObservation(transaction.TransactionId, cancellationToken).ConfigureAwait(false);
                }

                VdoReceipt receipt = await ReceiptFactory.Create(
                    _chain,
                    _receiptSigner,
                    _options,
                    value.ObjectId,
                    headEvent,
                    "anchor",
                    ScooterCoinTransactions.AnchorProtocol,
                    transaction.TransactionId,
                    transaction.RawTransaction,
                    transaction.OutputIndex,
                    observation,
                    Now(),
                    cancellationToken).ConfigureAwait(false);
                _nextFundingOutPoint = new ChainOutPoint(transaction.TransactionId, transaction.FundingChangeIndex);
                _pendingAnchor = null;
                return receipt;
            }
            finally
            {
                _ = _gate.Release();
            }
        }
        catch (VdoFormatException exception)
        {
            throw new RegisterException(exception.ErrorCode);
        }
    }

    public async Task<VdoReceipt> RefreshReceipt(
        VdoReceipt receipt,
        VdoHistoryEvent historyEvent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        ArgumentNullException.ThrowIfNull(historyEvent);
        if (receipt.ProtocolVersion != ScooterCoinTransactions.AnchorProtocol || receipt.Role != "anchor" ||
            receipt.EventHash != historyEvent.EventHash)
        {
            throw new RegisterException(RegisterErrorCodes.InvalidEvent);
        }

        string transactionId = receipt.Details.GetProperty("txid").GetString()!;
        int outputIndex = receipt.Details.GetProperty("output_index").GetInt32();
        ChainTransactionObservation observation = await GetObservation(transactionId, cancellationToken).ConfigureAwait(false);
        VdoReceipt refreshed = await ReceiptFactory.Create(
            _chain,
            _receiptSigner,
            _options,
            receipt.ObjectId,
            historyEvent,
            "anchor",
            ScooterCoinTransactions.AnchorProtocol,
            transactionId,
            Base64Url.Decode(receipt.Details.GetProperty("raw_transaction").GetString()!),
            outputIndex,
            observation,
            Now(),
            cancellationToken).ConfigureAwait(false);
        if (receipt.Status == FinalityStatus.Final && refreshed.Status != FinalityStatus.Final)
        {
            throw new RegisterException(ScooterCoinErrorCodes.Reorged);
        }

        return refreshed;
    }

    private async Task Submit(BuiltScooterCoinTransaction transaction, CancellationToken cancellationToken)
    {
        ChainSubmissionResult submission = await _chain.SubmitTransaction(transaction.RawTransaction, cancellationToken).ConfigureAwait(false);
        if (submission.Status is ChainSubmissionStatus.Conflicting or ChainSubmissionStatus.Invalid)
        {
            throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
        }
    }

    private async Task<ChainUnspentOutput> GetFunding(CancellationToken cancellationToken) =>
        await _chain.GetUnspentOutput(_nextFundingOutPoint, cancellationToken).ConfigureAwait(false)
        ?? throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);

    private async Task<ChainTransactionObservation> GetObservation(string transactionId, CancellationToken cancellationToken) =>
        await _chain.GetTransaction(transactionId, cancellationToken).ConfigureAwait(false)
        ?? throw new RegisterException(ScooterCoinErrorCodes.TransactionDropped);

    public void Dispose() => _gate.Dispose();

    private DateTimeOffset Now()
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        return new DateTimeOffset(now.Ticks - now.Ticks % TimeSpan.TicksPerMillisecond, TimeSpan.Zero);
    }

    private sealed record PendingAnchor(Guid ObjectId, string EventHash, BuiltScooterCoinTransaction Transaction);
}
