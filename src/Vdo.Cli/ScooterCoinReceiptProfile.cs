// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Vdo.Core;

namespace Vdo.Cli;

/// <summary>Verifies the simulator's signed v1 transaction and block inclusion payloads without a chain.</summary>
internal static class ScooterCoinReceiptProfile
{
    internal const string Track = "scootercoin";
    internal const string AnchorProtocol = "vdo-scootercoin-anchor-v1";
    internal const string TransferProtocol = "vdo-scootercoin-transfer-v1";
    internal const string PostgreSqlBatchProtocol = "vdo-postgresql-scootercoin-anchor-v1";
    internal const string Network = "scootercoin-simnet";

    private const string ObjectPrefix = "simkey:vdo1_";
    private const string SyntheticKeyPrefix = "simkey:";
    private const string DataCarrierScript = "OP_RETURN";
    private const int ObjectOutputIndex = 0;
    private const int AnchorOutputIndex = 1;
    private const long ObjectOutputValue = 1;
    private static readonly byte[] AnchorPrefix = Encoding.ASCII.GetBytes(AnchorProtocol + "\0");
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    internal static void VerifyEventLinkage(VdoProof proof)
    {
        ArgumentNullException.ThrowIfNull(proof);
        foreach (var receipt in proof.Receipts.Where(item => item.Track == Track))
        {
            if (receipt.ObjectId != proof.Object.ObjectId || receipt.Sequence < 0 ||
                receipt.Sequence >= proof.History.Count)
            {
                throw LinkageFailure();
            }

            var historyEvent = proof.History.FirstOrDefault(item => item.Sequence == receipt.Sequence);
            if (historyEvent is null || historyEvent.ObjectId != receipt.ObjectId ||
                !string.Equals(historyEvent.EventHash, receipt.EventHash, StringComparison.Ordinal))
            {
                throw LinkageFailure();
            }
        }
    }

    internal static IReadOnlyList<AnchorCheck> Verify(VdoProof proof)
    {
        VerifyEventLinkage(proof);
        if (proof.Receipts.Where(item => item.ProtocolVersion == PostgreSqlBatchProtocol)
            .GroupBy(item => item.Sequence).Any(group => group.Count() != 1))
        {
            throw LinkageFailure();
        }

        var verified = proof.Receipts
            .Where(receipt => receipt.Track == Track)
            .Select(receipt => VerifyOne(proof, receipt))
            .ToArray();
        return VerifyTransferLineage(proof, verified);
    }

