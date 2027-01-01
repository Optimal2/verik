// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Buffers.Binary;
using System.Security.Cryptography;
using ScooterCoinSim;

namespace Vdo.Register.ScooterCoin.Node.Tests;

internal static class FakeBitcoinProofs
{
    private static readonly Dictionary<string, string> ProofTransactions = new(StringComparer.Ordinal);

    internal static byte[] Create(
        Block block,
        string previousBlockHash,
        string transactionId,
        Func<string, string>? transactionIdMap = null)
    {
        string[] simulatorIds = block.Transactions.Select(item => item.TxId).ToArray();
        int target = Array.FindIndex(simulatorIds, item => item == transactionId);
        if (target < 0)
        {
            throw new ArgumentException("The fake transaction is not in the block.", nameof(transactionId));
        }

        string[] transactionIds = simulatorIds.Select(item => transactionIdMap?.Invoke(item) ?? item).ToArray();
        var writer = new ProofWriter(CreateHeader(block, previousBlockHash, transactionIdMap), transactionIds, target);
        byte[] proof = writer.Create();
        lock (ProofTransactions)
        {
            ProofTransactions[Convert.ToHexString(proof)] = transactionIds[target];
        }

        return proof;
    }

    internal static string GetTransactionId(byte[] proof)
    {
        lock (ProofTransactions)
        {
            return ProofTransactions[Convert.ToHexString(proof)];
        }
    }

    internal static byte[] CreateHeader(
        Block block,
        string previousBlockHash,
        Func<string, string>? transactionIdMap = null)
    {
        byte[] header = new byte[117];
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0, 4), block.Header.Version);
        FromDisplay(previousBlockHash).CopyTo(header, 4);
        ComputeRoot(block.Transactions.Select(item => transactionIdMap?.Invoke(item.TxId) ?? item.TxId).ToArray()).CopyTo(header, 36);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(68, 4), checked((uint)block.Header.Time));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(72, 4), 0x207fffff);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(76, 4), checked((uint)block.Header.Height));
        header.AsSpan(112, 4).Fill(0xff);
        header[116] = 0;
        return header;
    }

    internal static string NodeHash(byte[] rawHeader) => ScooterCoinBlockHeader.Parse(rawHeader).BlockHash;

    internal static string DisplayRoot(string[] transactionIds) => ToDisplay(ComputeRoot(transactionIds));

    private static byte[] ComputeRoot(string[] transactionIds)
    {
        if (transactionIds.Length == 0)
        {
            return new byte[32];
        }

        int rootHeight = 0;
        while (Width(transactionIds.Length, rootHeight) > 1)
        {
            rootHeight++;
        }

        return Compute(transactionIds, rootHeight, 0);
    }

    private static byte[] Compute(string[] transactionIds, int height, int position)
    {
        if (height == 0)
        {
            return FromDisplay(transactionIds[position]);
        }

        byte[] left = Compute(transactionIds, height - 1, position * 2);
        byte[] right = position * 2 + 1 < Width(transactionIds.Length, height - 1)
            ? Compute(transactionIds, height - 1, position * 2 + 1)
            : left;
        return Combine(left, right);
    }

    private static int Width(int count, int height) => ((count - 1) >> height) + 1;

    private static byte[] Combine(byte[] left, byte[] right)
    {
        byte[] joined = new byte[64];
        left.CopyTo(joined, 0);
        right.CopyTo(joined, 32);
        return SHA256.HashData(SHA256.HashData(joined));
    }

    private static byte[] FromDisplay(string value)
    {
        byte[] bytes = Convert.FromHexString(value);
        Array.Reverse(bytes);
        return bytes;
    }

    private static string ToDisplay(byte[] value)
    {
        byte[] copy = value.ToArray();
        Array.Reverse(copy);
        return Convert.ToHexString(copy).ToLowerInvariant();
    }

    private sealed class ProofWriter
    {
        private readonly byte[] _header;
        private readonly string[] _transactionIds;
        private readonly int _target;
        private readonly List<bool> _flags = [];
        private readonly List<byte[]> _hashes = [];

        internal ProofWriter(byte[] header, string[] transactionIds, int target)
        {
            _header = header;
            _transactionIds = transactionIds;
            _target = target;
        }

        internal byte[] Create()
        {
            int rootHeight = 0;
            while (Width(_transactionIds.Length, rootHeight) > 1)
            {
                rootHeight++;
            }

            Traverse(rootHeight, 0);
            using MemoryStream stream = new();
            stream.Write(_header);
            Span<byte> transactionCount = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(transactionCount, checked((uint)_transactionIds.Length));
            stream.Write(transactionCount);
            WriteVarInt(stream, (ulong)_hashes.Count);
            foreach (byte[] hash in _hashes)
            {
                stream.Write(hash);
            }

            byte[] flags = new byte[(_flags.Count + 7) / 8];
            for (var index = 0; index < _flags.Count; index++)
            {
                if (_flags[index])
                {
                    flags[index / 8] |= (byte)(1 << (index % 8));
                }
            }

            WriteVarInt(stream, (ulong)flags.Length);
            stream.Write(flags);
            return stream.ToArray();
        }

        private void Traverse(int height, int position)
        {
            int firstLeaf = position << height;
            int endLeaf = Math.Min(_transactionIds.Length, (position + 1) << height);
            bool containsTarget = _target >= firstLeaf && _target < endLeaf;
            bool flag = height == 0 || containsTarget;
            _flags.Add(flag);
            if (height == 0)
            {
                _hashes.Add(FromDisplay(_transactionIds[position]));
                return;
            }

            if (!flag)
            {
                _hashes.Add(Compute(_transactionIds, height, position));
                return;
            }

            Traverse(height - 1, position * 2);
            if (position * 2 + 1 < Width(_transactionIds.Length, height - 1))
            {
                Traverse(height - 1, position * 2 + 1);
            }
        }

        private static void WriteVarInt(Stream stream, ulong value)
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
    }
}
