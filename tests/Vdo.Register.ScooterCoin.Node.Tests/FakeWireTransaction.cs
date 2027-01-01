// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Buffers.Binary;
using System.Security.Cryptography;
using ScooterCoinSim;

namespace Vdo.Register.ScooterCoin.Node.Tests;

internal sealed record FakeWireOutput(long Value, byte[] Script);

internal sealed record FakeWireTransaction(OutPoint Input, IReadOnlyList<FakeWireOutput> Outputs, byte[] Raw)
{
    internal string TransactionId => NodeHash(Raw);

    internal static FakeWireTransaction Create(OutPoint input, long changeValue, byte[] payload)
    {
        using var stream = new MemoryStream();
        WriteInt32(stream, 2);
        WriteVarInt(stream, 1);
        byte[] previous = Convert.FromHexString(input.TransactionId);
        Array.Reverse(previous);
        stream.Write(previous);
        WriteInt32(stream, input.OutputIndex);
        WriteVarInt(stream, 0);
        WriteUInt32(stream, 0xffffffff);
        WriteVarInt(stream, 2);
        WriteInt64(stream, changeValue);
        byte[] changeScript = new byte[25];
        changeScript[0] = 0x76;
        changeScript[1] = 0xa9;
        changeScript[2] = 20;
        changeScript.AsSpan(3, 20).Fill(0x56);
        changeScript[23] = 0x88;
        changeScript[24] = 0xac;
        WriteVarInt(stream, (ulong)changeScript.Length);
        stream.Write(changeScript);
        WriteInt64(stream, 0);
        byte[] dataScript = new byte[payload.Length + 2];
        dataScript[0] = 0x6a;
        dataScript[1] = checked((byte)payload.Length);
        payload.CopyTo(dataScript, 2);
        WriteVarInt(stream, (ulong)dataScript.Length);
        stream.Write(dataScript);
        WriteUInt32(stream, 0);
        return new FakeWireTransaction(input, [new FakeWireOutput(changeValue, changeScript), new FakeWireOutput(0, dataScript)], stream.ToArray());
    }

    internal static FakeWireTransaction Parse(byte[] raw)
    {
        var reader = new Reader(raw);
        _ = reader.ReadInt32();
        if (reader.ReadVarInt() != 1)
        {
            throw new InvalidDataException("The fake wire transaction requires one input.");
        }

        byte[] previous = reader.Read(32);
        Array.Reverse(previous);
        var input = new OutPoint(Convert.ToHexString(previous).ToLowerInvariant(), reader.ReadInt32());
        int inputScriptLength = checked((int)reader.ReadVarInt());
        _ = reader.Read(inputScriptLength);
        _ = reader.ReadUInt32();
        ulong outputCount = reader.ReadVarInt();
        if (outputCount > 100)
        {
            throw new InvalidDataException("The fake wire transaction has too many outputs.");
        }

        var outputs = new List<FakeWireOutput>();
        for (ulong index = 0; index < outputCount; index++)
        {
            long value = reader.ReadInt64();
            int scriptLength = checked((int)reader.ReadVarInt());
            outputs.Add(new FakeWireOutput(value, reader.Read(scriptLength)));
        }

        _ = reader.ReadUInt32();
        if (reader.Remaining != 0)
        {
            throw new InvalidDataException("The fake wire transaction has trailing bytes.");
        }

        return new FakeWireTransaction(input, outputs, raw);
    }

    internal Transaction ToSimulator(Func<OutPoint, OutPoint> mapInput)
    {
        if (Outputs.Count != 2 || Outputs[0].Value <= 0 || Outputs[1].Value != 0 ||
            !TryGetData(Outputs[1].Script, out byte[]? payload))
        {
            throw new InvalidDataException("The fake wire anchor has an invalid output layout.");
        }

        return new Transaction(
            [new TransactionInput(mapInput(Input))],
            [
                TransactionOutput.PayToSyntheticKey(Outputs[0].Value, "simkey:vdo-register-funding"),
                TransactionOutput.CreateDataCarrier(payload),
            ]);
    }

    private static string NodeHash(byte[] raw)
    {
        byte[] hash = SHA256.HashData(SHA256.HashData(raw));
        Array.Reverse(hash);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static bool TryGetData(byte[] script, out byte[]? payload)
    {
        payload = null;
        if (script.Length < 2 || script[0] != 0x6a || script[1] + 2 != script.Length)
        {
            return false;
        }

        payload = script[2..];
        return true;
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

    private static void WriteInt32(Stream stream, int value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        stream.Write(bytes);
    }

    private static void WriteUInt32(Stream stream, uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        stream.Write(bytes);
    }

    private static void WriteInt64(Stream stream, long value)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
        stream.Write(bytes);
    }

    private ref struct Reader(byte[] raw)
    {
        private readonly byte[] _raw = raw;
        internal int Offset { get; private set; }

        internal int Remaining => _raw.Length - Offset;

        internal byte[] Read(int count)
        {
            if (count < 0 || count > Remaining)
            {
                throw new InvalidDataException("The fake wire transaction is truncated.");
            }

            byte[] result = _raw.AsSpan(Offset, count).ToArray();
            Offset += count;
            return result;
        }

        internal int ReadInt32() => BinaryPrimitives.ReadInt32LittleEndian(Read(4));

        internal uint ReadUInt32() => BinaryPrimitives.ReadUInt32LittleEndian(Read(4));

        internal long ReadInt64() => BinaryPrimitives.ReadInt64LittleEndian(Read(8));

        internal ulong ReadVarInt()
        {
            byte first = Read(1)[0];
            if (first < 253)
            {
                return first;
            }

            int size = first == 253 ? 2 : first == 254 ? 4 : 8;
            byte[] encoded = Read(size);
            ulong value = first switch
            {
                253 => BinaryPrimitives.ReadUInt16LittleEndian(encoded),
                254 => BinaryPrimitives.ReadUInt32LittleEndian(encoded),
                _ => BinaryPrimitives.ReadUInt64LittleEndian(encoded),
            };
            ulong minimum = first == 253 ? 253 : first == 254 ? 65_536 : 0x1_0000_0000UL;
            if (value < minimum)
            {
                throw new InvalidDataException("The fake wire integer is not canonical.");
            }

            return value;
        }
    }
}