    private static VerifiedReceipt VerifyOne(VdoProof proof, VdoReceipt receipt)
    {
        if (receipt.ProtocolVersion is not (AnchorProtocol or TransferProtocol or PostgreSqlBatchProtocol))
        {
            throw new VdoFormatException(
                VdoErrorCodes.UnsupportedVersion,
                "The ScooterCoin receipt protocol version is not supported by this offline verifier.");
        }

        try
        {
            var isBatch = receipt.ProtocolVersion == PostgreSqlBatchProtocol;
            var isAnchor = receipt.ProtocolVersion == AnchorProtocol || isBatch;
            if (receipt.Network != Network || receipt.Role != (isAnchor ? "anchor" : "authoritative") ||
                !isAnchor && receipt.Status != "final" || isBatch && receipt.Status != "final")
            {
                throw Malformed();
            }

            if (!isAnchor && (proof.Object.Register.Track != Track ||
                proof.Object.Register.ProtocolVersion != TransferProtocol ||
                proof.Object.Register.Network != Network))
            {
                throw LinkageFailure();
            }

            if (isBatch && (proof.Object.Register.Track != "postgresql" ||
                proof.Object.Register.ProtocolVersion != "vdo-sql-register-v1"))
            {
                throw LinkageFailure();
            }

            var details = receipt.Details;
            var commonFields = new[]
            {
                "chain_id", "genesis_hash", "raw_transaction", "txid", "output_index", "block_header",
                "block_hash", "block_height", "merkle_branch", "merkle_index", "confirmation_depth",
                "required_confirmation_depth", "observed_tip_hash",
            };
            if (isBatch)
            {
                AllowOnly(details, commonFields.Concat(
                    ["batch_id", "batch_root", "first_register_sequence", "last_register_sequence",
                        "batch_event_count", "batch_merkle_index", "batch_merkle_branch"]).ToArray());
            }
            else
            {
                AllowOnly(details, commonFields);
            }
            if (RequiredString(details, "chain_id") != Network ||
                RequiredString(details, "genesis_hash") != SimnetGenesisHash())
            {
                throw Malformed();
            }

            _ = NormalizeHash(RequiredString(details, "observed_tip_hash"));
            var confirmationDepth = RequiredInt32(details, "confirmation_depth");
            var requiredDepth = RequiredInt32(details, "required_confirmation_depth");
            if (confirmationDepth < 0 || requiredDepth < 1 ||
                receipt.Status == "final" && confirmationDepth < requiredDepth ||
                receipt.Status == "reorged" && confirmationDepth != 0)
            {
                throw Malformed();
            }

            var outputIndex = RequiredInt32(details, "output_index");
            if (outputIndex != (isAnchor ? AnchorOutputIndex : ObjectOutputIndex))
            {
                throw Malformed();
            }

            var rawTransaction = Base64Url.Decode(RequiredString(details, "raw_transaction"));
            var transaction = ParseTransaction(rawTransaction);
            var transactionId = NormalizeHash(RequiredString(details, "txid"));
            if (transactionId != DoubleSha256(rawTransaction))
            {
                throw Malformed();
            }

            var historyEvent = proof.History.Single(item => item.Sequence == receipt.Sequence);
            VerifyCommitment(proof, historyEvent, transaction, outputIndex, isAnchor, isBatch, details);
            var batchCheck = isBatch
                ? VerifyBatchInclusion(details, historyEvent)
                : null;

            var header = ReadHeader(details, out var blockHash, out var blockHeight);
            bool? headerHashValid = null;
            if (header is not null)
            {
                if (header.Height != blockHeight || header.Hash != blockHash)
                {
                    throw Failure(CliErrorCodes.InvalidAnchorHeader);
                }

                headerHashValid = true;
            }

            var branch = ReadMerkleBranch(details, out var transactionIndex);
            bool? inclusionPathValid = null;
            if (isBatch && (header is null || branch is null))
            {
                throw Failure(CliErrorCodes.InvalidAnchorInclusion);
            }

            if (branch is not null)
            {
                if (header is null)
                {
                    throw Malformed();
                }

                if (!VerifyMerkle(transactionId, branch, transactionIndex, header.MerkleRoot))
                {
                    throw Failure(CliErrorCodes.InvalidAnchorInclusion);
                }

                inclusionPathValid = true;
            }

            return new VerifiedReceipt(
                receipt,
                transaction,
                new AnchorCheck(
                    receipt.Sequence,
                    receipt.EventHash,
                    receipt.ProtocolVersion,
                    CommitmentMatches: true,
                    InclusionPathValid: inclusionPathValid,
                    HeaderHashValid: headerHashValid,
                    PreviousOutputLinkValid: null,
                    ConfirmationDepth: confirmationDepth,
                    RequiredConfirmationDepth: requiredDepth,
                    BatchId: batchCheck?.BatchId,
                    BatchRoot: batchCheck?.Root,
                    BatchInclusionPathValid: isBatch ? true : null));
        }
        catch (CliFailureException)
        {
            throw;
        }
        catch (Exception exception) when (exception is VdoFormatException or ArgumentException or
            InvalidDataException or InvalidOperationException or FormatException or EndOfStreamException or
            OverflowException or DecoderFallbackException)
        {
            throw Malformed();
        }
    }

    private static void VerifyCommitment(
        VdoProof proof,
        VdoHistoryEvent historyEvent,
        SimTransaction transaction,
        int outputIndex,
        bool isAnchor,
        bool isBatch,
        JsonElement details)
    {
        if (outputIndex >= transaction.Outputs.Count)
        {
            throw Malformed();
        }

        var output = transaction.Outputs[outputIndex];
        if (isAnchor)
        {
            var eventHash = Base64Url.DecodeHash(isBatch
                ? RequiredString(details, "batch_root")
                : historyEvent.EventHash);
            var expected = new byte[AnchorPrefix.Length + eventHash.Length];
            AnchorPrefix.CopyTo(expected, 0);
            eventHash.CopyTo(expected, AnchorPrefix.Length);
            if (transaction.Outputs.Count(item => item.Script == DataCarrierScript) != 1 ||
                output.Script != DataCarrierScript || !output.Data.AsSpan().SequenceEqual(expected))
            {
                throw Failure(CliErrorCodes.InvalidAnchorCommitment);
            }

            return;
        }

        var owner = historyEvent.Recipient ?? PreviousOwner(proof, historyEvent.Sequence);
        var expectedScript = ObjectScript(proof.Object.ObjectId, historyEvent.EventHash, owner);
        if (output.Value != ObjectOutputValue || output.Script != expectedScript ||
            transaction.Outputs.Count(item => item.Script.StartsWith(
                ObjectPrefix + proof.Object.ObjectId.ToString("N") + "_", StringComparison.Ordinal)) != 1)
        {
            throw Failure(CliErrorCodes.InvalidAnchorCommitment);
        }
    }

