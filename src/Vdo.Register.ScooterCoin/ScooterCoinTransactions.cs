// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using ScooterCoinSim;
using Vdo.Core;

namespace Vdo.Register.ScooterCoin;

internal static class ScooterCoinTransactions
{
    internal const string Track = "scootercoin";
    internal const string AnchorProtocol = "vdo-scootercoin-anchor-v1";
    internal const string TransferProtocol = "vdo-scootercoin-transfer-v1";
    internal const long ObjectOutputValue = 1;
    internal const int ObjectOutputIndex = 0;
    internal const int FundingChangeIndex = 1;
    internal const int AnchorOutputIndex = 1;

    private const string ObjectPrefix = "simkey:vdo1_";

    internal static Transaction BuildIssue(
        ChainOutPoint fundingOutPoint,
        ChainUnspentOutput funding,
        Guid objectId,
        string eventHash,
        KeyReference recipient,
        string fundingScript)
    {
        if (funding.Value <= ObjectOutputValue)
        {
            throw new ArgumentException("The synthetic funding output must exceed one object unit.", nameof(funding));
        }

        return new Transaction(
            [new TransactionInput(Convert(fundingOutPoint))],
            [
                TransactionOutput.PayToSyntheticKey(ObjectOutputValue, ObjectScript(objectId, eventHash, recipient)),
                TransactionOutput.PayToSyntheticKey(funding.Value - ObjectOutputValue, fundingScript),
            ]);
    }

    internal static Transaction BuildNext(
        ChainOutPoint previousObjectOutPoint,
        ChainOutPoint fundingOutPoint,
        ChainUnspentOutput funding,
        Guid objectId,
        string eventHash,
        KeyReference recipient,
        string fundingScript) =>
        new(
            [new TransactionInput(Convert(previousObjectOutPoint)), new TransactionInput(Convert(fundingOutPoint))],
            [
                TransactionOutput.PayToSyntheticKey(ObjectOutputValue, ObjectScript(objectId, eventHash, recipient)),
                TransactionOutput.PayToSyntheticKey(funding.Value, fundingScript),
            ]);

    internal static Transaction BuildAnchor(
        ChainOutPoint fundingOutPoint,
        ChainUnspentOutput funding,
        string eventHash,
        string fundingScript)
    {
        if (funding.Value <= 0)
        {
            throw new ArgumentException("The synthetic funding output must be positive.", nameof(funding));
        }

        return new Transaction(
            [new TransactionInput(Convert(fundingOutPoint))],
            [
                TransactionOutput.PayToSyntheticKey(funding.Value, fundingScript),
                TransactionOutput.CreateDataCarrier(ScooterCoinCommitments.CreateAnchorPayload(eventHash)),
            ]);
    }

    internal static Task<BuiltScooterCoinTransaction> CreateIssue(
        IScooterCoinChain chain,
        ChainOutPoint fundingOutPoint,
        ChainUnspentOutput funding,
        Guid objectId,
        string eventHash,
        KeyReference recipient,
        string fundingScript,
        CancellationToken cancellationToken)
    {
        if (chain is IScooterCoinTransactionBuilder builder)
        {
            return builder.BuildIssue(
                fundingOutPoint, funding, objectId, eventHash, recipient, fundingScript, cancellationToken);
        }

        Transaction transaction = BuildIssue(fundingOutPoint, funding, objectId, eventHash, recipient, fundingScript);
        return Task.FromResult(Built(transaction, ObjectOutputIndex, FundingChangeIndex));
    }

    internal static Task<BuiltScooterCoinTransaction> CreateNext(
        IScooterCoinChain chain,
        ChainOutPoint previousObjectOutPoint,
        ChainOutPoint fundingOutPoint,
        ChainUnspentOutput funding,
        Guid objectId,
        string eventHash,
        KeyReference recipient,
        string fundingScript,
        CancellationToken cancellationToken)
    {
        if (chain is IScooterCoinTransactionBuilder builder)
        {
            return builder.BuildNext(
                previousObjectOutPoint, fundingOutPoint, funding, objectId, eventHash, recipient, fundingScript, cancellationToken);
        }

        Transaction transaction = BuildNext(
            previousObjectOutPoint, fundingOutPoint, funding, objectId, eventHash, recipient, fundingScript);
        return Task.FromResult(Built(transaction, ObjectOutputIndex, FundingChangeIndex));
    }

    internal static Task<BuiltScooterCoinTransaction> CreateAnchor(
        IScooterCoinChain chain,
        ChainOutPoint fundingOutPoint,
        ChainUnspentOutput funding,
        string eventHash,
        string fundingScript,
        CancellationToken cancellationToken)
    {
        if (chain is IScooterCoinTransactionBuilder builder)
        {
            return builder.BuildAnchor(fundingOutPoint, funding, eventHash, fundingScript, cancellationToken);
        }

        Transaction transaction = BuildAnchor(fundingOutPoint, funding, eventHash, fundingScript);
        return Task.FromResult(Built(transaction, AnchorOutputIndex, FundingChangeIndex - 1));
    }

    internal static string ObjectScript(Guid objectId, string eventHash, KeyReference recipient)
    {
        _ = Base64Url.DecodeHash(eventHash);
        const string keyPrefix = "vdo-key:";
        if (!recipient.KeyId.StartsWith(keyPrefix, StringComparison.Ordinal))
        {
            throw new ArgumentException("The recipient key id is invalid.", nameof(recipient));
        }

        return ObjectPrefix + objectId.ToString("N") + "_" + eventHash + "_" + recipient.KeyId[keyPrefix.Length..];
    }

    internal static bool IsObjectOutputFor(TransactionOutput output, Guid objectId) =>
        output.Script.StartsWith(ObjectPrefix + objectId.ToString("N") + "_", StringComparison.Ordinal);

    internal static bool HasExpectedObjectScript(
        TransactionOutput output,
        Guid objectId,
        string eventHash,
        KeyReference recipient) =>
        string.Equals(output.Script, ObjectScript(objectId, eventHash, recipient), StringComparison.Ordinal);

    internal static bool HasAnchorPayload(TransactionOutput output, string eventHash)
    {
        if (!output.IsDataCarrier)
        {
            return false;
        }

        return output.Data.Span.SequenceEqual(ScooterCoinCommitments.CreateAnchorPayload(eventHash));
    }

    internal static ChainOutPoint OutPoint(string transactionId, int outputIndex) => new(transactionId, outputIndex);

    internal static OutPoint Convert(ChainOutPoint value) => new(value.TransactionId, value.OutputIndex);

    private static BuiltScooterCoinTransaction Built(Transaction transaction, int outputIndex, int fundingChangeIndex) =>
        new(transaction.TxId, transaction.ToCanonicalBytes(), outputIndex, fundingChangeIndex);
}
