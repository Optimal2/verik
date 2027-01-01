// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Collections.ObjectModel;
using System.Text;

namespace ScooterCoinSim;

/// <summary>Identifies one transaction output by transaction id and zero-based output index.</summary>
public sealed record OutPoint
{
    public OutPoint(string transactionId, int outputIndex)
    {
        TransactionId = Hash256.Normalize(transactionId, nameof(transactionId));
        if (outputIndex < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(outputIndex));
        }

        OutputIndex = outputIndex;
    }

    public string TransactionId { get; }

    public int OutputIndex { get; }

    public override string ToString() => $"{TransactionId}:{OutputIndex}";
}

/// <summary>A reference to an output that a transaction spends.</summary>
public sealed record TransactionInput(OutPoint OutPoint);

/// <summary>An output using either a synthetic key script or an unspendable OP_RETURN script.</summary>
public sealed record TransactionOutput
{
    public const string SyntheticKeyPrefix = "simkey:";
    public const string DataCarrierScript = "OP_RETURN";

    private readonly byte[] _data;

    private TransactionOutput(long value, string script, byte[] data)
    {
        Value = value;
        Script = script;
        _data = data;
    }

    public long Value { get; }

    public string Script { get; }

    public ReadOnlyMemory<byte> Data => _data;

    public bool IsDataCarrier => string.Equals(Script, DataCarrierScript, StringComparison.Ordinal);

    public static TransactionOutput PayToSyntheticKey(long value, string syntheticKeyId)
    {
        if (value <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(value), "A spendable output must have a positive synthetic value.");
        }

        ValidateSyntheticKeyId(syntheticKeyId);
        return new TransactionOutput(value, syntheticKeyId, []);
    }

    public static TransactionOutput CreateDataCarrier(ReadOnlySpan<byte> data) =>
        new(0, DataCarrierScript, data.ToArray());

    internal static TransactionOutput Deserialize(long value, string script, byte[] data)
    {
        if (string.Equals(script, DataCarrierScript, StringComparison.Ordinal))
        {
            if (value != 0)
            {
                throw new InvalidDataException("A data-carrier output must have zero value.");
            }

            return new TransactionOutput(value, script, data);
        }

        ValidateSyntheticKeyId(script);
        if (value <= 0 || data.Length != 0)
        {
            throw new InvalidDataException("The spendable output is invalid.");
        }

        return new TransactionOutput(value, script, data);
    }

    private static void ValidateSyntheticKeyId(string syntheticKeyId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(syntheticKeyId, nameof(syntheticKeyId));
        if (!syntheticKeyId.StartsWith(SyntheticKeyPrefix, StringComparison.Ordinal) ||
            syntheticKeyId.Length == SyntheticKeyPrefix.Length)
        {
            throw new ArgumentException("A synthetic key id must start with 'simkey:' and have a non-empty suffix.", nameof(syntheticKeyId));
        }

        ReadOnlySpan<char> suffix = syntheticKeyId.AsSpan(SyntheticKeyPrefix.Length);
        foreach (char character in suffix)
        {
            if (!char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_')
            {
                throw new ArgumentException("A synthetic key id may contain only ASCII letters, digits, '-' and '_' after its prefix.", nameof(syntheticKeyId));
            }
        }
    }
}

/// <summary>A deterministic UTXO transaction whose id is double-SHA-256 of its canonical bytes.</summary>
public sealed class Transaction
{
    private readonly ReadOnlyCollection<TransactionInput> _inputs;
    private readonly ReadOnlyCollection<TransactionOutput> _outputs;

    public Transaction(IEnumerable<TransactionInput> inputs, IEnumerable<TransactionOutput> outputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(outputs);

        TransactionInput[] inputArray = inputs.ToArray();
        TransactionOutput[] outputArray = outputs.ToArray();
        if (outputArray.Length == 0)
        {
            throw new ArgumentException("A transaction must have at least one output.", nameof(outputs));
        }

        if (inputArray.Any(input => input is null))
        {
            throw new ArgumentException("A transaction cannot contain a null input.", nameof(inputs));
        }

        if (outputArray.Any(output => output is null))
        {
            throw new ArgumentException("A transaction cannot contain a null output.", nameof(outputs));
        }

        if (inputArray.Select(input => input.OutPoint).Distinct().Count() != inputArray.Length)
        {
            throw new ArgumentException("A transaction cannot spend the same output twice.", nameof(inputs));
        }

        _inputs = Array.AsReadOnly(inputArray);
        _outputs = Array.AsReadOnly(outputArray);
        TxId = Hash256.DoubleSha256(ToCanonicalBytes());
    }

    public string TxId { get; }

    public IReadOnlyList<TransactionInput> Inputs => _inputs;

    public IReadOnlyList<TransactionOutput> Outputs => _outputs;

    public byte[] ToCanonicalBytes()
    {
        using MemoryStream stream = new();
        using BinaryWriter writer = new(stream, Encoding.UTF8, leaveOpen: true);
        WriteTo(writer);
        writer.Flush();
        return stream.ToArray();
    }

    internal static Transaction CreateGenesis()
    {
        return new Transaction(
            [],
            [TransactionOutput.PayToSyntheticKey(1_000_000, "simkey:genesis")]);
    }

    /// <summary>Parses and fully validates the simulator's canonical transaction representation.</summary>
    public static Transaction FromCanonicalBytes(byte[] bytes)
    {
        using MemoryStream stream = new(bytes, writable: false);
        using BinaryReader reader = new(stream, Encoding.UTF8, leaveOpen: true);
        int version = reader.ReadInt32();
        if (version != 1)
        {
            throw new InvalidDataException("Unsupported transaction version.");
        }

        int inputCount = ReadCount(reader);
        TransactionInput[] inputs = new TransactionInput[inputCount];
        for (int index = 0; index < inputs.Length; index++)
        {
            inputs[index] = new TransactionInput(new OutPoint(Hash256.Read(reader), reader.ReadInt32()));
        }

        int outputCount = ReadCount(reader);
        if (outputCount == 0)
        {
            throw new InvalidDataException("A transaction must contain an output.");
        }

        TransactionOutput[] outputs = new TransactionOutput[outputCount];
        for (int index = 0; index < outputs.Length; index++)
        {
            long value = reader.ReadInt64();
            string script = Hash256.ReadString(reader);
            byte[] data = Hash256.ReadByteArray(reader);
            outputs[index] = TransactionOutput.Deserialize(value, script, data);
        }

        if (stream.Position != stream.Length)
        {
            throw new InvalidDataException("The transaction contains trailing bytes.");
        }

        Transaction transaction = new(inputs, outputs);
        if (!string.Equals(transaction.TxId, Hash256.DoubleSha256(bytes), StringComparison.Ordinal))
        {
            throw new InvalidDataException("The transaction encoding is not canonical.");
        }

        return transaction;
    }

    internal void WriteTo(BinaryWriter writer)
    {
        writer.Write(1);
        writer.Write(_inputs.Count);
        foreach (TransactionInput input in _inputs)
        {
            Hash256.Write(writer, input.OutPoint.TransactionId);
            writer.Write(input.OutPoint.OutputIndex);
        }

        writer.Write(_outputs.Count);
        foreach (TransactionOutput output in _outputs)
        {
            writer.Write(output.Value);
            Hash256.WriteString(writer, output.Script);
            Hash256.WriteByteArray(writer, output.Data.Span);
        }
    }

    private static int ReadCount(BinaryReader reader)
    {
        int count = reader.ReadInt32();
        return count is >= 0 and <= 1_000_000
            ? count
            : throw new InvalidDataException("The transaction contains an invalid item count.");
    }
}
