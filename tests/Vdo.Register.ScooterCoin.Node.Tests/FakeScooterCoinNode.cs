// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Net;
using System.Text;
using System.Text.Json;
using ScooterCoinSim;

namespace Vdo.Register.ScooterCoin.Node.Tests;

internal sealed class FakeScooterCoinNode : HttpMessageHandler
{
    private readonly Dictionary<string, PendingAnchor> _pendingAnchors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]> _rawHeaders = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _nodeToSimulatorHashes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _wireToSimulatorTransactions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _simulatorToWireTransactions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]> _wireTransactions = new(StringComparer.Ordinal);
    private readonly List<string> _calls = [];
    private long _nextBlockTime = 100;

    internal FakeScooterCoinNode(bool produceBlockOnSend = true)
    {
        Chain = new SimulatedChain(ScooterCoinChainOptions.SimnetChainId);
        ProduceBlockOnSend = produceBlockOnSend;
    }

    internal SimulatedChain Chain { get; }

    internal string GenesisHash => NodeHash(Chain.GetBlock(Chain.GenesisHash)!);

    internal string TipHash => NodeHash(Chain.Tip);

    internal string ChainName { get; set; } = "regtest";

    internal string? ReportedGenesisHash { get; set; }

    internal bool ProduceBlockOnSend { get; set; }

    internal bool UseWireTransactions { get; set; }

    internal bool TimeoutNextSend { get; set; }

    internal bool Unavailable { get; set; }

    internal bool WalletLocked { get; set; }

    internal decimal? FeeOverride { get; set; }

    internal int? ConfirmationsOverride { get; set; }

    internal decimal? DataOutputValueOverride { get; set; }

    internal Dictionary<string, int> RpcErrors { get; } = new(StringComparer.Ordinal);

    internal int MaxBlocksPerGenerateCall { get; set; } = int.MaxValue;

    internal Dictionary<string, int> TransportFailures { get; } = new(StringComparer.Ordinal);

    internal Dictionary<string, int> Http503Failures { get; } = new(StringComparer.Ordinal);

    internal Dictionary<int, string> BlockHashOverrides { get; } = new();

    internal IReadOnlyList<string> Calls
    {
        get
        {
            lock (_calls)
            {
                return _calls.ToArray();
            }
        }
    }

    internal List<string> Logs { get; } = [];

    internal ChainOutPoint GenesisOutPoint()
    {
        OutPoint outPoint = Assert.Single(Chain.GetUnspentOutputs()).OutPoint;
        return new ChainOutPoint(outPoint.TransactionId, outPoint.OutputIndex);
    }

    internal Block ProduceBlock()
    {
        BlockProductionResult produced = Chain.ProduceBlock(_nextBlockTime++);
        return produced.Block;
    }

    internal string ProduceBlockOn(string previousNodeHash, long time)
    {
        Block parent = SimulatorBlock(previousNodeHash);
        BlockProductionResult produced = Chain.ProduceBlockOn(parent.Hash, time, []);
        return NodeHash(produced.Block);
    }

    /// <summary>Replaces tip blocks; with <paramref name="returnTransactionsToMempool"/> false the node only
    /// remembers the displaced transactions from the abandoned blocks, as a txindex node with an expired mempool.</summary>
    internal void ReorganizeTip(int blockCount, bool returnTransactionsToMempool)
    {
        _ = Chain.ReorganizeTip(blockCount, _nextBlockTime, returnTransactionsToMempool);
        _nextBlockTime += blockCount + 1L;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        HandleRequest(request, cancellationToken);

    internal async Task<HttpResponseMessage> HandleRequest(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string body = await request.Content!.ReadAsStringAsync(cancellationToken);
        using JsonDocument document = JsonDocument.Parse(body);
        JsonElement root = document.RootElement;
        string method = root.GetProperty("method").GetString()!;
        JsonElement[] parameters = root.GetProperty("params").EnumerateArray().Select(item => item.Clone()).ToArray();
        lock (_calls)
        {
            _calls.Add(method);
            Logs.Add(method);
        }

        if (Unavailable)
        {
            throw new HttpRequestException("Synthetic unavailable node.");
        }

        if (TransportFailures.TryGetValue(method, out int failures) && failures > 0)
        {
            TransportFailures[method] = failures - 1;
            throw new HttpRequestException("Synthetic read failure.");
        }

        if (Http503Failures.TryGetValue(method, out int httpFailures) && httpFailures > 0)
        {
            Http503Failures[method] = httpFailures - 1;
            return Response(HttpStatusCode.ServiceUnavailable, new Dictionary<string, object?>());
        }

        if (TimeoutNextSend && method == "sendrawtransaction")
        {
            TimeoutNextSend = false;
            _ = Handle(method, parameters);
            throw new HttpRequestException("Synthetic transport timeout.");
        }

        try
        {
            object? result = RpcErrors.TryGetValue(method, out int errorCode)
                ? throw new FakeRpcError(errorCode)
                : Handle(method, parameters, request.RequestUri);
            return Response(HttpStatusCode.OK, new Dictionary<string, object?>
            {
                ["result"] = result,
                ["error"] = null,
                ["id"] = root.GetProperty("id").Clone(),
            });
        }
        catch (FakeRpcError error)
        {
            // Like the real 0.18.1 node: a JSON-RPC error carries HTTP 400, 404 or 500, never 200.
            HttpStatusCode errorStatus = error.Code switch
            {
                -32600 => HttpStatusCode.BadRequest,
                -32601 => HttpStatusCode.NotFound,
                _ => HttpStatusCode.InternalServerError,
            };
            return Response(errorStatus, new Dictionary<string, object?>
            {
                ["result"] = null,
                ["error"] = new Dictionary<string, object?>
                {
                    ["code"] = error.Code,
                    ["message"] = "Synthetic node error.",
                },
                ["id"] = root.GetProperty("id").Clone(),
            });
        }
    }

    private object? Handle(string method, JsonElement[] parameters, Uri? requestUri = null) => method switch
    {
        "getblockchaininfo" => new Dictionary<string, object?> { ["chain"] = ChainName },
        "getnetworkinfo" => new Dictionary<string, object?>
        {
            ["version"] = 200100,
            ["subversion"] = "/ScooterCoinSim:0.20.1/",
        },
        "getwalletinfo" => GetWalletInfo(requestUri!),
        "listunspent" => ListUnspent(),
        "getblockhash" => GetBlockHash(parameters),
        "getblockcount" => Chain.Height,
        "getbestblockhash" => NodeHash(Chain.Tip),
        "getblockheader" => GetBlockHeader(parameters),
        "createrawtransaction" => CreateRawTransaction(parameters),
        "fundrawtransaction" => FundRawTransaction(parameters),
        "signrawtransactionwithwallet" => SignRawTransaction(parameters),
        "decoderawtransaction" => DecodeRawTransaction(parameters),
        "sendrawtransaction" => SendRawTransaction(parameters),
        "getrawtransaction" => GetRawTransaction(parameters),
        "gettxout" => GetTxOut(parameters),
        "gettxoutproof" => GetTxOutProof(parameters),
        "verifytxoutproof" => VerifyTxOutProof(parameters),
        "getnewaddress" => "simkey:regtest-mining",
        "generatetoaddress" => GenerateToAddress(parameters),
        "invalidateblock" => InvalidateBlock(parameters),
        _ => throw new FakeRpcError(-32601),
    };

    private Dictionary<string, object?> GetWalletInfo(Uri requestUri)
    {
        if (WalletLocked)
        {
            throw new FakeRpcError(-13);
        }

        string walletName = Uri.UnescapeDataString(requestUri.Segments[^1].TrimEnd('/'));
        return new Dictionary<string, object?> { ["walletname"] = walletName };
    }

    private Dictionary<string, object?>[] ListUnspent() => Chain.GetUnspentOutputs()
        .Select(output => new Dictionary<string, object?>
        {
            ["txid"] = NodeTransactionId(output.OutPoint.TransactionId),
            ["vout"] = output.OutPoint.OutputIndex,
            ["value"] = ToCoin(output.Output.Value),
        }).ToArray();

    private string GetBlockHash(JsonElement[] parameters)
    {
        int height = parameters[0].GetInt32();
        if (height == 0 && ReportedGenesisHash is not null)
        {
            return ReportedGenesisHash;
        }

        if (BlockHashOverrides.TryGetValue(height, out string? overrideHash))
        {
            return overrideHash;
        }

        Block? block = Chain.GetActiveBlocks().SingleOrDefault(item => item.Header.Height == height);
        return block is null ? throw new FakeRpcError(-8) : NodeHash(block);
    }

    private object GetBlockHeader(JsonElement[] parameters)
    {
        string hash = parameters[0].GetString()!;
        Block block = SimulatorBlock(hash);
        bool verbose = parameters.Length < 2 || parameters[1].GetBoolean();
        if (!verbose)
        {
            return Convert.ToHexString(RawHeader(block)).ToLowerInvariant();
        }

        return new Dictionary<string, object?>
        {
            ["hash"] = NodeHash(block),
            ["version"] = block.Header.Version,
            ["previousblockhash"] = PreviousNodeHash(block),
            ["merkleroot"] = FakeBitcoinProofs.DisplayRoot(block.Transactions.Select(item => NodeTransactionId(item.TxId)).ToArray()),
            ["time"] = block.Header.Time,
            ["height"] = block.Header.Height,
            ["confirmations"] = Chain.GetActiveBlocks().Any(item => item.Hash == block.Hash)
                ? Chain.Height - block.Header.Height + 1
                : -1,
        };
    }

    private string CreateRawTransaction(JsonElement[] parameters)
    {
        JsonElement input = Assert.Single(parameters[0].EnumerateArray());
        var outPoint = new OutPoint(input.GetProperty("txid").GetString()!, input.GetProperty("vout").GetInt32());
        JsonElement output = Assert.Single(parameters[1].EnumerateArray());
        byte[] payload = Convert.FromHexString(output.GetProperty("data").GetString()!);
        string marker = Guid.NewGuid().ToString("N");
        _pendingAnchors[marker] = new PendingAnchor(outPoint, payload);
        return marker;
    }

    private Dictionary<string, object?> FundRawTransaction(JsonElement[] parameters)
    {
        string marker = parameters[0].GetString()!;
        PendingAnchor pending = _pendingAnchors.Remove(marker, out PendingAnchor? removed)
            ? removed
            : throw new FakeRpcError(-8);
        OutPoint simulatorOutPoint = SimulatorOutPoint(pending.OutPoint);
        UnspentOutput funding = Chain.GetUnspentOutputs().SingleOrDefault(item => item.OutPoint == simulatorOutPoint)
            ?? throw new FakeRpcError(-6);
        string raw;
        if (UseWireTransactions)
        {
            raw = Convert.ToHexString(FakeWireTransaction.Create(
                pending.OutPoint, funding.Output.Value, pending.Payload).Raw).ToLowerInvariant();
        }
        else
        {
            Transaction transaction = new(
                [new TransactionInput(pending.OutPoint)],
                [
                    TransactionOutput.PayToSyntheticKey(funding.Output.Value, "simkey:vdo-register-funding"),
                    TransactionOutput.CreateDataCarrier(pending.Payload),
                ]);
            raw = Convert.ToHexString(transaction.ToCanonicalBytes()).ToLowerInvariant();
        }

        return new Dictionary<string, object?>
        {
            ["hex"] = raw,
            ["fee"] = FeeOverride ?? 0m,
        };
    }

    private Dictionary<string, object?> SignRawTransaction(JsonElement[] parameters)
    {
        byte[] raw = Convert.FromHexString(parameters[0].GetString()!);
        if (UseWireTransactions)
        {
            _ = FakeWireTransaction.Parse(raw);
        }
        else
        {
            _ = Transaction.FromCanonicalBytes(raw);
        }

        return new Dictionary<string, object?>
        {
            ["hex"] = parameters[0].GetString(),
            ["complete"] = true,
        };
    }

    private Dictionary<string, object?> DecodeRawTransaction(JsonElement[] parameters)
    {
        byte[] raw = Convert.FromHexString(parameters[0].GetString()!);
        if (UseWireTransactions)
        {
            FakeWireTransaction wire = FakeWireTransaction.Parse(raw);
            return new Dictionary<string, object?>
            {
                ["txid"] = wire.TransactionId,
                ["vout"] = wire.Outputs.Select((output, index) => new Dictionary<string, object?>
                {
                    ["n"] = index,
                    ["value"] = ToCoin(output.Value),
                    ["scriptPubKey"] = WireScript(output),
                }).ToArray(),
            };
        }

        Transaction transaction = Transaction.FromCanonicalBytes(raw);
        return Decoded(transaction, DataOutputValueOverride);
    }

    private string SendRawTransaction(JsonElement[] parameters)
    {
        byte[] raw = Convert.FromHexString(parameters[0].GetString()!);
        FakeWireTransaction? wire = UseWireTransactions ? FakeWireTransaction.Parse(raw) : null;
        Transaction transaction = wire?.ToSimulator(SimulatorOutPoint) ?? Transaction.FromCanonicalBytes(raw);
        MempoolSubmissionResult submission = Chain.SubmitTransaction(transaction);
        if (submission.Status == MempoolSubmissionStatus.AlreadyKnown)
        {
            throw new FakeRpcError(-27);
        }

        if (submission.Status == MempoolSubmissionStatus.Conflicting)
        {
            throw new FakeRpcError(-26);
        }

        if (submission.Status == MempoolSubmissionStatus.Invalid)
        {
            throw new FakeRpcError(-8);
        }

        if (wire is not null)
        {
            _wireToSimulatorTransactions[wire.TransactionId] = transaction.TxId;
            _simulatorToWireTransactions[transaction.TxId] = wire.TransactionId;
            _wireTransactions[wire.TransactionId] = raw;
        }

        if (ProduceBlockOnSend)
        {
            _ = ProduceBlock();
        }

        return wire?.TransactionId ?? transaction.TxId;
    }

    private Dictionary<string, object?> GetRawTransaction(JsonElement[] parameters)
    {
        string requestedId = parameters[0].GetString()!;
        string transactionId = SimulatorTransactionId(requestedId);
        Transaction transaction = Chain.GetTransaction(transactionId) ?? throw new FakeRpcError(-5);
        TransactionObservation observation = Chain.GetTransactionObservation(transactionId);
        string nodeTransactionId = NodeTransactionId(transaction.TxId);
        byte[] raw = UseWireTransactions
            ? _wireTransactions[nodeTransactionId]
            : transaction.ToCanonicalBytes();
        var result = new Dictionary<string, object?>
        {
            ["txid"] = nodeTransactionId,
            ["hex"] = Convert.ToHexString(raw).ToLowerInvariant(),
            ["confirmations"] = ConfirmationsOverride ?? observation.ConfirmationDepth,
        };
        if (observation.BlockHash is not null)
        {
            result["blockhash"] = NodeHash(Chain.GetBlock(observation.BlockHash)!);
        }

        return result;
    }

    private Dictionary<string, object?>? GetTxOut(JsonElement[] parameters)
    {
        var outPoint = SimulatorOutPoint(new OutPoint(parameters[0].GetString()!, parameters[1].GetInt32()));
        UnspentOutput? output = Chain.GetUnspentOutputs().SingleOrDefault(item => item.OutPoint == outPoint);
        if (output is null)
        {
            return null;
        }

        return new Dictionary<string, object?>
        {
            ["value"] = ToCoin(output.Output.Value),
            ["scriptPubKey"] = Script(output.Output),
        };
    }

    private string GetTxOutProof(JsonElement[] parameters)
    {
        string transactionId = SimulatorTransactionId(parameters[0].EnumerateArray().Single().GetString()!);
        string blockHash = parameters[1].GetString()!;
        Block block = SimulatorBlock(blockHash);
        return Convert.ToHexString(FakeBitcoinProofs.Create(
            block, PreviousNodeHash(block), transactionId, UseWireTransactions ? NodeTransactionId : null)).ToLowerInvariant();
    }

    private static string[] VerifyTxOutProof(JsonElement[] parameters)
    {
        string transactionId = FakeBitcoinProofs.GetTransactionId(Convert.FromHexString(parameters[0].GetString()!));
        return new[] { transactionId };
    }

    private string[] GenerateToAddress(JsonElement[] parameters)
    {
        // A real node returns fewer hashes when it spends its hash attempts before the requested count.
        int count = Math.Min(parameters[0].GetInt32(), MaxBlocksPerGenerateCall);
        var hashes = new List<string>(count);
        for (var index = 0; index < count; index++)
        {
            hashes.Add(NodeHash(ProduceBlock()));
        }

        return hashes.ToArray();
    }

    private object? InvalidateBlock(JsonElement[] parameters)
    {
        Block block = SimulatorBlock(parameters[0].GetString()!);
        int blockCount = checked((int)(Chain.Height - block.Header.Height + 1));
        _ = Chain.ReorganizeTip(blockCount, _nextBlockTime, returnTransactionsToMempool: true);
        _nextBlockTime += blockCount + 1L;
        return null;
    }

    private Block SimulatorBlock(string nodeHash) =>
        _nodeToSimulatorHashes.TryGetValue(nodeHash, out string? simulatorHash) &&
        Chain.GetBlock(simulatorHash) is Block block
            ? block
            : throw new FakeRpcError(-5);

    private string NodeHash(Block block) => FakeBitcoinProofs.NodeHash(RawHeader(block));

    private string PreviousNodeHash(Block block) => block.Header.Height == 0
        ? new string('0', 64)
        : NodeHash(Chain.GetBlock(block.Header.PreviousBlockHash)!);

    private byte[] RawHeader(Block block)
    {
        if (_rawHeaders.TryGetValue(block.Hash, out byte[]? cached))
        {
            return cached;
        }

        byte[] raw = FakeBitcoinProofs.CreateHeader(
            block, PreviousNodeHash(block), UseWireTransactions ? NodeTransactionId : null);
        _rawHeaders[block.Hash] = raw;
        _nodeToSimulatorHashes[FakeBitcoinProofs.NodeHash(raw)] = block.Hash;
        return raw;
    }

    private string SimulatorTransactionId(string transactionId) =>
        UseWireTransactions && _wireToSimulatorTransactions.TryGetValue(transactionId, out string? simulatorId)
            ? simulatorId
            : transactionId;

    private OutPoint SimulatorOutPoint(OutPoint value) =>
        new(SimulatorTransactionId(value.TransactionId), value.OutputIndex);

    private string NodeTransactionId(string transactionId) =>
        UseWireTransactions && _simulatorToWireTransactions.TryGetValue(transactionId, out string? wireId)
            ? wireId
            : transactionId;

    private static Dictionary<string, object?> WireScript(FakeWireOutput output) => new()
    {
        ["hex"] = Convert.ToHexString(output.Script).ToLowerInvariant(),
        ["asm"] = output.Script.Length > 0 && output.Script[0] == 0x6a ? "OP_RETURN" : string.Empty,
        ["type"] = output.Script.Length > 0 && output.Script[0] == 0x6a ? "nulldata" : "nonstandard",
    };

    private static Dictionary<string, object?> Decoded(Transaction transaction, decimal? dataOutputValueOverride = null) => new()
    {
        ["txid"] = transaction.TxId,
        ["vout"] = transaction.Outputs.Select((output, index) => new Dictionary<string, object?>
        {
            ["n"] = index,
            ["value"] = output.IsDataCarrier && dataOutputValueOverride.HasValue
                ? dataOutputValueOverride.Value
                : ToCoin(output.Value),
            ["scriptPubKey"] = Script(output),
        }).ToArray(),
    };

    private static Dictionary<string, object?> Script(TransactionOutput output)
    {
        if (!output.IsDataCarrier)
        {
            return new Dictionary<string, object?>
            {
                ["hex"] = Convert.ToHexString(Encoding.UTF8.GetBytes(output.Script)).ToLowerInvariant(),
                ["asm"] = output.Script,
                ["type"] = "nonstandard",
            };
        }

        byte[] script = new byte[output.Data.Length + 2];
        script[0] = 0x6a;
        script[1] = (byte)output.Data.Length;
        output.Data.CopyTo(script.AsMemory(2));
        return new Dictionary<string, object?>
        {
            ["hex"] = Convert.ToHexString(script).ToLowerInvariant(),
            ["asm"] = "OP_RETURN " + Convert.ToHexString(output.Data.Span).ToLowerInvariant(),
            ["type"] = "nulldata",
        };
    }

    private static decimal ToCoin(long units) => units / 100_000_000m;

    private static HttpResponseMessage Response(HttpStatusCode status, object body) => new(status)
    {
        Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body)),
    };

    private sealed record PendingAnchor(OutPoint OutPoint, byte[] Payload);

    private sealed class FakeRpcError(int code) : Exception
    {
        internal int Code { get; } = code;
    }
}
