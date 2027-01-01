// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

namespace ScooterCoinSim;

/// <summary>Bitcoin-style Merkle calculations over transaction ids.</summary>
public static class MerkleTree
{
    public const int MaxBranchLength = 20;

    public static string ComputeRoot(IEnumerable<string> transactionIds)
    {
        ArgumentNullException.ThrowIfNull(transactionIds);
        List<string> level = transactionIds.Select(id => Hash256.Normalize(id, nameof(transactionIds))).ToList();
        if (level.Count == 0)
        {
            return Hash256.Zero;
        }

        while (level.Count > 1)
        {
            level = NextLevel(level);
        }

        return level[0];
    }

    public static IReadOnlyList<string> CreateBranch(IEnumerable<string> transactionIds, int transactionIndex)
    {
        ArgumentNullException.ThrowIfNull(transactionIds);
        List<string> level = transactionIds.Select(id => Hash256.Normalize(id, nameof(transactionIds))).ToList();
        if (transactionIndex < 0 || transactionIndex >= level.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(transactionIndex));
        }

        List<string> branch = [];
        int index = transactionIndex;
        while (level.Count > 1)
        {
            if (level.Count % 2 != 0)
            {
                level.Add(level[^1]);
            }

            int siblingIndex = index % 2 == 0 ? index + 1 : index - 1;
            branch.Add(level[siblingIndex]);
            level = NextLevel(level);
            index /= 2;
        }

        return branch.AsReadOnly();
    }

    public static bool Verify(string transactionId, IEnumerable<string> branch, int transactionIndex, string expectedRoot)
    {
        ArgumentNullException.ThrowIfNull(transactionId);
        ArgumentNullException.ThrowIfNull(branch);
        ArgumentNullException.ThrowIfNull(expectedRoot);
        if (transactionIndex < 0)
        {
            return false;
        }

        string current;
        string root;
        List<string> siblings;
        try
        {
            current = Hash256.Normalize(transactionId, nameof(transactionId));
            root = Hash256.Normalize(expectedRoot, nameof(expectedRoot));
            siblings = branch.Select(hash => Hash256.Normalize(hash, nameof(branch))).ToList();
        }
        catch (ArgumentException)
        {
            return false;
        }

        if (siblings.Count > MaxBranchLength)
        {
            return false;
        }

        if (siblings.Count == 0)
        {
            return transactionIndex == 0 && string.Equals(current, root, StringComparison.Ordinal);
        }

        int index = transactionIndex;
        foreach (string sibling in siblings)
        {
            current = index % 2 == 0
                ? Combine(current, sibling)
                : Combine(sibling, current);
            index /= 2;
        }

        return index == 0 && string.Equals(current, root, StringComparison.Ordinal);
    }

    private static List<string> NextLevel(List<string> level)
    {
        if (level.Count % 2 != 0)
        {
            level.Add(level[^1]);
        }

        List<string> next = new(level.Count / 2);
        for (int index = 0; index < level.Count; index += 2)
        {
            next.Add(Combine(level[index], level[index + 1]));
        }

        return next;
    }

    private static string Combine(string left, string right) =>
        Hash256.DoubleSha256(Hash256.ToBytes(left), Hash256.ToBytes(right));
}
