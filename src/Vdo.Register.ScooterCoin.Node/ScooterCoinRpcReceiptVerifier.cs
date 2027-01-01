// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using Vdo.Core;
using Vdo.Register.Abstractions;

namespace Vdo.Register.ScooterCoin.Node;

/// <summary>
/// Offline checks for a node receipt plus its captured raw block header. This verifier is separate from
/// the online RPC client; the RPC client never uses this transaction codec to construct or submit transactions.
/// </summary>
public static class ScooterCoinRpcReceiptVerifier
{
    private const int MaxMerkleBranchLength = 20;

    public static bool VerifyAnchor(VdoReceipt receipt, ReadOnlyMemory<byte> rawBlockHeader)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        try
        {
            HashBindings.ValidateReceiptHash(receipt);
            JsonElement details = receipt.Details;
            bool isBatch = receipt.ProtocolVersion == "vdo-postgresql-scootercoin-anchor-v1";
            if (receipt.ProtocolVersion != "vdo-scootercoin-anchor-v1" && !isBatch || receipt.Role != "anchor" ||
                receipt.Status != FinalityStatus.Final || rawBlockHeader.IsEmpty)
            {
                return false;
            }

            int confirmationDepth = Required(details, "confirmation_depth").GetInt32();
            int requiredDepth = Required(details, "required_confirmation_depth").GetInt32();
            if (confirmationDepth < requiredDepth || requiredDepth < 1)
            {
                return false;
            }

            string blockHash = Required(details, "block_hash").GetString()!;
            JsonElement header = Required(details, "block_header");
            ScooterCoinBlockHeader parsedHeader = ScooterCoinBlockHeader.Parse(rawBlockHeader.Span);
            byte[] headerBytes = parsedHeader.HashableBytes;
            if (parsedHeader.BlockHash != blockHash ||
                BinaryPrimitives.ReadInt32LittleEndian(headerBytes.AsSpan(0, 4)) != Required(header, "version").GetInt32() ||
                ToDisplayHash(headerBytes.AsSpan(4, 32)) != Required(header, "previous_block_hash").GetString() ||
                ToDisplayHash(headerBytes.AsSpan(36, 32)) != Required(header, "merkle_root").GetString() ||
                BinaryPrimitives.ReadUInt32LittleEndian(headerBytes.AsSpan(68, 4)) != Required(header, "time").GetInt64())
            {
                return false;
            }

            byte[] rawTransaction = Base64Url.Decode(Required(details, "raw_transaction").GetString()!);
            WireTransaction transaction = WireTransaction.Parse(rawTransaction);
            if (ToDisplayHash(DoubleSha256(transaction.WithoutWitness)) != Required(details, "txid").GetString())
            {
                return false;
            }

            int outputIndex = Required(details, "output_index").GetInt32();
            WireOutput[] dataOutputs = transaction.Outputs.Where(output => output.Script.Length > 0 && output.Script[0] == 0x6a).ToArray();
            if (outputIndex != 1 || transaction.Outputs.Count != 2 || dataOutputs.Length != 1 ||
                dataOutputs[0].Value != 0 || transaction.Outputs[0].Value <= 0 ||
                !NodeScripts.TryGetNulldataPayload(Convert.ToHexString(dataOutputs[0].Script), out byte[]? payload) ||
                !payload.AsSpan().SequenceEqual(ScooterCoinCommitments.CreateAnchorPayload(
                    isBatch ? Required(details, "batch_root").GetString()! : receipt.EventHash)) ||
                transaction.Outputs[outputIndex] != dataOutputs[0])
            {
                return false;
            }

            string transactionId = Required(details, "txid").GetString()!;
            string current = transactionId;
            int index = Required(details, "merkle_index").GetInt32();
            JsonElement branch = Required(details, "merkle_branch");
            if (index < 0 || branch.ValueKind != JsonValueKind.Array ||
                branch.GetArrayLength() > MaxMerkleBranchLength)
            {
                return false;
            }

            int level = 0;
            foreach (JsonElement item in branch.EnumerateArray())
            {
                string sibling = item.GetString()!;
                if (level == 0 && index % 2 != 0 &&
                    string.Equals(sibling, transactionId, StringComparison.OrdinalIgnoreCase))
                {
                    // A right-hand target cannot be the odd duplicate-last case; its equal
                    // left sibling is an actual duplicate leaf and is therefore ambiguous.
                    return false;
                }

                current = index % 2 == 0 ? Combine(current, sibling) : Combine(sibling, current);
                index /= 2;
                level++;
            }

            if (index != 0 || current != Required(header, "merkle_root").GetString())
            {
                return false;
            }

            return !isBatch || VerifyBatchInclusion(receipt, details);
        }
        catch (Exception exception) when (exception is VdoFormatException or ArgumentException or InvalidDataException or
            InvalidOperationException or FormatException or OverflowException)
        {
            return false;
        }
    }

    private static JsonElement Required(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out JsonElement field)
            ? field
            : throw new InvalidDataException("A required receipt field is missing.");

    private static bool VerifyBatchInclusion(VdoReceipt receipt, JsonElement details)
    {
        string batchId = Required(details, "batch_id").GetString()!;
        long firstSequence = Required(details, "first_register_sequence").GetInt64();
        long lastSequence = Required(details, "last_register_sequence").GetInt64();
        int eventCount = Required(details, "batch_event_count").GetInt32();
        int eventIndex = Required(details, "batch_merkle_index").GetInt32();
        JsonElement branch = Required(details, "batch_merkle_branch");
        if (!Guid.TryParseExact(batchId, "D", out _) || firstSequence < 1 || lastSequence < firstSequence ||
            eventCount is < 1 or > 10_000 || eventIndex < 0 || eventIndex >= eventCount ||
            branch.ValueKind != JsonValueKind.Array || branch.GetArrayLength() > 14)
        {
            return false;
        }

        byte[] current = Base64Url.DecodeHash(receipt.EventHash);
        int remainingIndex = eventIndex;
        foreach (JsonElement item in branch.EnumerateArray())
        {
            byte[] sibling = Base64Url.DecodeHash(item.GetString()!);
            byte[] joined = new byte[64];
            if (remainingIndex % 2 == 0)
            {
                current.CopyTo(joined, 0);
                sibling.CopyTo(joined, 32);
            }
            else
            {
                sibling.CopyTo(joined, 0);
                current.CopyTo(joined, 32);
            }

            current = DoubleSha256(joined);
            remainingIndex /= 2;
        }

        return remainingIndex == 0 && current.AsSpan().SequenceEqual(
            Base64Url.DecodeHash(Required(details, "batch_root").GetString()!));
    }

    private static string Combine(string left, string right)
    {
        byte[] leftBytes = FromDisplayHash(left);
        byte[] rightBytes = FromDisplayHash(right);
        byte[] joined = new byte[64];
        leftBytes.CopyTo(joined, 0);
        rightBytes.CopyTo(joined, 32);
        return ToDisplayHash(DoubleSha256(joined));
    }

    private static byte[] DoubleSha256(ReadOnlySpan<byte> value) => SHA256.HashData(SHA256.HashData(value));

    private static byte[] FromDisplayHash(string value)
    {
        if (value.Length != 64)
        {
            throw new InvalidDataException("A hash has the wrong length.");
        }

        byte[] bytes = Convert.FromHexString(value);
        Array.Reverse(bytes);
        return bytes;
    }

    private static string ToDisplayHash(ReadOnlySpan<byte> value)
    {
        byte[] bytes = value.ToArray();
        Array.Reverse(bytes);
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private sealed record WireOutput(long Value, byte[] Script);

    private sealed class WireTransaction
    {
        private WireTransaction(byte[] withoutWitness, IReadOnlyList<WireOutput> outputs)
        {
            WithoutWitness = withoutWitness;
            Outputs = outputs;
        }

        internal byte[] WithoutWitness { get; }

        internal IReadOnlyList<WireOutput> Outputs { get; }

        internal static WireTransaction Parse(ReadOnlyMemory<byte> raw)
        {
            var reader = new WireReader(raw);
            using var canonical = new MemoryStream();
            reader.CopyTo(canonical, 4);
            bool witness = reader.Remaining >= 2 && reader[0] == 0 && reader[1] != 0;
            if (witness)
            {
                reader.Skip(2);
            }

            ulong inputCount = reader.CopyVarIntTo(canonical);
            if (inputCount is < 1 or > 1_000_000)
            {
                throw new InvalidDataException("The transaction input count is invalid.");
            }

            for (ulong index = 0; index < inputCount; index++)
            {
                reader.CopyTo(canonical, 36);
                ulong scriptLength = reader.CopyVarIntTo(canonical);
                reader.CopyTo(canonical, checked(scriptLength + 4));
            }

            ulong outputCount = reader.CopyVarIntTo(canonical);
            if (outputCount is < 1 or > 1_000_000)
            {
                throw new InvalidDataException("The transaction output count is invalid.");
            }

            var outputs = new List<WireOutput>();
            for (ulong index = 0; index < outputCount; index++)
            {
                int valueStart = reader.Position;
                reader.CopyTo(canonical, 8);
                long value = BinaryPrimitives.ReadInt64LittleEndian(raw.Span.Slice(valueStart, 8));
                ulong scriptLength = reader.CopyVarIntTo(canonical);
                int scriptStart = reader.Position;
                reader.CopyTo(canonical, scriptLength);
                outputs.Add(new WireOutput(value, raw.Span.Slice(scriptStart, checked((int)scriptLength)).ToArray()));
            }

            if (witness)
            {
                for (ulong input = 0; input < inputCount; input++)
                {
                    ulong items = reader.ReadVarInt();
                    if (items > 1_000_000)
                    {
                        throw new InvalidDataException("The transaction witness count is invalid.");
                    }

                    for (ulong item = 0; item < items; item++)
                    {
                        ulong length = reader.ReadVarInt();
                        reader.Skip(length);
                    }
                }
            }

            reader.CopyTo(canonical, 4);
            reader.RequireEnd();
            return new WireTransaction(canonical.ToArray(), outputs);
        }
    }

    private ref struct WireReader
    {
        private readonly ReadOnlyMemory<byte> _bytes;

        internal WireReader(ReadOnlyMemory<byte> bytes)
        {
            _bytes = bytes;
            Position = 0;
        }

        internal int Position { get; private set; }

        internal int Remaining => _bytes.Length - Position;

        internal byte this[int offset] => _bytes.Span[Position + offset];

        internal void CopyTo(Stream destination, ulong count)
        {
            int length = checked((int)count);
            if (length < 0 || length > Remaining)
            {
                throw new InvalidDataException("The transaction is truncated.");
            }

            destination.Write(_bytes.Span.Slice(Position, length));
            Position += length;
        }

        internal ulong CopyVarIntTo(Stream destination)
        {
            int start = Position;
            ulong value = ReadVarInt();
            destination.Write(_bytes.Span.Slice(start, Position - start));
            return value;
        }

        internal ulong ReadVarInt()
        {
            byte first = ReadByte();
            if (first < 253)
            {
                return first;
            }

            int size = first switch { 253 => 2, 254 => 4, _ => 8 };
            if (Remaining < size)
            {
                throw new InvalidDataException("The transaction integer is truncated.");
            }

            ulong value = first switch
            {
                253 => BinaryPrimitives.ReadUInt16LittleEndian(_bytes.Span.Slice(Position, 2)),
                254 => BinaryPrimitives.ReadUInt32LittleEndian(_bytes.Span.Slice(Position, 4)),
                _ => BinaryPrimitives.ReadUInt64LittleEndian(_bytes.Span.Slice(Position, 8)),
            };
            Position += size;
            ulong minimum = first switch { 253 => 253, 254 => 65_536, _ => 0x1_0000_0000UL };
            if (value < minimum)
            {
                throw new InvalidDataException("The transaction integer is not canonical.");
            }

            return value;
        }

        internal void Skip(ulong count)
        {
            int length = checked((int)count);
            if (length < 0 || length > Remaining)
            {
                throw new InvalidDataException("The transaction is truncated.");
            }

            Position += length;
        }

        internal void RequireEnd()
        {
            if (Remaining != 0)
            {
                throw new InvalidDataException("The transaction has trailing bytes.");
            }
        }

        private byte ReadByte()
        {
            if (Remaining < 1)
            {
                throw new InvalidDataException("The transaction is truncated.");
            }

            return _bytes.Span[Position++];
        }
    }
}
