// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Vdo.Register.ScooterCoin.Node;

/// <summary>
/// ScooterCoin's extended block header: the 80-byte PoW header, a stake outpoint and a
/// CompactSize-prefixed block signature. Only the first 80 bytes contribute to the block hash.
/// </summary>
internal sealed class ScooterCoinBlockHeader
{
    internal const int HashableLength = 80;
    internal const int StakeOutPointLength = 36;
    internal const int MaxSignatureLength = 64 * 1024;

    private ScooterCoinBlockHeader(
        byte[] rawBytes,
        byte[] hashableBytes,
        byte[] previousStakeOutPoint,
        byte[] signature)
    {
        RawBytes = rawBytes;
        HashableBytes = hashableBytes;
        PreviousStakeOutPoint = previousStakeOutPoint;
        Signature = signature;
        BlockHash = ToDisplayHash(DoubleSha256(hashableBytes));
    }

    internal byte[] RawBytes { get; }

    internal byte[] HashableBytes { get; }

    internal byte[] PreviousStakeOutPoint { get; }

    internal byte[] Signature { get; }

    internal string BlockHash { get; }

    internal static ScooterCoinBlockHeader Parse(ReadOnlySpan<byte> raw)
    {
        ScooterCoinBlockHeader header = ParsePrefix(raw, out int consumed);
        if (consumed != raw.Length)
        {
            throw new InvalidDataException("The block header has trailing bytes.");
        }

        return header;
    }

    internal static ScooterCoinBlockHeader ParsePrefix(ReadOnlySpan<byte> raw, out int consumed)
    {
        var reader = new HeaderReader(raw);
        byte[] hashable = reader.ReadBytes(HashableLength);
        byte[] stakeOutPoint = reader.ReadBytes(StakeOutPointLength);
        ulong signatureLength = reader.ReadCompactSize();
        if (signatureLength > MaxSignatureLength)
        {
            throw new InvalidDataException("The block signature exceeds the 64 KiB limit.");
        }

        byte[] signature = reader.ReadBytes(checked((int)signatureLength));
        consumed = reader.Offset;
        return new ScooterCoinBlockHeader(raw[..consumed].ToArray(), hashable, stakeOutPoint, signature);
    }

    private static byte[] DoubleSha256(ReadOnlySpan<byte> value) => SHA256.HashData(SHA256.HashData(value));

    private static string ToDisplayHash(ReadOnlySpan<byte> value)
    {
        byte[] copy = value.ToArray();
        Array.Reverse(copy);
        return Convert.ToHexString(copy).ToLowerInvariant();
    }

    private ref struct HeaderReader
    {
        private readonly ReadOnlySpan<byte> _bytes;

        internal HeaderReader(ReadOnlySpan<byte> bytes)
        {
            _bytes = bytes;
        }

        internal int Offset { get; private set; }

        internal byte[] ReadBytes(int count)
        {
            if (count < 0 || count > _bytes.Length - Offset)
            {
                throw new InvalidDataException("The block header is truncated.");
            }

            byte[] result = _bytes.Slice(Offset, count).ToArray();
            Offset += count;
            return result;
        }

        internal ulong ReadCompactSize()
        {
            byte first = ReadBytes(1)[0];
            if (first < 253)
            {
                return first;
            }

            int size = first switch { 253 => 2, 254 => 4, _ => 8 };
            byte[] encoded = ReadBytes(size);
            ulong value = first switch
            {
                253 => BinaryPrimitives.ReadUInt16LittleEndian(encoded),
                254 => BinaryPrimitives.ReadUInt32LittleEndian(encoded),
                _ => BinaryPrimitives.ReadUInt64LittleEndian(encoded),
            };
            ulong minimum = first switch { 253 => 253, 254 => 65_536, _ => 0x1_0000_0000UL };
            if (value < minimum)
            {
                throw new InvalidDataException("The block signature length is not canonical.");
            }

            return value;
        }
    }
}
