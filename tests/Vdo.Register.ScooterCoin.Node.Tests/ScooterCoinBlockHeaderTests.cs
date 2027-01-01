// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vdo.Core;
using Vdo.Register.Abstractions;
using Vdo.Register.Conformance;

namespace Vdo.Register.ScooterCoin.Node.Tests;

public sealed class ScooterCoinBlockHeaderTests
{
    private static readonly RegtestVector Vector = RegtestVector.Load();

    [Fact]
    public void Real_regtest_header_exposes_stake_fields_and_hashes_only_80_bytes()
    {
        ScooterCoinBlockHeader header = ScooterCoinBlockHeader.Parse(Vector.BlockHeader);

        Assert.Equal(117, header.RawBytes.Length);
        Assert.Equal(Vector.BlockHeader, header.RawBytes);
        Assert.Equal(Vector.BlockHeader[..80], header.HashableBytes);
        Assert.Equal(Vector.BlockHash, header.BlockHash);
        Assert.Equal(-1, header.PreviousStakeOutPoint.AsSpan(0, 32).IndexOfAnyExcept((byte)0));
        Assert.Equal(0xffffffff, BinaryPrimitives.ReadUInt32LittleEndian(header.PreviousStakeOutPoint.AsSpan(32, 4)));
        Assert.Empty(header.Signature);
    }

    [Fact]
    public void Real_regtest_merkle_proof_extracts_target_branch_and_index()
    {
        ChainMerkleProof proof = BitcoinMerkleProof.Extract(Vector.MerkleProof, Vector.TargetTransactionId, Vector.BlockHash);

        Assert.Equal(1, proof.TransactionIndex);
        string sibling = Assert.Single(proof.Branch);
        Assert.Equal(Vector.Transactions[0], sibling);
        Assert.Equal(Vector.MerkleRoot, Combine(sibling, Vector.TargetTransactionId));
    }

