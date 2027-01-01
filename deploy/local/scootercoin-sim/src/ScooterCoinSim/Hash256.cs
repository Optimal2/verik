// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Security.Cryptography;
using System.Text;

namespace ScooterCoinSim;

internal static class Hash256
{
    internal const int ByteLength = 32;
    internal const string Zero = "0000000000000000000000000000000000000000000000000000000000000000";

    internal static string DoubleSha256(ReadOnlySpan<byte> data)
    {
        byte[] first = SHA256.HashData(data);
        byte[] second = SHA256.HashData(first);
        return Convert.ToHexString(second).ToLowerInvariant();
    }

    internal static string DoubleSha256(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        byte[] joined = new byte[left.Length + right.Length];
        left.CopyTo(joined);
        right.CopyTo(joined.AsSpan(left.Length));
        return DoubleSha256(joined);
    }

    internal static string Normalize(string value, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        if (value.Length != ByteLength * 2)
        {
            throw new ArgumentException("A SHA-256 hash must contain exactly 64 hexadecimal characters.", parameterName);
        }

        try
        {
            _ = Convert.FromHexString(value);
        }
        catch (FormatException exception)
        {
            throw new ArgumentException("A SHA-256 hash must be hexadecimal.", parameterName, exception);
        }

        return value.ToLowerInvariant();
    }

    internal static byte[] ToBytes(string hash) => Convert.FromHexString(hash);

    internal static void Write(BinaryWriter writer, string hash) => writer.Write(ToBytes(hash));

    internal static string Read(BinaryReader reader) => Convert.ToHexString(reader.ReadBytes(ByteLength)).ToLowerInvariant();

    internal static string ReadString(BinaryReader reader)
    {
        int length = reader.ReadInt32();
        if (length < 0 || length > 16 * 1024 * 1024)
        {
            throw new InvalidDataException("The snapshot contains an invalid string length.");
        }

        byte[] bytes = reader.ReadBytes(length);
        if (bytes.Length != length)
        {
            throw new EndOfStreamException("The snapshot ended inside a string.");
        }

        return Encoding.UTF8.GetString(bytes);
    }

    internal static void WriteString(BinaryWriter writer, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }

    internal static byte[] ReadByteArray(BinaryReader reader)
    {
        int length = reader.ReadInt32();
        if (length < 0 || length > 16 * 1024 * 1024)
        {
            throw new InvalidDataException("The snapshot contains an invalid byte array length.");
        }

        byte[] bytes = reader.ReadBytes(length);
        return bytes.Length == length
            ? bytes
            : throw new EndOfStreamException("The snapshot ended inside a byte array.");
    }

    internal static void WriteByteArray(BinaryWriter writer, ReadOnlySpan<byte> value)
    {
        writer.Write(value.Length);
        writer.Write(value);
    }
}
