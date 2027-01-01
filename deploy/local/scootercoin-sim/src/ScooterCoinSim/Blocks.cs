// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Collections.ObjectModel;
using System.Text;

namespace ScooterCoinSim;

/// <summary>A block header hashed with double-SHA-256.</summary>
public sealed record BlockHeader
{
    public BlockHeader(int version, string previousBlockHash, string merkleRoot, long time, long height)
    {
        if (version <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(version));
        }

        if (time < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(time));
        }

        if (height < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(height));
        }

        Version = version;
        PreviousBlockHash = Hash256.Normalize(previousBlockHash, nameof(previousBlockHash));
        MerkleRoot = Hash256.Normalize(merkleRoot, nameof(merkleRoot));
        Time = time;
        Height = height;
    }

    public int Version { get; }

    public string PreviousBlockHash { get; }

    public string MerkleRoot { get; }

    public long Time { get; }

    public long Height { get; }

    public string Hash => Hash256.DoubleSha256(ToCanonicalBytes());

    public byte[] ToCanonicalBytes()
    {
        using MemoryStream stream = new();
        using BinaryWriter writer = new(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write(Version);
        Hash256.Write(writer, PreviousBlockHash);
        Hash256.Write(writer, MerkleRoot);
        writer.Write(Time);
        writer.Write(Height);
        writer.Flush();
        return stream.ToArray();
    }

    internal static BlockHeader ReadFrom(BinaryReader reader) =>
        new(reader.ReadInt32(), Hash256.Read(reader), Hash256.Read(reader), reader.ReadInt64(), reader.ReadInt64());
}

/// <summary>A block and its explicitly ordered transactions.</summary>
public sealed class Block
{
    private readonly ReadOnlyCollection<Transaction> _transactions;

    public Block(BlockHeader header, IEnumerable<Transaction> transactions)
    {
        ArgumentNullException.ThrowIfNull(header);
        ArgumentNullException.ThrowIfNull(transactions);
        Transaction[] transactionArray = transactions.ToArray();
        if (transactionArray.Any(transaction => transaction is null))
        {
            throw new ArgumentException("A block cannot contain a null transaction.", nameof(transactions));
        }

        string expectedRoot = MerkleTree.ComputeRoot(transactionArray.Select(transaction => transaction.TxId));
        if (!string.Equals(header.MerkleRoot, expectedRoot, StringComparison.Ordinal))
        {
            throw new ArgumentException("The header Merkle root does not match the transactions.", nameof(transactions));
        }

        Header = header;
        _transactions = Array.AsReadOnly(transactionArray);
    }

    public BlockHeader Header { get; }

    public string Hash => Header.Hash;

    public IReadOnlyList<Transaction> Transactions => _transactions;

    public IReadOnlyList<string> GetMerkleBranch(string transactionId)
    {
        string normalized = Hash256.Normalize(transactionId, nameof(transactionId));
        int index = _transactions.Select(transaction => transaction.TxId).ToList().IndexOf(normalized);
        return index < 0
            ? throw new ArgumentException("The transaction is not in this block.", nameof(transactionId))
            : MerkleTree.CreateBranch(_transactions.Select(transaction => transaction.TxId), index);
    }

    public byte[] ToCanonicalBytes()
    {
        using MemoryStream stream = new();
        using BinaryWriter writer = new(stream, Encoding.UTF8, leaveOpen: true);
        byte[] header = Header.ToCanonicalBytes();
        writer.Write(header);
        writer.Write(_transactions.Count);
        foreach (Transaction transaction in _transactions)
        {
            Hash256.WriteByteArray(writer, transaction.ToCanonicalBytes());
        }

        writer.Flush();
        return stream.ToArray();
    }

    internal static Block FromCanonicalBytes(byte[] bytes)
    {
        using MemoryStream stream = new(bytes, writable: false);
        using BinaryReader reader = new(stream, Encoding.UTF8, leaveOpen: true);
        BlockHeader header = BlockHeader.ReadFrom(reader);
        int count = reader.ReadInt32();
        if (count is < 0 or > 1_000_000)
        {
            throw new InvalidDataException("The block contains an invalid transaction count.");
        }

        Transaction[] transactions = new Transaction[count];
        for (int index = 0; index < transactions.Length; index++)
        {
            transactions[index] = Transaction.FromCanonicalBytes(Hash256.ReadByteArray(reader));
        }

        if (stream.Position != stream.Length)
        {
            throw new InvalidDataException("The block contains trailing bytes.");
        }

        return new Block(header, transactions);
    }
}
