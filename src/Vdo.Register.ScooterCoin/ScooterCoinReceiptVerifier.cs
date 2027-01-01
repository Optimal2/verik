// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text.Json;
using ScooterCoinSim;
using Vdo.Core;

namespace Vdo.Register.ScooterCoin;

/// <summary>Offline inclusion checks for ScooterCoin receipt details.</summary>
public static class ScooterCoinReceiptVerifier
{
    public static bool VerifyAnchor(
        VdoReceipt receipt,
        string expectedChainId = ScooterCoinChainOptions.SimnetChainId,
        string? expectedGenesisHash = null) =>
        Verify(receipt, ScooterCoinTransactions.AnchorProtocol, "anchor", expectedChainId, expectedGenesisHash, out Transaction? transaction, out int outputIndex) &&
        transaction is not null &&
        transaction.Outputs.Count(output => output.IsDataCarrier) == 1 &&
        ScooterCoinTransactions.HasAnchorPayload(transaction.Outputs[outputIndex], receipt.EventHash);

    /// <summary>Verifies inclusion and additionally requires the receipt block in a complete supplied active header chain.</summary>
    public static bool VerifyAnchor(
        VdoReceipt receipt,
        IReadOnlyList<ChainBlockHeader> activeHeaderChain,
        string expectedChainId = ScooterCoinChainOptions.SimnetChainId,
        string? expectedGenesisHash = null)
    {
        ArgumentNullException.ThrowIfNull(activeHeaderChain);
        return Verify(
            receipt,
            ScooterCoinTransactions.AnchorProtocol,
            "anchor",
            expectedChainId,
            expectedGenesisHash,
            out Transaction? transaction,
            out int outputIndex,
            activeHeaderChain) &&
            transaction is not null &&
            transaction.Outputs.Count(output => output.IsDataCarrier) == 1 &&
            ScooterCoinTransactions.HasAnchorPayload(transaction.Outputs[outputIndex], receipt.EventHash);
    }

    public static bool VerifyTransferHistory(
        VdoObject value,
        IReadOnlyList<VdoHistoryEvent> history,
        IReadOnlyList<VdoReceipt> receipts,
        Vdo.Register.Abstractions.ISignatureVerifier signatureVerifier,
        string expectedChainId = ScooterCoinChainOptions.SimnetChainId,
        string? expectedGenesisHash = null)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(receipts);
        ArgumentNullException.ThrowIfNull(signatureVerifier);
        try
        {
            if (value.Register.Track != ScooterCoinTransactions.Track ||
                value.Register.ProtocolVersion != ScooterCoinTransactions.TransferProtocol ||
                value.Register.Network != expectedChainId ||
                history.Count == 0 || receipts.Count != history.Count)
            {
                return false;
            }

            _ = VdoHistory.Replay(value, history);
            VerifySignature(value.Issuer, value.IssuerSignature, HashBindings.ObjectSignaturePreimage(HashBindings.ComputeObjectHash(value)), signatureVerifier);
            ChainOutPoint? previousObjectOutput = null;
            KeyReference currentOwner = value.Owner;
            foreach (var (historyEvent, receipt) in history.Zip(receipts))
            {
                VerifyEventSignature(historyEvent, signatureVerifier);
                KeyReference outputOwner = historyEvent.Recipient ?? currentOwner;
                if (receipt.Sequence != historyEvent.Sequence || receipt.EventHash != historyEvent.EventHash ||
                    receipt.ObjectId != value.ObjectId || receipt.Status != Vdo.Register.Abstractions.FinalityStatus.Final ||
                    !Verify(receipt, ScooterCoinTransactions.TransferProtocol, "authoritative", expectedChainId, expectedGenesisHash, out Transaction? transaction, out int outputIndex) ||
                    transaction is null ||
                    !ScooterCoinTransactions.HasExpectedObjectScript(
                        transaction.Outputs[outputIndex], value.ObjectId, historyEvent.EventHash, outputOwner) ||
                    transaction.Outputs[outputIndex].Value != ScooterCoinTransactions.ObjectOutputValue ||
                    transaction.Outputs.Count(output => ScooterCoinTransactions.IsObjectOutputFor(output, value.ObjectId)) != 1)
                {
                    return false;
                }

                var objectOutput = new ChainOutPoint(transaction.TxId, outputIndex);
                if (previousObjectOutput is null)
                {
                    if (historyEvent.Operation != "issue")
                    {
                        return false;
                    }
                }
                else if (!transaction.Inputs.Any(input =>
                    input.OutPoint.TransactionId == previousObjectOutput.TransactionId &&
                    input.OutPoint.OutputIndex == previousObjectOutput.OutputIndex))
                {
                    return false;
                }

                previousObjectOutput = objectOutput;
                currentOwner = outputOwner;
            }

            return true;
        }
        catch (Exception exception) when (exception is VdoFormatException or ArgumentException or InvalidDataException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool Verify(
        VdoReceipt receipt,
        string protocol,
        string role,
        string expectedChainId,
        string? expectedGenesisHash,
        out Transaction? transaction,
        out int outputIndex,
        IReadOnlyList<ChainBlockHeader>? activeHeaderChain = null)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        transaction = null;
        outputIndex = -1;
        try
        {
            HashBindings.ValidateReceiptHash(receipt);
            expectedGenesisHash ??= expectedChainId == ScooterCoinChainOptions.SimnetChainId
                ? ScooterCoinChainOptions.SimnetGenesisHash
                : null;
            if (expectedGenesisHash is null ||
                receipt.Track != ScooterCoinTransactions.Track || receipt.ProtocolVersion != protocol ||
                receipt.Role != role || receipt.Network != expectedChainId)
            {
                return false;
            }

            JsonElement details = receipt.Details;
            AllowOnly(
                details,
                "chain_id", "genesis_hash", "raw_transaction", "txid", "output_index", "block_header",
                "block_hash", "block_height", "merkle_branch", "merkle_index", "confirmation_depth",
                "required_confirmation_depth", "observed_tip_hash");
            long blockHeight = Required(details, "block_height").GetInt64();
            int confirmationDepth = Required(details, "confirmation_depth").GetInt32();
            int requiredDepth = Required(details, "required_confirmation_depth").GetInt32();
            string? observedTipHash = Required(details, "observed_tip_hash").GetString();
            if (Required(details, "chain_id").GetString() != expectedChainId ||
                Required(details, "genesis_hash").GetString() != expectedGenesisHash ||
                Required(details, "txid").GetString() is not string transactionId ||
                Required(details, "block_hash").GetString() is not string blockHash ||
                !IsHash(observedTipHash) || confirmationDepth < 0 || requiredDepth < 1 ||
                receipt.Status == Vdo.Register.Abstractions.FinalityStatus.Final && confirmationDepth < requiredDepth ||
                receipt.Status == Vdo.Register.Abstractions.FinalityStatus.Reorged && confirmationDepth != 0)
            {
                return false;
            }

            outputIndex = Required(details, "output_index").GetInt32();
            int expectedOutputIndex = protocol == ScooterCoinTransactions.AnchorProtocol
                ? ScooterCoinTransactions.AnchorOutputIndex
                : ScooterCoinTransactions.ObjectOutputIndex;
            if (outputIndex != expectedOutputIndex)
            {
                return false;
            }
            transaction = Transaction.FromCanonicalBytes(Base64Url.Decode(Required(details, "raw_transaction").GetString()!));
            if (transaction.TxId != transactionId || outputIndex < 0 || outputIndex >= transaction.Outputs.Count)
            {
                return false;
            }

            JsonElement headerElement = Required(details, "block_header");
            AllowOnly(headerElement, "version", "previous_block_hash", "merkle_root", "time", "height");
            var header = new BlockHeader(
                Required(headerElement, "version").GetInt32(),
                Required(headerElement, "previous_block_hash").GetString()!,
                Required(headerElement, "merkle_root").GetString()!,
                Required(headerElement, "time").GetInt64(),
                Required(headerElement, "height").GetInt64());
            if (header.Hash != blockHash || header.Height != blockHeight)
            {
                return false;
            }

            string[] branch = Required(details, "merkle_branch").EnumerateArray().Select(item => item.GetString()!).ToArray();
            int transactionIndex = Required(details, "merkle_index").GetInt32();
            return MerkleTree.Verify(transactionId, branch, transactionIndex, header.MerkleRoot) &&
                (activeHeaderChain is null || IsActiveHeader(header, blockHash, activeHeaderChain, expectedGenesisHash));
        }
        catch (Exception exception) when (exception is VdoFormatException or ArgumentException or InvalidDataException or InvalidOperationException or FormatException)
        {
            transaction = null;
            outputIndex = -1;
            return false;
        }
    }

