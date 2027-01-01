// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Security.Cryptography;
using System.Text.Json;
using ScooterCoinSim;
using Vdo.Core;
using Vdo.Register.Abstractions;

namespace Vdo.Register.ScooterCoin;

internal static class ReceiptFactory
{
    internal static async Task<VdoReceipt> Create(
        IScooterCoinChain chain,
        IReceiptSigner signer,
        ScooterCoinChainOptions options,
        Guid objectId,
        VdoHistoryEvent historyEvent,
        string role,
        string protocolVersion,
        string transactionId,
        ReadOnlyMemory<byte> rawTransaction,
        int outputIndex,
        ChainTransactionObservation observation,
        DateTimeOffset observedAt,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, object?>? additionalDetails = null)
    {
        if (observation.TransactionId != transactionId ||
            !CryptographicOperations.FixedTimeEquals(observation.RawTransaction.Span, rawTransaction.Span))
        {
            throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
        }

        if (observation.Status == ChainTransactionStatus.Unknown)
        {
            throw new RegisterException(ScooterCoinErrorCodes.TransactionDropped);
        }

        ChainTip tip = await chain.GetTip(cancellationToken).ConfigureAwait(false);
        ChainBlockHeader? header = null;
        ChainMerkleProof? merkle = null;
        if (observation.Status == ChainTransactionStatus.Confirmed)
        {
            if (observation.BlockHash is null || observation.BlockHeight is null || observation.ConfirmationDepth < 1)
            {
                throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
            }

            long blockHeight = observation.BlockHeight.Value;
            if (blockHeight < 0 || tip.Height < blockHeight || tip.Height - blockHeight > int.MaxValue - 1L)
            {
                throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
            }

            // A chain response is untrusted input. Derive depth from the independently observed
            // active tip instead of signing an inflated confirmation count supplied by one node.
            observation = observation with { ConfirmationDepth = (int)(tip.Height - blockHeight + 1) };
            header = await chain.GetBlockHeader(observation.BlockHash, cancellationToken).ConfigureAwait(false);
            merkle = await chain.GetMerkleBranch(observation.BlockHash, transactionId, cancellationToken).ConfigureAwait(false);
            if (header is null || merkle is null || header.Height != observation.BlockHeight)
            {
                throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
            }

            await RequireActiveBlock(chain, tip, observation.BlockHash, blockHeight, cancellationToken).ConfigureAwait(false);
            bool included = chain is IScooterCoinMerkleVerifier merkleVerifier
                ? merkleVerifier.VerifyTransactionInclusion(transactionId, merkle.Branch, merkle.TransactionIndex, header.MerkleRoot)
                : MerkleTree.Verify(transactionId, merkle.Branch, merkle.TransactionIndex, header.MerkleRoot);
            if (!included)
            {
                throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
            }
        }
        else
        {
            // Pending and orphaned observations must not retain an inclusion proof for an inactive block.
            observation = observation with { ConfirmationDepth = 0, BlockHash = null, BlockHeight = null };
        }

        string status = observation.Status switch
        {
            ChainTransactionStatus.Confirmed when observation.ConfirmationDepth >= options.RequiredConfirmationDepth => FinalityStatus.Final,
            ChainTransactionStatus.Confirmed => FinalityStatus.Pending,
            ChainTransactionStatus.Pending => FinalityStatus.Pending,
            ChainTransactionStatus.Reorged => FinalityStatus.Reorged,
            _ => throw new RegisterException(RegisterErrorCodes.Internal),
        };
        var details = new Dictionary<string, object?>
        {
            ["chain_id"] = chain.ChainId,
            ["genesis_hash"] = chain.GenesisHash,
            ["raw_transaction"] = Base64Url.Encode(rawTransaction.Span),
            ["txid"] = transactionId,
            ["output_index"] = outputIndex,
            ["block_header"] = header is null ? null : HeaderMap(header),
            ["block_hash"] = observation.BlockHash,
            ["block_height"] = observation.BlockHeight,
            ["merkle_branch"] = merkle?.Branch ?? [],
            ["merkle_index"] = merkle?.TransactionIndex,
            ["confirmation_depth"] = observation.ConfirmationDepth,
            ["required_confirmation_depth"] = options.RequiredConfirmationDepth,
            ["observed_tip_hash"] = tip.BlockHash,
        };
        if (additionalDetails is not null)
        {
            foreach (var detail in additionalDetails)
            {
                if (!details.TryAdd(detail.Key, detail.Value))
                {
                    throw new ArgumentException("An additional receipt detail collides with the common anchor profile.", nameof(additionalDetails));
                }
            }
        }

        var placeholder = new VdoReceipt(
            ScooterCoinTransactions.Track,
            chain.ChainId,
            protocolVersion,
            objectId,
            historyEvent.EventHash,
            historyEvent.Sequence,
            role,
            status,
            observedAt,
            JsonSerializer.SerializeToElement(details),
            Base64Url.Encode(new byte[32]),
            new Signature(signer.Suite, signer.KeyId, Base64Url.Encode([0])));
        string receiptHash = Base64Url.Encode(HashBindings.ComputeReceiptHash(placeholder));
        Signature signature = signer.Sign(HashBindings.ReceiptSignaturePreimage(Base64Url.DecodeHash(receiptHash)));
        if (signature.Suite != signer.Suite || signature.KeyId != signer.KeyId)
        {
            throw new RegisterException(RegisterErrorCodes.InvalidSignature);
        }

        VdoReceipt receipt = placeholder with { ReceiptHash = receiptHash, ReceiptSignature = signature };
        HashBindings.ValidateReceiptHash(receipt);
        return receipt;
    }

    private static async Task RequireActiveBlock(
        IScooterCoinChain chain,
        ChainTip tip,
        string blockHash,
        long blockHeight,
        CancellationToken cancellationToken)
    {
        string activeBlockHash = tip.BlockHash;
        for (long height = tip.Height; height > blockHeight; height--)
        {
            ChainBlockHeader? activeHeader = await chain.GetBlockHeader(activeBlockHash, cancellationToken).ConfigureAwait(false);
            if (activeHeader is null || activeHeader.Height != height)
            {
                throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
            }

            activeBlockHash = activeHeader.PreviousBlockHash;
        }

        if (activeBlockHash != blockHash)
        {
            throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
        }
    }

    internal static Dictionary<string, object?> HeaderMap(ChainBlockHeader header) => new()
    {
        ["version"] = header.Version,
        ["previous_block_hash"] = header.PreviousBlockHash,
        ["merkle_root"] = header.MerkleRoot,
        ["time"] = header.Time,
        ["height"] = header.Height,
    };
}
