// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text.Json;
using Hyperledger.Fabric.Protos;
using Vdo.Core;
using Vdo.Register.Abstractions;

namespace Vdo.Register.Fabric;

internal static class FabricReceiptFactory
{
    internal static VdoReceipt Create(
        FabricRegisterOptions options,
        IReceiptSigner signer,
        VdoHistoryEvent historyEvent,
        FabricTransaction transaction,
        DateTimeOffset observedAt)
    {
        if (transaction.ValidationCode != TxValidationCode.Valid ||
            transaction.EndorsingOrganizations.Count < options.RequiredEndorsingOrganizations.Count ||
            options.RequiredEndorsingOrganizations.Any(required =>
                !transaction.EndorsingOrganizations.Contains(required, StringComparer.Ordinal)))
        {
            throw new RegisterException(RegisterErrorCodes.NotFinal);
        }

        var details = new Dictionary<string, object?>
        {
            ["channel_id"] = options.ChannelId,
            ["genesis_hash"] = options.GenesisHash,
            ["chaincode_name"] = options.ChaincodeName,
            ["chaincode_version"] = options.ChaincodeVersion,
            ["package_id"] = options.PackageId,
            ["txid"] = transaction.TransactionId,
            ["block_number"] = checked((long)transaction.BlockNumber),
            ["block_hash"] = transaction.BlockHash,
            ["validation_code"] = "VALID",
            ["endorsing_organizations"] = transaction.EndorsingOrganizations.Order(StringComparer.Ordinal).ToArray(),
            ["committing_organizations"] = transaction.CommittingOrganizations.Order(StringComparer.Ordinal).ToArray(),
            ["prepared_transaction"] = Base64Url.Encode(transaction.PreparedTransaction),
            ["block"] = Base64Url.Encode(transaction.Block),
        };
        var placeholder = new VdoReceipt(
            FabricRegisterOptions.Track,
            options.Network,
            FabricRegisterOptions.ProtocolVersion,
            historyEvent.ObjectId,
            historyEvent.EventHash,
            historyEvent.Sequence,
            "authoritative",
            FinalityStatus.Final,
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
}