    private static bool IsActiveHeader(
        BlockHeader receiptHeader,
        string receiptBlockHash,
        IReadOnlyList<ChainBlockHeader> activeHeaderChain,
        string expectedGenesisHash)
    {
        if (activeHeaderChain.Count == 0 || activeHeaderChain.Any(header => header is null))
        {
            return false;
        }

        bool receiptIsActive = false;
        string expectedPrevious = new('0', 64);
        for (int index = 0; index < activeHeaderChain.Count; index++)
        {
            ChainBlockHeader supplied = activeHeaderChain[index];
            var header = new BlockHeader(
                supplied.Version,
                supplied.PreviousBlockHash,
                supplied.MerkleRoot,
                supplied.Time,
                supplied.Height);
            if (header.Height != index || header.PreviousBlockHash != expectedPrevious)
            {
                return false;
            }

            if (index == 0 && header.Hash != expectedGenesisHash)
            {
                return false;
            }

            receiptIsActive |= header.Hash == receiptBlockHash && header.Height == receiptHeader.Height &&
                header.MerkleRoot == receiptHeader.MerkleRoot;
            expectedPrevious = header.Hash;
        }

        return receiptIsActive;
    }

    private static JsonElement Required(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out JsonElement field)
            ? field
            : throw new InvalidDataException("A required receipt detail is missing.");

    private static void AllowOnly(JsonElement value, params string[] names)
    {
        var allowed = new HashSet<string>(names, StringComparer.Ordinal);
        if (value.ValueKind != JsonValueKind.Object || value.EnumerateObject().Any(property => !allowed.Contains(property.Name)))
        {
            throw new InvalidDataException("An unknown receipt detail is not allowed.");
        }
    }

    private static bool IsHash(string? value)
    {
        if (value?.Length != 64)
        {
            return false;
        }

        try
        {
            return Convert.FromHexString(value).Length == 32;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static void VerifyEventSignature(VdoHistoryEvent value, Vdo.Register.Abstractions.ISignatureVerifier verifier)
    {
        Signature signature = value.Signatures.Single(item => item.KeyId == value.Actor.KeyId && item.Suite == value.Actor.Suite);
        VerifySignature(value.Actor, signature, HashBindings.EventSignaturePreimage(Base64Url.DecodeHash(value.EventHash)), verifier);
    }

    private static void VerifySignature(
        KeyReference key,
        Signature signature,
        byte[] preimage,
        Vdo.Register.Abstractions.ISignatureVerifier verifier)
    {
        if (signature.KeyId != key.KeyId || signature.Suite != key.Suite || !verifier.Verify(key, signature, preimage))
        {
            throw new VdoFormatException(VdoErrorCodes.InvalidSignature, "The signature is invalid.");
        }
    }
}