    private static BatchCheck VerifyBatchInclusion(JsonElement details, VdoHistoryEvent historyEvent)
    {
        var batchIdText = RequiredString(details, "batch_id");
        if (!Guid.TryParseExact(batchIdText, "D", out var batchId) || batchId == Guid.Empty || batchId.ToString("D") != batchIdText)
        {
            throw Malformed();
        }

        var root = RequiredString(details, "batch_root");
        _ = Base64Url.DecodeHash(root);
        var first = RequiredInt64(details, "first_register_sequence");
        var last = RequiredInt64(details, "last_register_sequence");
        var count = RequiredInt32(details, "batch_event_count");
        var index = RequiredInt32(details, "batch_merkle_index");
        var branchElement = Required(details, "batch_merkle_branch");
        if (first < 1 || last < first || count is < 1 or > 10_000 || index < 0 || index >= count ||
            branchElement.ValueKind != JsonValueKind.Array)
        {
            throw Malformed();
        }

        var branch = branchElement.EnumerateArray().Select(item => item.GetString()!).ToArray();
        if (branch.Length > 14 || branch.Any(item => item is null))
        {
            throw Malformed();
        }

        var current = Base64Url.DecodeHash(historyEvent.EventHash);
        var remainingIndex = index;
        foreach (var item in branch)
        {
            var sibling = Base64Url.DecodeHash(item);
            current = remainingIndex % 2 == 0
                ? DoubleSha256Bytes(current, sibling)
                : DoubleSha256Bytes(sibling, current);
            remainingIndex /= 2;
        }

        if (remainingIndex != 0 ||
            !current.AsSpan().SequenceEqual(Base64Url.DecodeHash(root)))
        {
            throw Failure(CliErrorCodes.InvalidAnchorInclusion);
        }

        return new BatchCheck(batchId, root);
    }

    private static byte[] DoubleSha256Bytes(byte[] left, byte[] right)
    {
        var joined = new byte[left.Length + right.Length];
        left.CopyTo(joined, 0);
        right.CopyTo(joined, left.Length);
        return SHA256.HashData(SHA256.HashData(joined));
    }

    private static KeyReference PreviousOwner(VdoProof proof, long sequence)
    {
        var owner = proof.Object.Owner;
        foreach (var historyEvent in proof.History.Where(item => item.Sequence < sequence).OrderBy(item => item.Sequence))
        {
            owner = historyEvent.Recipient ?? owner;
        }

        return owner;
    }

    private static AnchorCheck[] VerifyTransferLineage(VdoProof proof, IReadOnlyList<VerifiedReceipt> receipts)
    {
        var transferLinks = new Dictionary<long, bool>();
        var transfers = receipts
            .Where(item => item.Receipt.ProtocolVersion == TransferProtocol)
            .ToArray();
        if (transfers.GroupBy(item => item.Receipt.Sequence).Any(group => group.Count() != 1))
        {
            throw LinkageFailure();
        }

        // A single head receipt is the legacy v1 export. Multiple authoritative receipts instead
        // represent the complete object-output lineage and must cover every event in export order.
        if (transfers.Length > 1)
        {
            if (transfers.Length != proof.History.Count)
            {
                throw LinkageFailure();
            }

            for (var index = 0; index < transfers.Length; index++)
            {
                if (transfers[index].Receipt.Sequence != index)
                {
                    throw LinkageFailure();
                }
            }
        }

        for (var index = 0; index < transfers.Length; index++)
        {
            var current = transfers[index];
            if (current.Receipt.Sequence == 0)
            {
                transferLinks[0] = true;
                continue;
            }

            var previous = transfers.SingleOrDefault(item => item.Receipt.Sequence == current.Receipt.Sequence - 1);
            if (previous is null)
            {
                continue;
            }

            if (!current.Transaction.Inputs.Any(input =>
                input.TransactionId == previous.Receipt.Details.GetProperty("txid").GetString() &&
                input.OutputIndex == ObjectOutputIndex))
            {
                throw Failure(CliErrorCodes.InvalidAnchorCommitment);
            }

            transferLinks[current.Receipt.Sequence] = true;
        }

        return receipts.Select(item => item.Check with
        {
            PreviousOutputLinkValid = item.Receipt.ProtocolVersion == TransferProtocol &&
                transferLinks.TryGetValue(item.Receipt.Sequence, out var valid)
                ? valid
                : null,
        }).ToArray();
    }

