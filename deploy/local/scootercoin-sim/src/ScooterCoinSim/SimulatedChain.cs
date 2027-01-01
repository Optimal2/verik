// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

namespace ScooterCoinSim;

/// <summary>
/// An in-process, deterministic UTXO chain. The test supplies every block time and every branch.
/// </summary>
public sealed class SimulatedChain
{
    public const string RequiredChainId = "scootercoin-simnet";

    private readonly Dictionary<string, Block> _blocks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Transaction> _transactions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _transactionBlocks = new(StringComparer.Ordinal);
    private readonly SortedDictionary<string, Transaction> _mempool = new(StringComparer.Ordinal);
    private readonly Dictionary<OutPoint, string> _mempoolSpends = [];
    private readonly Dictionary<string, string> _activeTransactionBlocks = new(StringComparer.Ordinal);
    private readonly Dictionary<OutPoint, string> _activeSpends = [];
    private readonly Dictionary<OutPoint, TransactionOutput> _utxo = [];
    private Block _tip;

    public SimulatedChain(string chainId, int dataCarrierSizeLimit = 80)
    {
        if (!string.Equals(chainId, RequiredChainId, StringComparison.Ordinal))
        {
            throw new ArgumentException($"The only accepted chain id is '{RequiredChainId}'.", nameof(chainId));
        }

        if (dataCarrierSizeLimit < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(dataCarrierSizeLimit));
        }

        ChainId = chainId;
        DataCarrierSizeLimit = dataCarrierSizeLimit;

