// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Vdo.Register.ScooterCoin.Node;

/// <summary>Decodes Bitcoin merkle-block proofs; this is not a raw transaction codec.</summary>
internal static class BitcoinMerkleProof
{
    internal static ChainMerkleProof Extract(ReadOnlySpan<byte> proof, string transactionId, string expectedBlockHash)
    {
        ScooterCoinBlockHeader header = ScooterCoinBlockHeader.ParsePrefix(proof, out int headerLength);
        if (!string.Equals(header.BlockHash, expectedBlockHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The merkle proof header does not match the requested block.");
        }

        var reader = new ProofReader(proof[headerLength..]);
        int transactionCount = checked((int)reader.ReadUInt32());
        if (transactionCount < 1 || transactionCount > 1_000_000)
        {
            throw new InvalidDataException("The merkle proof transaction count is invalid.");
        }

        int hashCount = checked((int)reader.ReadVarInt());
        if (hashCount < 1 || hashCount > transactionCount * 2)
        {
            throw new InvalidDataException("The merkle proof hash count is invalid.");
        }

        byte[][] hashes = new byte[hashCount][];
        for (var index = 0; index < hashes.Length; index++)
        {
            hashes[index] = reader.ReadBytes(32);
        }

        int flagLength = checked((int)reader.ReadVarInt());
        if (flagLength < 1 || flagLength > transactionCount * 2)
        {
            throw new InvalidDataException("The merkle proof flags are invalid.");
        }

        byte[] flags = reader.ReadBytes(flagLength);
        reader.RequireEnd();
        var state = new Traversal(transactionCount, hashes, flags, FromDisplayHash(transactionId));
        int rootHeight = 0;
        while (TreeWidth(transactionCount, rootHeight) > 1)
        {
            rootHeight++;
        }

        Node root = state.Traverse(rootHeight, 0);
        if (!state.Found || state.HashIndex != hashes.Length)
        {
            throw new InvalidDataException("The merkle proof does not contain exactly one target and all declared hashes.");
        }

        if (!root.Hash.AsSpan().SequenceEqual(header.HashableBytes.AsSpan(36, 32)))
        {
            throw new InvalidDataException("The merkle proof root does not match the block header.");
        }

        return new ChainMerkleProof(state.Branch.Select(ToDisplayHash).ToArray(), state.TransactionIndex);
    }

    /// <summary>
    /// Recomputes the root from a displayed transaction id and displayed sibling hashes, hashing their
    /// little-endian form as the node does. Malformed input is a failed check, never an exception.
    /// </summary>
    internal static bool VerifyBranch(string transactionId, IReadOnlyList<string> branch, int transactionIndex, string merkleRoot)
    {
        if (transactionId is null || branch is null || merkleRoot is null || transactionIndex < 0 || branch.Count > 32)
        {
            return false;
        }

        try
        {
            byte[] current = FromDisplayHash(transactionId);
            int index = transactionIndex;
            foreach (string sibling in branch)
            {
                if (sibling is null)
                {
                    return false;
                }

                byte[] other = FromDisplayHash(sibling);
                current = index % 2 == 0 ? Combine(current, other) : Combine(other, current);
                index /= 2;
            }

            return index == 0 && current.AsSpan().SequenceEqual(FromDisplayHash(merkleRoot));
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
        {
            return false;
        }
    }

    private static int TreeWidth(int transactionCount, int height) => ((transactionCount - 1) >> height) + 1;

    private static byte[] Combine(byte[] left, byte[] right)
    {
        byte[] joined = new byte[64];
        left.CopyTo(joined, 0);
        right.CopyTo(joined, 32);
        return SHA256.HashData(SHA256.HashData(joined));
    }

    private static byte[] FromDisplayHash(string value)
    {
        if (value.Length != 64)
        {
            throw new ArgumentException("A transaction id must contain 32 bytes.", nameof(value));
        }

        byte[] hash = Convert.FromHexString(value);
        Array.Reverse(hash);
        return hash;
    }

    private static string ToDisplayHash(byte[] value)
    {
        byte[] copy = value.ToArray();
        Array.Reverse(copy);
        return Convert.ToHexString(copy).ToLowerInvariant();
    }

    private sealed record Node(byte[] Hash, bool ContainsTarget);

    private sealed class Traversal
    {
        private readonly int _transactionCount;
        private readonly byte[][] _hashes;
        private readonly byte[] _flags;
        private readonly byte[] _target;
        private int _flagIndex;

        internal Traversal(int transactionCount, byte[][] hashes, byte[] flags, byte[] target)
        {
            _transactionCount = transactionCount;
            _hashes = hashes;
            _flags = flags;
            _target = target;
        }

        internal int HashIndex { get; private set; }

        internal int TransactionIndex { get; private set; } = -1;

        internal bool Found { get; private set; }

        internal List<byte[]> Branch { get; } = [];

        internal Node Traverse(int height, int position)
        {
            bool flag = ReadFlag();
            if (height == 0 || !flag)
            {
                if (HashIndex >= _hashes.Length)
                {
                    throw new InvalidDataException("The merkle proof has too few hashes.");
                }

                byte[] hash = _hashes[HashIndex++];
                bool contains = false;
                if (height == 0 && hash.AsSpan().SequenceEqual(_target))
                {
                    // An unflagged equal leaf is a real duplicate, not the synthetic right node
                    // used for an odd level. Accepting it recreates CVE-2012-2459 ambiguity.
                    if (!flag || Found)
                    {
                        throw new InvalidDataException("The merkle proof contains the transaction more than once.");
                    }

                    Found = true;
                    TransactionIndex = position;
                    contains = true;
                }

                return new Node(hash, contains);
            }

            Node left = Traverse(height - 1, position * 2);
            bool hasRight = position * 2 + 1 < TreeWidth(_transactionCount, height - 1);
            Node right = hasRight ? Traverse(height - 1, position * 2 + 1) : left with { ContainsTarget = false };
            if (left.ContainsTarget)
            {
                Branch.Add(hasRight ? right.Hash : left.Hash);
            }
            else if (right.ContainsTarget)
            {
                Branch.Add(left.Hash);
            }

            return new Node(Combine(left.Hash, right.Hash), left.ContainsTarget || right.ContainsTarget);
        }

        private bool ReadFlag()
        {
            int byteIndex = _flagIndex / 8;
            if (byteIndex >= _flags.Length)
            {
                throw new InvalidDataException("The merkle proof has too few flags.");
            }

            bool value = (_flags[byteIndex] & (1 << (_flagIndex % 8))) != 0;
            _flagIndex++;
            return value;
        }
    }

    private ref struct ProofReader
    {
        private readonly ReadOnlySpan<byte> _bytes;
        private int _offset;

        internal ProofReader(ReadOnlySpan<byte> bytes)
        {
            _bytes = bytes;
            _offset = 0;
        }

        internal byte[] ReadBytes(int count)
        {
            if (count < 0 || _offset + count > _bytes.Length)
            {
                throw new InvalidDataException("The merkle proof is truncated.");
            }

            byte[] result = _bytes.Slice(_offset, count).ToArray();
            _offset += count;
            return result;
        }

        internal uint ReadUInt32()
        {
            byte[] bytes = ReadBytes(4);
            return BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        }

        internal ulong ReadVarInt()
        {
            byte first = ReadBytes(1)[0];
            if (first < 253)
            {
                return first;
            }

            int size = first switch { 253 => 2, 254 => 4, _ => 8 };
            byte[] bytes = ReadBytes(size);
            ulong value = 0;
            for (var index = 0; index < size; index++)
            {
                value |= (ulong)bytes[index] << (8 * index);
            }

            ulong minimum = first switch { 253 => 253, 254 => 65_536, _ => 0x1_0000_0000UL };
            if (value < minimum)
            {
                throw new InvalidDataException("The merkle proof uses a non-canonical integer.");
            }

            return value;
        }

        internal void RequireEnd()
        {
            if (_offset != _bytes.Length)
            {
                throw new InvalidDataException("The merkle proof has trailing bytes.");
            }
        }
    }
}