    private static SimHeader? ReadHeader(JsonElement details, out string? blockHash, out long blockHeight)
    {
        var hasHeader = Optional(details, "block_header", out var headerElement) && headerElement.ValueKind != JsonValueKind.Null;
        var hasHash = Optional(details, "block_hash", out var hashElement) && hashElement.ValueKind != JsonValueKind.Null;
        var hasHeight = Optional(details, "block_height", out var heightElement) && heightElement.ValueKind != JsonValueKind.Null;
        blockHash = null;
        blockHeight = -1;
        if (!hasHeader && !hasHash && !hasHeight)
        {
            return null;
        }

        if (!hasHeader || !hasHash || !hasHeight || headerElement.ValueKind != JsonValueKind.Object)
        {
            throw Malformed();
        }

        AllowOnly(headerElement, "version", "previous_block_hash", "merkle_root", "time", "height");
        var version = RequiredInt32(headerElement, "version");
        var previousBlockHash = NormalizeHash(RequiredString(headerElement, "previous_block_hash"));
        var merkleRoot = NormalizeHash(RequiredString(headerElement, "merkle_root"));
        var time = RequiredInt64(headerElement, "time");
        var height = RequiredInt64(headerElement, "height");
        if (version <= 0 || time < 0 || height < 0)
        {
            throw Malformed();
        }

        blockHash = NormalizeHash(hashElement.GetString()!);
        blockHeight = RequiredInt64(details, "block_height");
        if (blockHeight < 0)
        {
            throw Malformed();
        }

        return new SimHeader(version, previousBlockHash, merkleRoot, time, height);
    }

    private static string[]? ReadMerkleBranch(JsonElement details, out int transactionIndex)
    {
        var hasBranch = Optional(details, "merkle_branch", out var branchElement) && branchElement.ValueKind != JsonValueKind.Null;
        var hasIndex = Optional(details, "merkle_index", out var indexElement) && indexElement.ValueKind != JsonValueKind.Null;
        transactionIndex = -1;
        if (!hasBranch && !hasIndex)
        {
            return null;
        }

        if (!hasBranch || branchElement.ValueKind != JsonValueKind.Array)
        {
            throw Malformed();
        }

        var branch = branchElement.EnumerateArray().Select(item => NormalizeHash(item.GetString()!)).ToArray();
        if (!hasIndex)
        {
            if (branch.Length == 0)
            {
                return null;
            }

            throw Malformed();
        }

        transactionIndex = RequiredInt32(details, "merkle_index");
        if (transactionIndex < 0)
        {
            throw Malformed();
        }

        return branch;
    }

    private static SimTransaction ParseTransaction(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        using var reader = new BinaryReader(stream, StrictUtf8, leaveOpen: true);
        if (reader.ReadInt32() != 1)
        {
            throw new InvalidDataException("Unsupported simulator transaction version.");
        }

        var inputs = new SimInput[ReadCount(reader)];
        var uniqueInputs = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < inputs.Length; index++)
        {
            inputs[index] = new SimInput(ReadHash(reader), reader.ReadInt32());
            if (inputs[index].OutputIndex < 0 ||
                !uniqueInputs.Add(inputs[index].TransactionId + ":" + inputs[index].OutputIndex.ToString(System.Globalization.CultureInfo.InvariantCulture)))
            {
                throw new InvalidDataException("The simulator transaction input is invalid.");
            }
        }

        var outputCount = ReadCount(reader);
        if (outputCount == 0)
        {
            throw new InvalidDataException("The simulator transaction has no output.");
        }

