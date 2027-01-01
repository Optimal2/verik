// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Security.Cryptography;
using Vdo.Core;

namespace Vdo.Register.PostgreSql;

/// <summary>Deterministic double-SHA-256 Merkle branches over event hashes in register order.</summary>
public static class PostgreSqlAnchorMerkle
{
    public const int MaxBatchSize = 10_000;

    public static string ComputeRoot(IReadOnlyList<string> eventHashes)
    {
        var level = Leaves(eventHashes);
        while (level.Count > 1)
        {
            level = ParentLevel(level);
        }

        return Base64Url.Encode(level[0]);
    }

    public static IReadOnlyList<string> CreateBranch(IReadOnlyList<string> eventHashes, int eventIndex)
    {
        var level = Leaves(eventHashes);
        if (eventIndex < 0 || eventIndex >= level.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(eventIndex));
        }

        var branch = new List<string>();
        var index = eventIndex;
        while (level.Count > 1)
        {
            var sibling = index % 2 == 0 ? index + 1 : index - 1;
            if (sibling >= level.Count)
            {
                sibling = index;
            }

            branch.Add(Base64Url.Encode(level[sibling]));
            index /= 2;
            level = ParentLevel(level);
        }

        return branch;
    }

    public static bool Verify(string eventHash, IReadOnlyList<string> branch, int eventIndex, int eventCount, string expectedRoot)
    {
        ArgumentNullException.ThrowIfNull(branch);
        if (eventCount < 1 || eventCount > MaxBatchSize || eventIndex < 0 || eventIndex >= eventCount ||
            branch.Count > 32 || eventIndex >= (1 << branch.Count) && branch.Count < 30)
        {
            return false;
        }

        try
        {
            var current = Base64Url.DecodeHash(eventHash);
            _ = Base64Url.DecodeHash(expectedRoot);
            var index = eventIndex;
            foreach (var item in branch)
            {
                var sibling = Base64Url.DecodeHash(item);
                current = index % 2 == 0 ? Join(current, sibling) : Join(sibling, current);
                index /= 2;
            }

            if (index != 0)
            {
                return false;
            }

            return CryptographicOperations.FixedTimeEquals(current, Base64Url.DecodeHash(expectedRoot));
        }
        catch (Exception exception) when (exception is VdoFormatException or ArgumentException or FormatException)
        {
            return false;
        }
    }

    private static List<byte[]> Leaves(IReadOnlyList<string> eventHashes)
    {
        ArgumentNullException.ThrowIfNull(eventHashes);
        if (eventHashes.Count < 1 || eventHashes.Count > MaxBatchSize)
        {
            throw new ArgumentException("A batch must contain between one and 10,000 event hashes.", nameof(eventHashes));
        }

        return eventHashes.Select(item => Base64Url.DecodeHash(item)).ToList();
    }

    private static List<byte[]> ParentLevel(List<byte[]> level)
    {
        var parents = new List<byte[]>((level.Count + 1) / 2);
        for (var index = 0; index < level.Count; index += 2)
        {
            var right = index + 1 < level.Count ? level[index + 1] : level[index];
            parents.Add(Join(level[index], right));
        }

        return parents;
    }

    private static byte[] Join(byte[] left, byte[] right)
    {
        var joined = new byte[left.Length + right.Length];
        left.CopyTo(joined, 0);
        right.CopyTo(joined, left.Length);
        return SHA256.HashData(SHA256.HashData(joined));
    }
}
