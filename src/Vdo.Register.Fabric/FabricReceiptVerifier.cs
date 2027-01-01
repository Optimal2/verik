// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Google.Protobuf;
using Hyperledger.Fabric.Protos;
using Vdo.Core;
using Vdo.Register.Abstractions;

namespace Vdo.Register.Fabric;

/// <summary>Independent offline verification of the Fabric-specific payload, bound to explicit MSP trust anchors.</summary>
public static class FabricReceiptVerifier
{
    public const string VerifiedGuarantee =
        "Verifierat att transaktionen är VALID i det hashbundna blocket och att de konfigurerade MSP-attesterna är giltiga. Organisationernas oberoende har inte bedömts.";

    public static bool Verify(VdoReceipt receipt, FabricMspTrustArchive trustArchive)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        ArgumentNullException.ThrowIfNull(trustArchive);
        try
        {
            HashBindings.ValidateReceiptHash(receipt);
            if (receipt.Track != FabricRegisterOptions.Track || receipt.ProtocolVersion != FabricRegisterOptions.ProtocolVersion ||
                receipt.Role != "authoritative" || receipt.Status != FinalityStatus.Final || receipt.Network != trustArchive.Network)
            {
                return false;
            }

            JsonElement details = receipt.Details;
            AllowOnly(details, "channel_id", "genesis_hash", "chaincode_name", "chaincode_version", "package_id",
                "txid", "block_number", "block_hash", "validation_code", "endorsing_organizations",
                "committing_organizations", "prepared_transaction", "block");
            if (Required(details, "channel_id").GetString() != trustArchive.ChannelId ||
                Required(details, "genesis_hash").GetString() != trustArchive.GenesisHash ||
                Required(details, "chaincode_name").GetString() != trustArchive.ChaincodeName ||
                Required(details, "chaincode_version").GetString() != trustArchive.ChaincodeVersion ||
                Required(details, "package_id").GetString() != trustArchive.PackageId ||
                Required(details, "validation_code").GetString() != "VALID" ||
                Required(details, "block_hash").GetString() is not string expectedBlockHash)
            {
                return false;
            }
            string transactionId = Required(details, "txid").GetString()!;
            ulong blockNumber = Required(details, "block_number").GetUInt64();
            string[] declaredEndorsers = StringArray(Required(details, "endorsing_organizations"));
            string[] declaredCommitters = StringArray(Required(details, "committing_organizations"));
            var envelope = Envelope.Parser.ParseFrom(Base64Url.Decode(Required(details, "prepared_transaction").GetString()!));
            var block = Block.Parser.ParseFrom(Base64Url.Decode(Required(details, "block").GetString()!));
            if (block.Header is null || block.Header.Number != blockNumber || FabricWire.BlockHash(block.Header) != expectedBlockHash)
            {
                return false;
            }

            int transactionIndex = FindExactlyOneTransaction(block, envelope, out TxValidationCode validationCode);
            if (transactionIndex < 0 || validationCode != TxValidationCode.Valid)
            {
                return false;
            }
            Payload payload = Payload.Parser.ParseFrom(envelope.Payload);
            ChannelHeader channelHeader = ChannelHeader.Parser.ParseFrom(payload.Header.ChannelHeader);
            ChaincodeHeaderExtension extension = ChaincodeHeaderExtension.Parser.ParseFrom(channelHeader.Extension);
            if (channelHeader.ChannelId != trustArchive.ChannelId || channelHeader.TxId != transactionId ||
                extension.ChaincodeId.Name != trustArchive.ChaincodeName)
            {
                return false;
            }

            string[] actualEndorsers = VerifyEndorsements(envelope, trustArchive, receipt.ObservedAt);
            string[] actualCommitters = VerifyCommitSignatures(block, trustArchive, receipt.ObservedAt);
            return SameSet(actualEndorsers, declaredEndorsers) && SameSet(actualCommitters, declaredCommitters) &&
                ContainsPolicy(actualEndorsers, trustArchive.RequiredEndorsingOrganizations) &&
                ContainsPolicy(actualCommitters, trustArchive.RequiredCommittingOrganizations);
        }
        catch (Exception exception) when (exception is VdoFormatException or ArgumentException or InvalidDataException or
            InvalidOperationException or FormatException or CryptographicException or InvalidProtocolBufferException)
        {
            return false;
        }
    }

    private static int FindExactlyOneTransaction(Block block, Envelope envelope, out TxValidationCode validationCode)
    {
        validationCode = TxValidationCode.InvalidOtherReason;
        byte[] expected = envelope.ToByteArray();
        int[] matches = block.Data.Data.Select((bytes, index) => (bytes, index))
            .Where(item => item.bytes.ToByteArray().AsSpan().SequenceEqual(expected)).Select(item => item.index).ToArray();
        if (matches.Length != 1 || block.Metadata.Metadata.Count <= 2)
        {
            return -1;
        }
        byte[] filter = block.Metadata.Metadata[2].ToByteArray();
        int index = matches[0];
        if (index >= filter.Length)
        {
            return -1;
        }
        validationCode = (TxValidationCode)(int)filter[index];
        return index;
    }

    private static string[] VerifyEndorsements(Envelope envelope, FabricMspTrustArchive trustArchive, DateTimeOffset observedAt)
    {
        Payload payload = Payload.Parser.ParseFrom(envelope.Payload);
        Transaction transaction = Transaction.Parser.ParseFrom(payload.Data);
        List<string> organisations = [];
        foreach (TransactionAction transactionAction in transaction.Actions)
        {
            ChaincodeActionPayload action = ChaincodeActionPayload.Parser.ParseFrom(transactionAction.Payload);
            foreach (Endorsement endorsement in action.Action.Endorsements)
            {
                byte[] identityBytes = endorsement.Endorser.ToByteArray();
                var identity = SerializedIdentity.Parser.ParseFrom(identityBytes);
                string certificatePem = System.Text.Encoding.UTF8.GetString(identity.IdBytes.ToByteArray());
                using X509Certificate2 certificate = trustArchive.OpenCertificate(identity.Mspid, observedAt, certificatePem);
                byte[] message = [.. action.Action.ProposalResponsePayload.ToByteArray(), .. identityBytes];
                if (!VerifyEcdsa(certificate, message, endorsement.Signature.ToByteArray()))
                {
                    throw new CryptographicException("Invalid endorser signature.");
                }
                organisations.Add(identity.Mspid);
            }
        }
        return organisations.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }

    private static string[] VerifyCommitSignatures(Block block, FabricMspTrustArchive trustArchive, DateTimeOffset observedAt)
    {
        if (block.Metadata.Metadata.Count == 0)
        {
            return [];
        }
        Metadata metadata = Metadata.Parser.ParseFrom(block.Metadata.Metadata[0]);
        List<string> organisations = [];
        foreach (MetadataSignature signature in metadata.Signatures)
        {
            var identity = SerializedIdentity.Parser.ParseFrom(SignatureHeader.Parser.ParseFrom(signature.SignatureHeader).Creator);
            string certificatePem = System.Text.Encoding.UTF8.GetString(identity.IdBytes.ToByteArray());
            using X509Certificate2 certificate = trustArchive.OpenCertificate(identity.Mspid, observedAt, certificatePem);
            byte[] message = [.. metadata.Value.ToByteArray(), .. signature.SignatureHeader.ToByteArray(), .. block.Header.ToByteArray()];
            if (!VerifyEcdsa(certificate, message, signature.Signature.ToByteArray()))
            {
                throw new CryptographicException("Invalid block commit signature.");
            }
            organisations.Add(identity.Mspid);
        }
        return organisations.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }

    private static bool VerifyEcdsa(X509Certificate2 certificate, byte[] message, byte[] signature)
    {
        using ECDsa? publicKey = certificate.GetECDsaPublicKey();
        return publicKey is not null && publicKey.VerifyData(message, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
    }

    private static bool ContainsPolicy(IEnumerable<string> actual, IEnumerable<string> required) =>
        required.All(item => actual.Contains(item, StringComparer.Ordinal));

    private static bool SameSet(IEnumerable<string> first, IEnumerable<string> second) =>
        first.Order(StringComparer.Ordinal).SequenceEqual(second.Order(StringComparer.Ordinal), StringComparer.Ordinal);

    private static string[] StringArray(JsonElement value) => value.ValueKind == JsonValueKind.Array
        ? value.EnumerateArray().Select(item => item.GetString() ?? throw new InvalidDataException()).ToArray()
        : throw new InvalidDataException();

    private static JsonElement Required(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out JsonElement field)
            ? field
            : throw new InvalidDataException("A required Fabric receipt detail is missing.");

    private static void AllowOnly(JsonElement value, params string[] names)
    {
        var allowed = new HashSet<string>(names, StringComparer.Ordinal);
        if (value.ValueKind != JsonValueKind.Object || value.EnumerateObject().Any(property => !allowed.Contains(property.Name)))
        {
            throw new InvalidDataException("An unknown Fabric receipt detail is not allowed.");
        }
    }
}