        Transaction genesisTransaction = Transaction.CreateGenesis();
        BlockHeader genesisHeader = new(
            version: 1,
            previousBlockHash: Hash256.Zero,
            merkleRoot: genesisTransaction.TxId,
            time: 0,
            height: 0);
        _tip = new Block(genesisHeader, [genesisTransaction]);
        GenesisHash = _tip.Hash;
        _blocks.Add(_tip.Hash, _tip);
        RegisterTransaction(genesisTransaction, _tip.Hash);
        RebuildActiveState();
    }

    public string ChainId { get; }

    public string GenesisHash { get; }

    public int DataCarrierSizeLimit { get; }

    public Block Tip => _tip;

    public long Height => _tip.Header.Height;

    public int KnownTransactionCount => _transactions.Count;

    /// <summary>Submits a transaction to the active-chain mempool without producing a block.</summary>
    public MempoolSubmissionResult SubmitTransaction(Transaction transaction)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        if (_mempool.ContainsKey(transaction.TxId) || _activeTransactionBlocks.ContainsKey(transaction.TxId))
        {
            return new MempoolSubmissionResult(MempoolSubmissionStatus.AlreadyKnown, null, null);
        }

        try
        {
            ValidateDataOutputs(transaction);
            if (transaction.Inputs.Count == 0)
            {
                return new MempoolSubmissionResult(MempoolSubmissionStatus.Invalid, null, "Only the built-in genesis transaction may omit inputs.");
            }
        }
        catch (InvalidDataException exception)
        {
            return new MempoolSubmissionResult(MempoolSubmissionStatus.Invalid, null, exception.Message);
        }

        foreach (TransactionInput input in transaction.Inputs)
        {
            if (_mempoolSpends.TryGetValue(input.OutPoint, out string? mempoolSpender))
            {
                return new MempoolSubmissionResult(MempoolSubmissionStatus.Conflicting, mempoolSpender, "Another mempool transaction spends the same output.");
            }

            if (_activeSpends.TryGetValue(input.OutPoint, out string? activeSpender))
            {
                return new MempoolSubmissionResult(MempoolSubmissionStatus.Conflicting, activeSpender, "An active-chain transaction already spends the same output.");
            }

            if (!_utxo.ContainsKey(input.OutPoint))
            {
                return new MempoolSubmissionResult(MempoolSubmissionStatus.Invalid, null, "An input does not reference a spendable active-chain UTXO.");
            }
        }

        try
        {
            ChainState state = GetActiveState();
            ApplyTransaction(transaction, state);
        }
        catch (InvalidDataException exception)
        {
            return new MempoolSubmissionResult(MempoolSubmissionStatus.Invalid, null, exception.Message);
        }

        AddToMempool(transaction);
        _transactions.TryAdd(transaction.TxId, transaction);
        return new MempoolSubmissionResult(MempoolSubmissionStatus.Accepted, null, null);
    }

    /// <summary>Produces a block on the current tip containing the currently valid mempool, sorted by txid.</summary>
    public BlockProductionResult ProduceBlock(long time) => ProduceBlockOn(_tip.Hash, time, _mempool.Values);

    /// <summary>
    /// Test hook that produces an explicitly selected block on any known parent. It becomes canonical only
    /// when its height is strictly greater than the current tip height.
    /// </summary>
    public BlockProductionResult ProduceBlockOn(string previousBlockHash, long time, IEnumerable<Transaction> transactions)
    {
        ArgumentNullException.ThrowIfNull(transactions);
        string normalizedParent = Hash256.Normalize(previousBlockHash, nameof(previousBlockHash));
        if (!_blocks.TryGetValue(normalizedParent, out Block? parent))
        {
            throw new ArgumentException("The parent block is unknown.", nameof(previousBlockHash));
        }

        Transaction[] included = transactions.ToArray();
        string merkleRoot = MerkleTree.ComputeRoot(included.Select(transaction => transaction.TxId));
        BlockHeader header = new(1, normalizedParent, merkleRoot, time, parent.Header.Height + 1);
        Block block = new(header, included);
        if (_blocks.ContainsKey(block.Hash))
        {
            throw new InvalidOperationException("The exact block already exists.");
        }

        AddExistingBlock(block);
        string oldTipHash = _tip.Hash;
        bool normalExtension = string.Equals(normalizedParent, oldTipHash, StringComparison.Ordinal);
        ReorganizationReport? reorganization = null;
        bool becameActiveTip = block.Header.Height > _tip.Header.Height;
        if (becameActiveTip)
        {
            if (!normalExtension)
            {
                reorganization = SwitchTip(block);
            }
            else
            {
                _tip = block;
                RebuildActiveState();
            }

            ReconcileMempool();
        }

        return new BlockProductionResult(
            block,
            becameActiveTip,
            Array.AsReadOnly(included.Select(transaction => transaction.TxId).ToArray()),
            reorganization);
    }

    /// <summary>
    /// Orphans a selected number of tip blocks by building a strictly longer empty competing branch.
    /// Disconnected transactions can explicitly be returned to the mempool and remined in a later block.
    /// </summary>
    public ScriptedReorganizationResult ReorganizeTip(
        int blockCount,
        long firstBlockTime,
        bool returnTransactionsToMempool = true,
        bool remineReturnedTransactions = false)
    {
        Block[] active = GetPath(_tip).ToArray();
        if (blockCount < 1 || blockCount >= active.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(blockCount), "At least one tip block must be orphaned and genesis must remain active.");
        }

        if (firstBlockTime < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(firstBlockTime));
        }

        if (remineReturnedTransactions && !returnTransactionsToMempool)
        {
            throw new ArgumentException("Transactions must be returned to the mempool before they can be remined.", nameof(remineReturnedTransactions));
        }

        Block[] disconnectedOldestFirst = active.Skip(active.Length - blockCount).ToArray();
        string parentHash = active[active.Length - blockCount - 1].Hash;
        var competingBlocks = new List<Block>(blockCount + 1);
        ReorganizationReport? reorganization = null;
        for (int index = 0; index <= blockCount; index++)
        {
            BlockProductionResult produced = ProduceBlockOn(parentHash, checked(firstBlockTime + index), []);
            competingBlocks.Add(produced.Block);
            parentHash = produced.Block.Hash;
            if (produced.Reorganization is not null)
            {
                reorganization = produced.Reorganization;
            }
        }

        IReadOnlyList<string> returned = returnTransactionsToMempool
            ? ReturnDisconnectedTransactions(disconnectedOldestFirst)
            : Array.AsReadOnly(Array.Empty<string>());
        Block? reminingBlock = remineReturnedTransactions
            ? ProduceBlock(checked(firstBlockTime + blockCount + 1)).Block
            : null;
        return new ScriptedReorganizationResult(
            reorganization ?? throw new InvalidOperationException("The competing branch did not replace the active tip."),
            Array.AsReadOnly(competingBlocks.ToArray()),
            returned,
            reminingBlock);
    }

    /// <summary>
    /// Test hook that forgets an inactive or mempool transaction without deleting any historical block.
    /// This models a node that can no longer return the transaction to the adapter.
    /// </summary>
    public bool DropTransaction(string transactionId)
    {
        string normalized = Hash256.Normalize(transactionId, nameof(transactionId));
        if (_activeTransactionBlocks.ContainsKey(normalized))
        {
            throw new InvalidOperationException("An active-chain transaction cannot be dropped.");
        }

        if (_mempool.Remove(normalized, out Transaction? pending))
        {
            foreach (TransactionInput input in pending.Inputs)
            {
                _ = _mempoolSpends.Remove(input.OutPoint);
            }
        }

        _ = _transactionBlocks.Remove(normalized);
        return _transactions.Remove(normalized) || pending is not null;
    }

    public int GetConfirmationDepth(string transactionId) => GetTransactionObservation(transactionId).ConfirmationDepth;

    /// <summary>Returns a known transaction from any branch or the mempool, or null when it is unknown.</summary>
    public Transaction? GetTransaction(string transactionId)
    {
        string normalized = Hash256.Normalize(transactionId, nameof(transactionId));
        return _transactions.TryGetValue(normalized, out Transaction? transaction) ? transaction : null;
    }

    public TransactionObservation GetTransactionObservation(string transactionId)
    {
        string normalized = Hash256.Normalize(transactionId, nameof(transactionId));
        if (_activeTransactionBlocks.TryGetValue(normalized, out string? activeBlockHash))
        {
            Block activeBlock = _blocks[activeBlockHash];
            int depth = checked((int)(_tip.Header.Height - activeBlock.Header.Height + 1));
            return new TransactionObservation(TransactionChainStatus.Confirmed, depth, activeBlockHash, activeBlock.Header.Height);
        }

        if (_mempool.ContainsKey(normalized))
        {
            return new TransactionObservation(TransactionChainStatus.Pending, 0, null, null);
        }

        if (_transactionBlocks.TryGetValue(normalized, out List<string>? blockHashes))
        {
            Block? inactiveBlock = blockHashes
                .Select(hash => _blocks[hash])
                .OrderByDescending(block => block.Header.Height)
                .ThenBy(block => block.Hash, StringComparer.Ordinal)
                .First();
            return new TransactionObservation(TransactionChainStatus.Reorged, 0, inactiveBlock.Hash, inactiveBlock.Header.Height);
        }

        return new TransactionObservation(TransactionChainStatus.Unknown, 0, null, null);
    }

    public IReadOnlyList<UnspentOutput> GetUnspentOutputs() => SnapshotUnspent(_utxo);

    public IReadOnlyList<Transaction> GetMempoolTransactions() => Array.AsReadOnly(_mempool.Values.ToArray());

    public IReadOnlyList<string> GetKnownTransactionIds() =>
        Array.AsReadOnly(_transactions.Keys.OrderBy(id => id, StringComparer.Ordinal).ToArray());

    public IReadOnlyList<Block> GetActiveBlocks() => Array.AsReadOnly(GetPath(_tip).ToArray());

    public Block? GetBlock(string blockHash)
    {
        string normalized = Hash256.Normalize(blockHash, nameof(blockHash));
        return _blocks.TryGetValue(normalized, out Block? block) ? block : null;
    }

    /// <summary>Serializes every branch, the active tip and the mempool into a canonical, versioned byte form.</summary>
    public byte[] CreateSnapshot()
    {
        using MemoryStream stream = new();
        using BinaryWriter writer = new(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        writer.Write(System.Text.Encoding.ASCII.GetBytes("SCSIM01"));
        writer.Write(DataCarrierSizeLimit);
        Hash256.WriteString(writer, ChainId);

        Block[] blocks = _blocks.Values
            .OrderBy(block => block.Header.Height)
            .ThenBy(block => block.Hash, StringComparer.Ordinal)
            .ToArray();
        writer.Write(blocks.Length);
        foreach (Block block in blocks)
        {
            Hash256.WriteByteArray(writer, block.ToCanonicalBytes());
        }

        Hash256.WriteString(writer, _tip.Hash);
        writer.Write(_mempool.Count);
        foreach (Transaction transaction in _mempool.Values)
        {
            Hash256.WriteByteArray(writer, transaction.ToCanonicalBytes());
        }

        writer.Flush();
        return stream.ToArray();
    }

    /// <summary>Restores and fully revalidates a snapshot. No block or transaction is produced implicitly.</summary>
    public static SimulatedChain Restore(byte[] snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        using MemoryStream stream = new(snapshot, writable: false);
        using BinaryReader reader = new(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        byte[] magic = reader.ReadBytes(7);
        if (magic.Length != 7 || !magic.AsSpan().SequenceEqual("SCSIM01"u8))
        {
            throw new InvalidDataException("The snapshot has an invalid format marker.");
        }

        int dataCarrierSizeLimit = reader.ReadInt32();
        string chainId = Hash256.ReadString(reader);
        int blockCount = ReadSnapshotCount(reader);
        if (blockCount == 0)
        {
            throw new InvalidDataException("The snapshot has no genesis block.");
        }

        List<Block> blocks = new(blockCount);
        for (int index = 0; index < blockCount; index++)
        {
            blocks.Add(Block.FromCanonicalBytes(Hash256.ReadByteArray(reader)));
        }

        string tipHash = Hash256.ReadString(reader);
        int mempoolCount = ReadSnapshotCount(reader);
        List<Transaction> mempool = new(mempoolCount);
        for (int index = 0; index < mempoolCount; index++)
        {
            mempool.Add(Transaction.FromCanonicalBytes(Hash256.ReadByteArray(reader)));
        }

        if (stream.Position != stream.Length)
        {
            throw new InvalidDataException("The snapshot contains trailing bytes.");
        }

        SimulatedChain chain = new(chainId, dataCarrierSizeLimit);
        bool sawGenesis = false;
        foreach (Block block in blocks.OrderBy(block => block.Header.Height).ThenBy(block => block.Hash, StringComparer.Ordinal))
        {
            if (block.Header.Height == 0)
            {
                if (sawGenesis || !string.Equals(block.Hash, chain._tip.Hash, StringComparison.Ordinal))
                {
                    throw new InvalidDataException("The snapshot genesis is missing, duplicated or does not match the chain id.");
                }

                sawGenesis = true;
                continue;
            }

            chain.AddExistingBlock(block);
        }

        if (!sawGenesis || !chain._blocks.TryGetValue(tipHash, out Block? restoredTip))
        {
            throw new InvalidDataException("The snapshot tip is unknown or its genesis is missing.");
        }

        if (chain._blocks.Values.Any(block => block.Header.Height > restoredTip.Header.Height))
        {
            throw new InvalidDataException("The snapshot tip is not on a longest branch.");
        }

        chain._tip = restoredTip;
        chain.RebuildActiveState();
        ChainState mempoolState = chain.GetActiveState();
        foreach (Transaction transaction in mempool.OrderBy(transaction => transaction.TxId, StringComparer.Ordinal))
        {
            if (chain._activeTransactionBlocks.ContainsKey(transaction.TxId))
            {
                throw new InvalidDataException("A confirmed transaction cannot also be in the mempool.");
            }

            chain.ValidateDataOutputs(transaction);
            chain.ApplyTransaction(transaction, mempoolState);
            chain.AddToMempool(transaction);
            chain._transactions.TryAdd(transaction.TxId, transaction);
        }

        if (!snapshot.AsSpan().SequenceEqual(chain.CreateSnapshot()))
        {
            throw new InvalidDataException("The snapshot is valid only in its canonical ordering and encoding.");
        }

        return chain;
    }

    private static int ReadSnapshotCount(BinaryReader reader)
    {
        int count = reader.ReadInt32();
        return count is >= 0 and <= 1_000_000
            ? count
            : throw new InvalidDataException("The snapshot contains an invalid item count.");
    }

    private void AddExistingBlock(Block block)
    {
        if (!_blocks.TryGetValue(block.Header.PreviousBlockHash, out Block? parent))
        {
            throw new InvalidDataException("The block parent is unknown.");
        }

        if (block.Header.Height != parent.Header.Height + 1)
        {
            throw new InvalidDataException("The block height does not follow its parent.");
        }

        ChainState state = BuildState(parent);
        foreach (Transaction transaction in block.Transactions)
        {
            ValidateDataOutputs(transaction);
            ApplyTransaction(transaction, state);
        }

        if (!_blocks.TryAdd(block.Hash, block))
        {
            throw new InvalidDataException("The block is duplicated.");
        }

        foreach (Transaction transaction in block.Transactions)
        {
            RegisterTransaction(transaction, block.Hash);
        }
    }

    private ReorganizationReport SwitchTip(Block newTip)
    {
        List<Block> oldPath = GetPath(_tip);
        List<Block> newPath = GetPath(newTip);
        int commonLength = 0;
        while (commonLength < oldPath.Count && commonLength < newPath.Count &&
               string.Equals(oldPath[commonLength].Hash, newPath[commonLength].Hash, StringComparison.Ordinal))
        {
            commonLength++;
        }

        if (commonLength == 0)
        {
            throw new InvalidOperationException("The branches do not share a genesis block.");
        }

        Block[] disconnected = oldPath.Skip(commonLength).Reverse().ToArray();
        Block[] connected = newPath.Skip(commonLength).ToArray();
        string previousTipHash = _tip.Hash;
        _tip = newTip;
        RebuildActiveState();

        return new ReorganizationReport(
            previousTipHash,
            newTip.Hash,
            oldPath[commonLength - 1].Hash,
            Array.AsReadOnly(disconnected.Select(block => block.Hash).ToArray()),
            Array.AsReadOnly(connected.Select(block => block.Hash).ToArray()),
            Array.AsReadOnly(disconnected.SelectMany(block => block.Transactions).Select(transaction => transaction.TxId).Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToArray()),
            Array.AsReadOnly(connected.SelectMany(block => block.Transactions).Select(transaction => transaction.TxId).Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToArray()),
            SnapshotUnspent(_utxo));
    }

    private void RebuildActiveState()
    {
        _activeTransactionBlocks.Clear();
        _activeSpends.Clear();
        _utxo.Clear();
        foreach (Block block in GetPath(_tip))
        {
            foreach (Transaction transaction in block.Transactions)
            {
                foreach (TransactionInput input in transaction.Inputs)
                {
                    if (!_utxo.Remove(input.OutPoint))
                    {
                        throw new InvalidOperationException("The active chain contains an invalid spend.");
                    }

                    _activeSpends.Add(input.OutPoint, transaction.TxId);
                }

                if (!_activeTransactionBlocks.TryAdd(transaction.TxId, block.Hash))
                {
                    throw new InvalidOperationException("The active chain contains a duplicated transaction.");
                }

                AddSpendableOutputs(transaction, _utxo);
            }
        }
    }

    private IReadOnlyList<string> ReturnDisconnectedTransactions(IEnumerable<Block> disconnectedOldestFirst)
    {
        var returned = new List<string>();
        ChainState state = GetActiveState();
        foreach (Transaction transaction in disconnectedOldestFirst.SelectMany(block => block.Transactions))
        {
            if (_activeTransactionBlocks.ContainsKey(transaction.TxId) || _mempool.ContainsKey(transaction.TxId))
            {
                continue;
            }

            try
            {
                ApplyTransaction(transaction, state);
                AddToMempool(transaction);
                returned.Add(transaction.TxId);
            }
            catch (InvalidDataException)
            {
                // A transaction invalidated by the competing branch is deliberately not retained.
            }
        }

        return Array.AsReadOnly(returned.ToArray());
    }

    private void ReconcileMempool()
    {
        Transaction[] candidates = _mempool.Values.ToArray();
        _mempool.Clear();
        _mempoolSpends.Clear();
        ChainState state = GetActiveState();
        foreach (Transaction transaction in candidates)
        {
            if (_activeTransactionBlocks.ContainsKey(transaction.TxId))
            {
                continue;
            }

            try
            {
                ApplyTransaction(transaction, state);
                AddToMempool(transaction);
            }
            catch (InvalidDataException)
            {
                // A transaction invalidated by the new active branch is deliberately not retained.
            }
        }
    }

    private ChainState GetActiveState()
    {
        ChainState state = new();
        foreach (KeyValuePair<OutPoint, TransactionOutput> entry in _utxo)
        {
            state.Unspent.Add(entry.Key, entry.Value);
        }

        foreach (string transactionId in _activeTransactionBlocks.Keys)
        {
            state.TransactionIds.Add(transactionId);
        }

        return state;
    }

    private ChainState BuildState(Block block)
    {
        ChainState state = new();
        foreach (Block pathBlock in GetPath(block))
        {
            foreach (Transaction transaction in pathBlock.Transactions)
            {
                if (transaction.Inputs.Count == 0)
                {
                    AddSpendableOutputs(transaction, state.Unspent);
                    state.TransactionIds.Add(transaction.TxId);
                }
                else
                {
                    ApplyTransaction(transaction, state);
                }
            }
        }

        return state;
    }

    private void ApplyTransaction(Transaction transaction, ChainState state)
    {
        if (transaction.Inputs.Count == 0)
        {
            throw new InvalidDataException("A non-genesis transaction must spend an input.");
        }

        if (!state.TransactionIds.Add(transaction.TxId))
        {
            throw new InvalidDataException("The transaction is already present in this branch.");
        }

        long inputValue = 0;
        foreach (TransactionInput input in transaction.Inputs)
        {
            if (!state.Unspent.TryGetValue(input.OutPoint, out TransactionOutput? spentOutput))
            {
                throw new InvalidDataException("The transaction references an unavailable or already spent output.");
            }

            inputValue = checked(inputValue + spentOutput.Value);
        }

        long outputValue = 0;
        foreach (TransactionOutput output in transaction.Outputs)
        {
            outputValue = checked(outputValue + output.Value);
        }

        if (inputValue != outputValue)
        {
            throw new InvalidDataException("Input and output values must balance exactly; the simulator has no fee field.");
        }

        foreach (TransactionInput input in transaction.Inputs)
        {
            _ = state.Unspent.Remove(input.OutPoint);
        }

        AddSpendableOutputs(transaction, state.Unspent);
    }

    private void ValidateDataOutputs(Transaction transaction)
    {
        if (transaction.Outputs.Count(output => output.IsDataCarrier) > 1)
        {
            throw new InvalidDataException("A transaction may contain at most one data-carrier output.");
        }

        if (transaction.Outputs.Any(output => output.IsDataCarrier && output.Data.Length > DataCarrierSizeLimit))
        {
            throw new InvalidDataException($"A data-carrier output exceeds the configured {DataCarrierSizeLimit}-byte limit.");
        }
    }

    private void AddToMempool(Transaction transaction)
    {
        _mempool.Add(transaction.TxId, transaction);
        foreach (TransactionInput input in transaction.Inputs)
        {
            _mempoolSpends.Add(input.OutPoint, transaction.TxId);
        }
    }

    private void RegisterTransaction(Transaction transaction, string blockHash)
    {
        _transactions.TryAdd(transaction.TxId, transaction);
        if (!_transactionBlocks.TryGetValue(transaction.TxId, out List<string>? blockHashes))
        {
            blockHashes = [];
            _transactionBlocks.Add(transaction.TxId, blockHashes);
        }

        blockHashes.Add(blockHash);
    }

    private List<Block> GetPath(Block block)
    {
        List<Block> reversed = [];
        HashSet<string> visited = new(StringComparer.Ordinal);
        Block? current = block;
        while (current is not null)
        {
            if (!visited.Add(current.Hash))
            {
                throw new InvalidOperationException("The block graph contains a cycle.");
            }

            reversed.Add(current);
            if (current.Header.Height == 0)
            {
                break;
            }

            if (!_blocks.TryGetValue(current.Header.PreviousBlockHash, out current))
            {
                throw new InvalidOperationException("The block path has an unknown parent.");
            }
        }

        if (reversed[^1].Header.Height != 0)
        {
            throw new InvalidOperationException("The block path does not reach genesis.");
        }

        reversed.Reverse();
        return reversed;
    }

    private static void AddSpendableOutputs(Transaction transaction, Dictionary<OutPoint, TransactionOutput> unspent)
    {
        for (int index = 0; index < transaction.Outputs.Count; index++)
        {
            TransactionOutput output = transaction.Outputs[index];
            if (!output.IsDataCarrier)
            {
                if (!unspent.TryAdd(new OutPoint(transaction.TxId, index), output))
                {
                    throw new InvalidDataException("The transaction output already exists in this branch.");
                }
            }
        }
    }

    private static IReadOnlyList<UnspentOutput> SnapshotUnspent(Dictionary<OutPoint, TransactionOutput> unspent) =>
        Array.AsReadOnly(unspent
            .Select(entry => new UnspentOutput(entry.Key, entry.Value))
            .OrderBy(entry => entry.OutPoint.TransactionId, StringComparer.Ordinal)
            .ThenBy(entry => entry.OutPoint.OutputIndex)
            .ToArray());

    private sealed class ChainState
    {
        internal Dictionary<OutPoint, TransactionOutput> Unspent { get; } = [];

        internal HashSet<string> TransactionIds { get; } = new(StringComparer.Ordinal);
    }
}