    [Fact]
    public void Real_regtest_anchor_receipt_verifies_with_pow_and_pos_headers_offline()
    {
        VdoReceipt receipt = CreateRealFixtureReceipt();
        byte[] proofOfStakeHeader = CreateHeader(253);

        Assert.True(ScooterCoinRpcReceiptVerifier.VerifyAnchor(receipt, Vector.BlockHeader));
        Assert.True(ScooterCoinRpcReceiptVerifier.VerifyAnchor(receipt, proofOfStakeHeader));
        Assert.False(ScooterCoinRpcReceiptVerifier.VerifyAnchor(receipt, Vector.BlockHeader.AsMemory(0, 80)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(72)]
    [InlineData(252)]
    [InlineData(253)]
    [InlineData(254)]
    [InlineData(255)]
    [InlineData(256)]
    [InlineData(ScooterCoinBlockHeader.MaxSignatureLength)]
    public void Synthetic_proof_of_stake_signatures_have_variable_canonical_lengths(int signatureLength)
    {
        byte[] raw = CreateHeader(signatureLength);
        ScooterCoinBlockHeader header = ScooterCoinBlockHeader.Parse(raw);

        Assert.Equal(signatureLength, header.Signature.Length);
        Assert.Equal(raw, header.RawBytes);
        Assert.Equal(Vector.BlockHeader[..80], header.HashableBytes);
        Assert.Equal(Vector.BlockHash, header.BlockHash);
        int expectedPrefixLength = signatureLength < 253 ? 1 : signatureLength <= ushort.MaxValue ? 3 : 5;
        Assert.Equal(116 + expectedPrefixLength + signatureLength, raw.Length);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(79)]
    [InlineData(80)]
    [InlineData(115)]
    [InlineData(116)]
    public void Truncated_header_is_rejected(int length)
    {
        Assert.Throws<InvalidDataException>(() => ScooterCoinBlockHeader.Parse(Vector.BlockHeader.AsSpan(0, length)));
    }

    [Fact]
    public void Truncated_signature_is_rejected()
    {
        byte[] raw = CreateHeader(1);
        Assert.Throws<InvalidDataException>(() => ScooterCoinBlockHeader.Parse(raw.AsSpan(0, raw.Length - 1)));
    }

    [Fact]
    public void Trailing_header_garbage_is_rejected()
    {
        byte[] raw = [.. Vector.BlockHeader, 0];
        Assert.Throws<InvalidDataException>(() => ScooterCoinBlockHeader.Parse(raw));
    }

    [Fact]
    public void Oversized_signature_is_rejected_before_allocation()
    {
        byte[] prefix = [0xfd, 0x01, 0x00, 0x01, 0x00];
        byte[] raw = CreateHeaderWithPrefix(prefix);
        Assert.Throws<InvalidDataException>(() => ScooterCoinBlockHeader.Parse(raw));
    }

    [Theory]
    [InlineData(new byte[] { 0xfd, 0x00, 0x00 })]
    [InlineData(new byte[] { 0xfd, 0xfc, 0x00 })]
    [InlineData(new byte[] { 0xfe, 0xff, 0x00, 0x00, 0x00 })]
    [InlineData(new byte[] { 0xff, 0xff, 0xff, 0xff, 0xff, 0x00, 0x00, 0x00, 0x00 })]
    public void Non_canonical_signature_compact_size_is_rejected(byte[] prefix)
    {
        byte[] raw = CreateHeaderWithPrefix(prefix);
        Assert.Throws<InvalidDataException>(() => ScooterCoinBlockHeader.Parse(raw));
    }

    [Fact]
    public void Merkle_proof_is_bound_to_the_requested_block_hash()
    {
        Assert.Throws<InvalidDataException>(() =>
            BitcoinMerkleProof.Extract(Vector.MerkleProof, Vector.TargetTransactionId, new string('0', 64)));
    }

    [Fact]
    public void Merkle_proof_requires_the_requested_transaction()
    {
        Assert.Throws<InvalidDataException>(() =>
            BitcoinMerkleProof.Extract(Vector.MerkleProof, new string('1', 64), Vector.BlockHash));
    }

    [Fact]
    public void Truncated_and_trailing_merkle_proof_bytes_are_rejected()
    {
        Assert.Throws<InvalidDataException>(() =>
            BitcoinMerkleProof.Extract(Vector.MerkleProof.AsSpan(0, Vector.MerkleProof.Length - 1), Vector.TargetTransactionId, Vector.BlockHash));
        Assert.Throws<InvalidDataException>(() =>
            BitcoinMerkleProof.Extract([.. Vector.MerkleProof, 0], Vector.TargetTransactionId, Vector.BlockHash));
    }

    [Fact]
    public void Non_canonical_merkle_hash_count_is_rejected()
    {
        byte[] raw = [.. Vector.MerkleProof[..121], 0xfd, 0x02, 0x00, .. Vector.MerkleProof[122..]];
        Assert.Throws<InvalidDataException>(() =>
            BitcoinMerkleProof.Extract(raw, Vector.TargetTransactionId, Vector.BlockHash));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(3)]
    public void Offline_anchor_rejects_an_invalid_merkle_index(int transactionIndex)
    {
        VdoReceipt receipt = MutateDetails(
            CreateRealFixtureReceipt(),
            details => details["merkle_index"] = transactionIndex);

        Assert.False(ScooterCoinRpcReceiptVerifier.VerifyAnchor(receipt, Vector.BlockHeader));
    }

    [Fact]
    public void Offline_single_transaction_anchor_requires_empty_branch_at_index_zero()
    {
        (VdoReceipt receipt, byte[] rawHeader) = CreateSingleTransactionReceipt();
        Assert.True(ScooterCoinRpcReceiptVerifier.VerifyAnchor(receipt, rawHeader));

        VdoReceipt invalid = MutateDetails(receipt, details => details["merkle_index"] = 1);
        Assert.False(ScooterCoinRpcReceiptVerifier.VerifyAnchor(invalid, rawHeader));
    }

    [Fact]
    public void Offline_anchor_rejects_a_branch_longer_than_the_proof_parser_supports()
    {
        (VdoReceipt receipt, _) = CreateSingleTransactionReceipt();
        string transactionId = receipt.Details.GetProperty("txid").GetString()!;
        string root = transactionId;
        string[] branch = new string[21];
        for (var level = 0; level < branch.Length; level++)
        {
            branch[level] = root;
            root = Combine(root, root);
        }

        (VdoReceipt oversized, byte[] rawHeader) = WithMerkle(receipt, branch, 0, root);
        Assert.False(ScooterCoinRpcReceiptVerifier.VerifyAnchor(oversized, rawHeader));
    }

    [Fact]
    public void Offline_anchor_rejects_an_unambiguous_duplicate_target_leaf()
    {
        (VdoReceipt receipt, _) = CreateSingleTransactionReceipt();
        string transactionId = receipt.Details.GetProperty("txid").GetString()!;
        (VdoReceipt duplicate, byte[] rawHeader) = WithMerkle(
            receipt, [transactionId], 1, Combine(transactionId, transactionId));

        Assert.False(ScooterCoinRpcReceiptVerifier.VerifyAnchor(duplicate, rawHeader));
    }

    [Fact]
    public void Partial_merkle_proof_rejects_an_unflagged_duplicate_target_leaf()
    {
        byte[] raw = Vector.MerkleProof.ToArray();
        raw.AsSpan(154, 32).CopyTo(raw.AsSpan(122, 32));
        string duplicateRoot = Combine(Vector.TargetTransactionId, Vector.TargetTransactionId);
        FromDisplayHash(duplicateRoot).CopyTo(raw.AsSpan(36, 32));
        string blockHash = ScooterCoinBlockHeader.ParsePrefix(raw, out _).BlockHash;

        Assert.Throws<InvalidDataException>(() =>
            BitcoinMerkleProof.Extract(raw, Vector.TargetTransactionId, blockHash));
    }

    [Fact]
    public void Offline_anchor_rejects_final_status_below_the_declared_depth()
    {
        VdoReceipt receipt = MutateDetails(CreateRealFixtureReceipt(), details =>
        {
            details["confirmation_depth"] = 1;
            details["required_confirmation_depth"] = 2;
        });

        Assert.False(ScooterCoinRpcReceiptVerifier.VerifyAnchor(receipt, Vector.BlockHeader));
    }

    [Fact]
    public void Offline_anchor_rejects_value_burned_to_the_data_output()
    {
        (VdoReceipt receipt, byte[] rawHeader) = CreateSingleTransactionReceipt(raw =>
        {
            byte[] payload = ScooterCoinCommitments.CreateAnchorPayload(Base64Url.Encode(Vector.EventHash));
            int payloadOffset = raw.AsSpan().IndexOf(payload);
            Assert.True(payloadOffset > 11);
            int valueOffset = payloadOffset - 11;
            Assert.Equal(0, BinaryPrimitives.ReadInt64LittleEndian(raw.AsSpan(valueOffset, 8)));
            BinaryPrimitives.WriteInt64LittleEndian(raw.AsSpan(valueOffset, 8), 1);
        });

        Assert.False(ScooterCoinRpcReceiptVerifier.VerifyAnchor(receipt, rawHeader));
    }

    [Fact]
    public void Offline_anchor_accepts_segwit_witness_before_locktime_without_changing_txid()
    {
        byte[] raw = Vector.RawTransaction;
        byte[] segwit =
        [
            .. raw[..4], 0, 1,
            .. raw[4..^4],
            1, 1, 0,
            .. raw[^4..],
        ];
        VdoReceipt receipt = MutateDetails(
            CreateRealFixtureReceipt(),
            details => details["raw_transaction"] = Base64Url.Encode(segwit));

        Assert.True(ScooterCoinRpcReceiptVerifier.VerifyAnchor(receipt, Vector.BlockHeader));
    }

    private static byte[] CreateHeader(int signatureLength)
    {
        using MemoryStream stream = new();
        stream.Write(Vector.BlockHeader, 0, 116);
        WriteCompactSize(stream, (ulong)signatureLength);
        stream.Write(new byte[signatureLength]);
        return stream.ToArray();
    }

    private static byte[] CreateHeaderWithPrefix(byte[] prefix)
    {
        using MemoryStream stream = new();
        stream.Write(Vector.BlockHeader, 0, 116);
        stream.Write(prefix);
        return stream.ToArray();
    }

    private static void WriteCompactSize(Stream stream, ulong value)
    {
        if (value < 253)
        {
            stream.WriteByte((byte)value);
            return;
        }

        int size = value <= ushort.MaxValue ? 2 : value <= uint.MaxValue ? 4 : 8;
        stream.WriteByte(size == 2 ? (byte)253 : size == 4 ? (byte)254 : (byte)255);
        for (var index = 0; index < size; index++)
        {
            stream.WriteByte((byte)(value >> (8 * index)));
        }
    }

    private static string Combine(string left, string right)
    {
        byte[] leftBytes = Convert.FromHexString(left);
        byte[] rightBytes = Convert.FromHexString(right);
        Array.Reverse(leftBytes);
        Array.Reverse(rightBytes);
        byte[] hash = SHA256.HashData(SHA256.HashData([.. leftBytes, .. rightBytes]));
        Array.Reverse(hash);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static VdoReceipt CreateRealFixtureReceipt()
    {
        ChainMerkleProof proof = BitcoinMerkleProof.Extract(Vector.MerkleProof, Vector.TargetTransactionId, Vector.BlockHash);
        string previousBlockHash = ToDisplayHash(Vector.BlockHeader.AsSpan(4, 32));
        var details = new Dictionary<string, object?>
        {
            ["chain_id"] = "regtest",
            ["genesis_hash"] = new string('0', 64),
            ["raw_transaction"] = Base64Url.Encode(Vector.RawTransaction),
            ["txid"] = Vector.TargetTransactionId,
            ["output_index"] = 1,
            ["block_header"] = new Dictionary<string, object?>
            {
                ["version"] = BinaryPrimitives.ReadInt32LittleEndian(Vector.BlockHeader.AsSpan(0, 4)),
                ["previous_block_hash"] = previousBlockHash,
                ["merkle_root"] = Vector.MerkleRoot,
                ["time"] = BinaryPrimitives.ReadUInt32LittleEndian(Vector.BlockHeader.AsSpan(68, 4)),
                ["height"] = Vector.BlockHeight,
            },
            ["block_hash"] = Vector.BlockHash,
            ["block_height"] = Vector.BlockHeight,
            ["merkle_branch"] = proof.Branch,
            ["merkle_index"] = proof.TransactionIndex,
            ["confirmation_depth"] = 2,
            ["required_confirmation_depth"] = 2,
            ["observed_tip_hash"] = Vector.BlockHash,
        };
        var signer = new SyntheticSignatureProvider();
        var placeholder = new VdoReceipt(
            "scootercoin",
            "regtest",
            "vdo-scootercoin-anchor-v1",
            Guid.Parse("00000000-0000-0000-0000-000000000001"),
            Base64Url.Encode(Vector.EventHash),
            0,
            "anchor",
            FinalityStatus.Final,
            new DateTimeOffset(2026, 12, 8, 13, 0, 0, TimeSpan.Zero),
            JsonSerializer.SerializeToElement(details),
            Base64Url.Encode(new byte[32]),
            new Signature(signer.Suite, signer.KeyId, Base64Url.Encode([0])));
        string receiptHash = Base64Url.Encode(HashBindings.ComputeReceiptHash(placeholder));
        Signature signature = signer.Sign(HashBindings.ReceiptSignaturePreimage(Base64Url.DecodeHash(receiptHash)));
        return placeholder with { ReceiptHash = receiptHash, ReceiptSignature = signature };
    }

    private static string ToDisplayHash(ReadOnlySpan<byte> value)
    {
        byte[] copy = value.ToArray();
        Array.Reverse(copy);
        return Convert.ToHexString(copy).ToLowerInvariant();
    }

    private static (VdoReceipt Receipt, byte[] RawHeader) CreateSingleTransactionReceipt(Action<byte[]>? mutateRaw = null)
    {
        byte[] raw = Vector.RawTransaction.ToArray();
        mutateRaw?.Invoke(raw);
        string transactionId = ToDisplayHash(SHA256.HashData(SHA256.HashData(raw)));
        VdoReceipt receipt = MutateDetails(CreateRealFixtureReceipt(), details =>
        {
            details["raw_transaction"] = Base64Url.Encode(raw);
            details["txid"] = transactionId;
        });
        return WithMerkle(receipt, [], 0, transactionId);
    }

    private static (VdoReceipt Receipt, byte[] RawHeader) WithMerkle(
        VdoReceipt receipt,
        IReadOnlyList<string> branch,
        int transactionIndex,
        string merkleRoot)
    {
        byte[] rawHeader = Vector.BlockHeader.ToArray();
        FromDisplayHash(merkleRoot).CopyTo(rawHeader.AsSpan(36, 32));
        string blockHash = ScooterCoinBlockHeader.Parse(rawHeader).BlockHash;
        VdoReceipt updated = MutateDetails(receipt, details =>
        {
            details["merkle_branch"] = new JsonArray(branch.Select(item => JsonValue.Create(item)).ToArray());
            details["merkle_index"] = transactionIndex;
            details["block_hash"] = blockHash;
            details["block_header"]!.AsObject()["merkle_root"] = merkleRoot;
        });
        return (updated, rawHeader);
    }

    private static VdoReceipt MutateDetails(VdoReceipt receipt, Action<JsonObject> mutate)
    {
        JsonObject details = JsonNode.Parse(receipt.Details.GetRawText())!.AsObject();
        mutate(details);
        var signer = new SyntheticSignatureProvider();
        VdoReceipt placeholder = receipt with
        {
            Details = JsonSerializer.SerializeToElement(details),
            ReceiptHash = Base64Url.Encode(new byte[32]),
            ReceiptSignature = new Signature(signer.Suite, signer.KeyId, Base64Url.Encode([0])),
        };
        string receiptHash = Base64Url.Encode(HashBindings.ComputeReceiptHash(placeholder));
        Signature signature = signer.Sign(HashBindings.ReceiptSignaturePreimage(Base64Url.DecodeHash(receiptHash)));
        return placeholder with { ReceiptHash = receiptHash, ReceiptSignature = signature };
    }

    private static byte[] FromDisplayHash(string value)
    {
        byte[] bytes = Convert.FromHexString(value);
        Array.Reverse(bytes);
        return bytes;
    }

    private sealed record RegtestVector(
        int BlockHeight,
        string BlockHash,
        string MerkleRoot,
        string[] Transactions,
        string TargetTransactionId,
        byte[] BlockHeader,
        byte[] MerkleProof,
        byte[] RawTransaction,
        byte[] EventHash)
    {
        internal static RegtestVector Load()
        {
            string path = Path.Combine(AppContext.BaseDirectory, "TestVectors", "regtest-height-111.json");
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
            JsonElement root = document.RootElement;
            return new RegtestVector(
                root.GetProperty("block_height").GetInt32(),
                root.GetProperty("block_hash").GetString()!,
                root.GetProperty("merkle_root").GetString()!,
                root.GetProperty("transactions").EnumerateArray().Select(item => item.GetString()!).ToArray(),
                root.GetProperty("target_txid").GetString()!,
                Hex(root, "block_header_hex"),
                Hex(root, "merkle_proof_hex"),
                Hex(root, "raw_transaction_hex"),
                Hex(root, "event_hash_hex"));
        }

        private static byte[] Hex(JsonElement root, string name) => Convert.FromHexString(root.GetProperty(name).GetString()!);
    }
}
