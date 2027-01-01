// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Security.Cryptography;

namespace ScooterCoinSim.Tests;

public sealed class MerkleTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(7)]
    public void BranchesVerifyForEveryTransaction(int transactionCount)
    {
        string[] transactionIds = Enumerable.Range(0, transactionCount)
            .Select(index => TestTransactions.SyntheticWithoutInputs(index).TxId)
            .ToArray();
        string root = MerkleTree.ComputeRoot(transactionIds);

        for (int index = 0; index < transactionIds.Length; index++)
        {
            IReadOnlyList<string> branch = MerkleTree.CreateBranch(transactionIds, index);
            Assert.True(MerkleTree.Verify(transactionIds[index], branch, index, root));
            if (transactionCount % 2 == 0 || index != transactionCount - 1)
            {
                Assert.False(MerkleTree.Verify(transactionIds[index], branch, index + 1, root));
            }
        }
    }

    [Fact]
    public void VerificationRejectsAnIndexWithUnconsumedLevels()
    {
        string[] transactionIds = Enumerable.Range(0, 3)
            .Select(index => TestTransactions.SyntheticWithoutInputs(index).TxId)
            .ToArray();
        string root = MerkleTree.ComputeRoot(transactionIds);
        IReadOnlyList<string> branch = MerkleTree.CreateBranch(transactionIds, 1);

        Assert.True(MerkleTree.Verify(transactionIds[1], branch, 1, root));
        Assert.False(MerkleTree.Verify(transactionIds[1], branch, 5, root));
    }

    [Fact]
    public void VerificationRejectsABranchLongerThanTheBlockLimitAllows()
    {
        string transactionId = TestTransactions.SyntheticWithoutInputs(1).TxId;
        string root = transactionId;
        string[] branch = new string[21];
        for (var level = 0; level < branch.Length; level++)
        {
            branch[level] = root;
            root = MerkleTree.ComputeRoot([root, root]);
        }

        Assert.False(MerkleTree.Verify(transactionId, branch, 0, root));
    }

    [Fact]
    public void SingleTransactionHasAnEmptyBranch()
    {
        string transactionId = TestTransactions.SyntheticWithoutInputs(1).TxId;
        string root = MerkleTree.ComputeRoot([transactionId]);

        Assert.Equal(transactionId, root);
        Assert.Empty(MerkleTree.CreateBranch([transactionId], 0));
        Assert.True(MerkleTree.Verify(transactionId, [], 0, root));
        Assert.False(MerkleTree.Verify(transactionId, [], 1, root));
    }

    [Fact]
    public void TamperedBranchAndRootFailStandAloneVerification()
    {
        string[] transactionIds = Enumerable.Range(0, 7)
            .Select(index => TestTransactions.SyntheticWithoutInputs(index).TxId)
            .ToArray();
        string root = MerkleTree.ComputeRoot(transactionIds);
        string[] branch = MerkleTree.CreateBranch(transactionIds, 3).ToArray();
        branch[0] = branch[0][0] == '0' ? '1' + branch[0][1..] : '0' + branch[0][1..];

        Assert.False(MerkleTree.Verify(transactionIds[3], branch, 3, root));
        string tamperedRoot = root[0] == '0' ? '1' + root[1..] : '0' + root[1..];
        Assert.False(MerkleTree.Verify(transactionIds[3], MerkleTree.CreateBranch(transactionIds, 3), 3, tamperedRoot));
    }

    [Fact]
    public void BlockHashIsDoubleSha256AndHeaderBindsAllFields()
    {
        Transaction transaction = TestTransactions.SyntheticWithoutInputs(7);
        BlockHeader header = new(1, new string('0', 64), transaction.TxId, time: 123, height: 4);
        byte[] first = SHA256.HashData(header.ToCanonicalBytes());
        byte[] second = SHA256.HashData(first);
        Block block = new(header, [transaction]);

        Assert.Equal(Convert.ToHexString(second).ToLowerInvariant(), block.Hash);
        Assert.NotEqual(block.Hash, new BlockHeader(1, new string('0', 64), transaction.TxId, 124, 4).Hash);
        Assert.True(MerkleTree.Verify(transaction.TxId, block.GetMerkleBranch(transaction.TxId), 0, header.MerkleRoot));
    }
}