        var outputs = new SimOutput[outputCount];
        for (var index = 0; index < outputs.Length; index++)
        {
            var value = reader.ReadInt64();
            var script = ReadString(reader);
            var data = ReadByteArray(reader);
            if (script == DataCarrierScript)
            {
                if (value != 0)
                {
                    throw new InvalidDataException("A data-carrier output must have zero value.");
                }
            }
            else
            {
                ValidateSyntheticScript(script);
                if (value <= 0 || data.Length != 0)
                {
                    throw new InvalidDataException("A spendable output is invalid.");
                }
            }

            outputs[index] = new SimOutput(value, script, data);
        }

        if (stream.Position != stream.Length)
        {
            throw new InvalidDataException("The simulator transaction has trailing bytes.");
        }

        return new SimTransaction(inputs, outputs);
    }

    private static int ReadCount(BinaryReader reader)
    {
        var count = reader.ReadInt32();
        return count is >= 0 and <= 1_000_000
            ? count
            : throw new InvalidDataException("The simulator transaction count is invalid.");
    }

    private static string ReadHash(BinaryReader reader)
    {
        var bytes = reader.ReadBytes(32);
        return bytes.Length == 32
            ? Convert.ToHexString(bytes).ToLowerInvariant()
            : throw new EndOfStreamException("The simulator transaction ended inside a hash.");
    }

    private static string ReadString(BinaryReader reader)
    {
        var bytes = ReadByteArray(reader);
        return StrictUtf8.GetString(bytes);
    }

    private static byte[] ReadByteArray(BinaryReader reader)
    {
        var length = reader.ReadInt32();
        if (length < 0 || length > 16 * 1024 * 1024)
        {
            throw new InvalidDataException("The simulator transaction byte array length is invalid.");
        }

        var bytes = reader.ReadBytes(length);
        return bytes.Length == length
            ? bytes
            : throw new EndOfStreamException("The simulator transaction ended inside a byte array.");
    }

    private static void ValidateSyntheticScript(string script)
    {
        if (string.IsNullOrWhiteSpace(script) || !script.StartsWith(SyntheticKeyPrefix, StringComparison.Ordinal) ||
            script.Length == SyntheticKeyPrefix.Length)
        {
            throw new InvalidDataException("The simulator synthetic key script is invalid.");
        }

        foreach (var character in script.AsSpan(SyntheticKeyPrefix.Length))
        {
            if (!char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_')
            {
                throw new InvalidDataException("The simulator synthetic key script has an invalid character.");
            }
        }
    }

    private static string ObjectScript(Guid objectId, string eventHash, KeyReference recipient)
    {
        const string keyPrefix = "vdo-key:";
        if (!recipient.KeyId.StartsWith(keyPrefix, StringComparison.Ordinal))
        {
            throw Malformed();
        }

        _ = Base64Url.DecodeHash(eventHash);
        return ObjectPrefix + objectId.ToString("N") + "_" + eventHash + "_" + recipient.KeyId[keyPrefix.Length..];
    }

    private static bool VerifyMerkle(
        string transactionId,
        string[] branch,
        int transactionIndex,
        string expectedRoot)
    {
        var current = transactionId;
        var index = transactionIndex;
        if (branch.Length > 20)
        {
            return false;
        }

        if (branch.Length == 0)
        {
            return index == 0 && current == expectedRoot;
        }

        foreach (var sibling in branch)
        {
            current = index % 2 == 0
                ? DoubleSha256(Convert.FromHexString(current), Convert.FromHexString(sibling))
                : DoubleSha256(Convert.FromHexString(sibling), Convert.FromHexString(current));
            index /= 2;
        }

        return index == 0 && current == expectedRoot;
    }

    private static string SimnetGenesisHash()
    {
        byte[] transaction;
        using (var stream = new MemoryStream())
        {
            using (var writer = new BinaryWriter(stream, StrictUtf8, leaveOpen: true))
            {
                writer.Write(1);
                writer.Write(0);
                writer.Write(1);
                writer.Write(1_000_000L);
                WriteString(writer, "simkey:genesis");
                writer.Write(0);
            }

            transaction = stream.ToArray();
        }

        var transactionId = DoubleSha256(transaction);
        using var headerStream = new MemoryStream();
        using (var writer = new BinaryWriter(headerStream, StrictUtf8, leaveOpen: true))
        {
            writer.Write(1);
            writer.Write(new byte[32]);
            writer.Write(Convert.FromHexString(transactionId));
            writer.Write(0L);
            writer.Write(0L);
        }

        return DoubleSha256(headerStream.ToArray());
    }

    private static string ComputeHeaderHash(SimHeader header)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, StrictUtf8, leaveOpen: true);
        writer.Write(header.Version);
        writer.Write(Convert.FromHexString(header.PreviousBlockHash));
        writer.Write(Convert.FromHexString(header.MerkleRoot));
        writer.Write(header.Time);
        writer.Write(header.Height);
        writer.Flush();
        return DoubleSha256(stream.ToArray());
    }

    private static string DoubleSha256(ReadOnlySpan<byte> bytes)
    {
        var first = SHA256.HashData(bytes);
        return Convert.ToHexString(SHA256.HashData(first)).ToLowerInvariant();
    }

    private static string DoubleSha256(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        var joined = new byte[left.Length + right.Length];
        left.CopyTo(joined);
        right.CopyTo(joined.AsSpan(left.Length));
        return DoubleSha256(joined);
    }

    private static void WriteString(BinaryWriter writer, string value)
    {
        var bytes = StrictUtf8.GetBytes(value);
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }

    private static string NormalizeHash(string value)
    {
        if (value.Length != 64 || value.Any(character => !Uri.IsHexDigit(character) || char.IsUpper(character)))
        {
            throw new InvalidDataException("A simulator hash is not canonical lowercase hexadecimal.");
        }

        return Convert.ToHexString(Convert.FromHexString(value)).ToLowerInvariant();
    }

    private static string RequiredString(JsonElement value, string name) =>
        Required(value, name).ValueKind == JsonValueKind.String
            ? Required(value, name).GetString()!
            : throw Malformed();

    private static int RequiredInt32(JsonElement value, string name)
    {
        var element = Required(value, name);
        return element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var result)
            ? result
            : throw Malformed();
    }

    private static long RequiredInt64(JsonElement value, string name)
    {
        var element = Required(value, name);
        return element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out var result)
            ? result
            : throw Malformed();
    }

    private static JsonElement Required(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field)
            ? field
            : throw Malformed();

    private static bool Optional(JsonElement value, string name, out JsonElement field)
    {
        if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out field))
        {
            return true;
        }

        field = default;
        return false;
    }

    private static void AllowOnly(JsonElement value, params string[] names)
    {
        var allowed = new HashSet<string>(names, StringComparer.Ordinal);
        if (value.ValueKind != JsonValueKind.Object)
        {
            throw Malformed();
        }

        var properties = value.EnumerateObject().ToArray();
        if (properties.Any(property => !allowed.Contains(property.Name)) ||
            properties.Select(property => property.Name).Distinct(StringComparer.Ordinal).Count() != properties.Length)
        {
            throw Malformed();
        }
    }

    private static CliFailureException Malformed() => new(CliErrorCodes.MalformedAnchorReceipt);

    private static CliFailureException LinkageFailure() => new(CliErrorCodes.ReceiptEventMismatch);

    private static CliFailureException Failure(string errorCode) => new(errorCode);

    private sealed record SimInput(string TransactionId, int OutputIndex);

    private sealed record SimOutput(long Value, string Script, byte[] Data);

    private sealed record SimTransaction(IReadOnlyList<SimInput> Inputs, IReadOnlyList<SimOutput> Outputs);

    private sealed record SimHeader(int Version, string PreviousBlockHash, string MerkleRoot, long Time, long Height)
    {
        internal string Hash => ComputeHeaderHash(this);
    }

    private sealed record VerifiedReceipt(VdoReceipt Receipt, SimTransaction Transaction, AnchorCheck Check);
    private sealed record BatchCheck(Guid BatchId, string Root);
}

internal sealed record AnchorCheck(
    long Sequence,
    string EventHash,
    string ProtocolVersion,
    bool CommitmentMatches,
    bool? InclusionPathValid,
    bool? HeaderHashValid,
    bool? PreviousOutputLinkValid,
    int ConfirmationDepth,
    int RequiredConfirmationDepth,
    Guid? BatchId = null,
    string? BatchRoot = null,
    bool? BatchInclusionPathValid = null);
