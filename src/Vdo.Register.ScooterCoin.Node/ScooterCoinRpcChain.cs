// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Globalization;
using System.Text.Json;
using Vdo.Core;
using Vdo.Register.Abstractions;

namespace Vdo.Register.ScooterCoin.Node;

/// <summary>A Bitcoin-Core-0.20-shaped ScooterCoin node boundary. It never constructs or parses raw transactions itself.</summary>
public sealed class ScooterCoinRpcChain : IScooterCoinChain, IScooterCoinTransactionBuilder, IScooterCoinMerkleVerifier, IDisposable
{
    private readonly ScooterCoinRpcOptions _options;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly FailoverRpcClient _rpc;

    private ScooterCoinRpcChain(ScooterCoinRpcOptions options, HttpClient httpClient, bool ownsHttpClient)
    {
        _options = options;
        _httpClient = httpClient;
        _ownsHttpClient = ownsHttpClient;
        _rpc = new FailoverRpcClient(httpClient, options);
    }

    public string ChainId => _options.ExpectedChainName;

    public string GenesisHash => _options.ExpectedGenesisHash;

    /// <summary>The latest agreement or startup diagnostic, independent of the versioned receipt format.</summary>
    public string? LastDiagnosticCode => _rpc.LastDiagnosticCode;

    /// <summary>Returns credential-free health records in configured node order.</summary>
    public IReadOnlyList<ScooterCoinRpcNodeHealth> GetNodeHealth() => _rpc.GetHealth();

    /// <summary>Refreshes alias-safe height and lag data without exposing endpoint or credential material.</summary>
    public async Task<IReadOnlyList<ScooterCoinRpcNodeHealth>> RefreshNodeHealth(CancellationToken cancellationToken = default)
    {
        var heights = new long?[_rpc.NodeCount];
        for (var index = 0; index < heights.Length; index++)
        {
            try
            {
                heights[index] = await CallInt64At(index, "getblockcount", [], true, false, cancellationToken).ConfigureAwait(false);
            }
            catch (RegisterException)
            {
                heights[index] = null;
                _rpc.SetNodeStatus(index, ScooterCoinRpcNodeStatus.Unavailable, ScooterCoinRpcDiagnosticCodes.NodeUnavailable);
                _rpc.SetNodeAgreement(index, "unavailable");
            }
        }

        _rpc.SetNodeHeights(heights);
        return GetNodeHealth();
    }

    public static async Task<ScooterCoinRpcChain> CreateAsync(
        ScooterCoinRpcOptions options,
        HttpClient? httpClient = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        bool ownsClient = httpClient is null;
        HttpClient client = httpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        var chain = new ScooterCoinRpcChain(options, client, ownsClient);
        try
        {
            await chain.Initialize(cancellationToken).ConfigureAwait(false);
            return chain;
        }
        catch
        {
            chain.Dispose();
            throw;
        }
    }

    public async Task<BuiltScooterCoinTransaction> BuildAnchor(
        ChainOutPoint fundingOutPoint,
        ChainUnspentOutput funding,
        string eventHash,
        string fundingScript,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fundingOutPoint);
        ArgumentNullException.ThrowIfNull(funding);
        _ = funding;
        _ = fundingScript;
        byte[] payload = ScooterCoinCommitments.CreateAnchorPayload(eventHash);
        if (payload.Length > _options.MaxNulldataBytes)
        {
            throw new RegisterException(RegisterErrorCodes.PolicyDenied);
        }

        object[] inputs = [OutPointMap(fundingOutPoint)];
        object[] outputs = [new Dictionary<string, object?> { ["data"] = Convert.ToHexString(payload).ToLowerInvariant() }];
        string unsigned = await CallString("createrawtransaction", [inputs, outputs], false, false, cancellationToken).ConfigureAwait(false);
        JsonElement funded = await Call(
            "fundrawtransaction",
            [unsigned, new Dictionary<string, object?> { ["changePosition"] = 0 }],
            false,
            true,
            cancellationToken).ConfigureAwait(false);
        string fundedHex = RequiredString(funded, "hex");
        decimal fee = RequiredDecimal(funded, "fee");
        if (fee < 0 || fee > _options.MaxAnchorFee)
        {
            throw new RegisterException(RegisterErrorCodes.PolicyDenied);
        }

        JsonElement signed = await Call(
            "signrawtransactionwithwallet", [fundedHex], false, true, cancellationToken).ConfigureAwait(false);
        if (!RequiredBoolean(signed, "complete"))
        {
            throw new RegisterException(RegisterErrorCodes.PolicyDenied);
        }

        string signedHex = RequiredString(signed, "hex");
        DecodedTransaction decoded = await Decode(signedHex, cancellationToken).ConfigureAwait(false);
        DecodedOutput[] dataOutputs = decoded.Outputs.Where(IsDataCarrier).ToArray();
        if (decoded.Outputs.Count != 2 || dataOutputs.Length != 1 || dataOutputs[0].Value != 0 ||
            !NodeScripts.TryGetNulldataPayload(dataOutputs[0].ScriptHex, out byte[]? actualPayload) ||
            !actualPayload.AsSpan().SequenceEqual(payload))
        {
            throw new RegisterException(RegisterErrorCodes.InvalidEvent);
        }

        int anchorIndex = dataOutputs[0].Index;
        DecodedOutput change = decoded.Outputs.Single(output => output.Index != anchorIndex);
        if (anchorIndex != 1 || change.Index != 0 || change.Value <= 0)
        {
            throw new RegisterException(RegisterErrorCodes.InvalidEvent);
        }

        return new BuiltScooterCoinTransaction(
            decoded.TransactionId,
            Convert.FromHexString(signedHex),
            anchorIndex,
            change.Index);
    }

    public Task<BuiltScooterCoinTransaction> BuildIssue(
        ChainOutPoint fundingOutPoint,
        ChainUnspentOutput funding,
        Guid objectId,
        string eventHash,
        KeyReference recipient,
        string fundingScript,
        CancellationToken cancellationToken = default) =>
        throw new RegisterException(RegisterErrorCodes.PolicyDenied);

    public Task<BuiltScooterCoinTransaction> BuildNext(
        ChainOutPoint previousObjectOutPoint,
        ChainOutPoint fundingOutPoint,
        ChainUnspentOutput funding,
        Guid objectId,
        string eventHash,
        KeyReference recipient,
        string fundingScript,
        CancellationToken cancellationToken = default) =>
        throw new RegisterException(RegisterErrorCodes.PolicyDenied);

    public async Task<ChainSubmissionResult> SubmitTransaction(
        ReadOnlyMemory<byte> rawTransaction,
        CancellationToken cancellationToken = default)
    {
        string hex = Convert.ToHexString(rawTransaction.Span).ToLowerInvariant();
        DecodedTransaction decoded = await Decode(hex, cancellationToken).ConfigureAwait(false);
        if (await IsInMempoolOrActiveChain(decoded.TransactionId, cancellationToken).ConfigureAwait(false))
        {
            return new ChainSubmissionResult(ChainSubmissionStatus.AlreadyKnown, null);
        }

        // A transaction that a txindex node only remembers from an abandoned block is not current knowledge:
        // the identical raw transaction, and therefore the same txid, is broadcast again below.
        foreach (int nodeIndex in _rpc.NodeOrder())
        {
            try
            {
                // Retrying on another node sends the identical raw transaction and therefore the same txid.
                JsonElement sent = await _rpc.InvokeAt(
                    nodeIndex, "sendrawtransaction", [hex], idempotentRead: false, wallet: true, cancellationToken).ConfigureAwait(false);
                string returnedId = sent.ValueKind == JsonValueKind.String
                    ? sent.GetString()!
                    : throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
                if (!string.Equals(returnedId, decoded.TransactionId, StringComparison.OrdinalIgnoreCase))
                {
                    throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
                }

                return new ChainSubmissionResult(ChainSubmissionStatus.Accepted, null);
            }
            catch (RpcCallException exception) when (exception.RpcCode == -27)
            {
                return new ChainSubmissionResult(ChainSubmissionStatus.AlreadyKnown, null);
            }
            catch (RpcCallException exception) when (exception.RpcCode is -25 or -26)
            {
                return new ChainSubmissionResult(ChainSubmissionStatus.Conflicting, null);
            }
            catch (RpcCallException exception) when (exception.RpcCode == -8)
            {
                return new ChainSubmissionResult(ChainSubmissionStatus.Invalid, null);
            }
            catch (RpcCallException exception)
            {
                throw Map(exception);
            }
            catch (RpcTransportException)
            {
                // Resolve an ambiguous send by txid before trying the same raw transaction on the next node.
                try
                {
                    if (await IsInMempoolOrActiveChain(decoded.TransactionId, cancellationToken).ConfigureAwait(false))
                    {
                        return new ChainSubmissionResult(ChainSubmissionStatus.Accepted, null);
                    }
                }
                catch (RegisterException exception) when (exception.ErrorCode == RegisterErrorCodes.RegisterUnavailable)
                {
                    // The next node can still accept the identical transaction. Every send and lookup is bounded.
                }
            }
        }

        throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
    }

    public async Task<ChainTransactionObservation?> GetTransaction(
        string transactionId,
        CancellationToken cancellationToken = default)
    {
        JsonElement? transaction = await TryGetRawTransaction(transactionId, cancellationToken).ConfigureAwait(false);
        if (transaction is null)
        {
            return null;
        }

        JsonElement value = transaction.Value;
        string raw = RequiredString(value, "hex");
        string? blockHash = OptionalString(value, "blockhash");
        int confirmations = OptionalInt32(value, "confirmations");
        if (blockHash is null)
        {
            return new ChainTransactionObservation(
                RequiredString(value, "txid"), Convert.FromHexString(raw), ChainTransactionStatus.Pending, 0, null, null);
        }

        ChainBlockHeader? header = await GetBlockHeader(blockHash, cancellationToken).ConfigureAwait(false);
        if (header is null)
        {
            throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
        }

        bool active = await IsActiveBlock(blockHash, header.Height, cancellationToken).ConfigureAwait(false);
        if (!active || confirmations <= 0)
        {
            return new ChainTransactionObservation(
                RequiredString(value, "txid"), Convert.FromHexString(raw), ChainTransactionStatus.Reorged, 0, null, null);
        }

        ChainTip tip = await GetTip(cancellationToken).ConfigureAwait(false);
        long observedDepth = checked(tip.Height - header.Height + 1);
        if (observedDepth < 1 || observedDepth > int.MaxValue)
        {
            throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
        }

        int depth = (int)observedDepth;
        if (depth >= _options.RequiredConfirmationDepth &&
            !await HasAnchorAgreement(header.Height, blockHash, cancellationToken).ConfigureAwait(false))
        {
            // Never let the register's versioned receipt factory turn a disputed anchor into a final receipt.
            return new ChainTransactionObservation(
                RequiredString(value, "txid"), Convert.FromHexString(raw), ChainTransactionStatus.Pending, 0, null, null);
        }

        return new ChainTransactionObservation(
            RequiredString(value, "txid"), Convert.FromHexString(raw), ChainTransactionStatus.Confirmed, depth, blockHash, header.Height);
    }

    public async Task<ChainBlockHeader?> GetBlockHeader(
        string blockHash,
        CancellationToken cancellationToken = default)
    {
        try
        {
            // A lagging node may not know the block yet; the other configured nodes are asked before "not found".
            JsonElement header = await Call(
                "getblockheader", [blockHash, true], true, false, cancellationToken, skipNotFound: true).ConfigureAwait(false);
            return new ChainBlockHeader(
                RequiredInt32(header, "version"),
                OptionalString(header, "previousblockhash") ?? new string('0', 64),
                RequiredString(header, "merkleroot"),
                RequiredInt64(header, "time"),
                RequiredInt64(header, "height"));
        }
        catch (RegisterException exception) when (exception.ErrorCode is RegisterErrorCodes.NotFound or RegisterErrorCodes.InvalidEvent)
        {
            return null;
        }
        catch (RpcCallException exception) when (exception.RpcCode is -5 or -8)
        {
            return null;
        }
        catch (RpcCallException exception)
        {
            throw Map(exception);
        }
    }

    public async Task<ChainMerkleProof?> GetMerkleBranch(
        string blockHash,
        string transactionId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            string proofHex = await CallString(
                "gettxoutproof", [new[] { transactionId }, blockHash], true, false, cancellationToken).ConfigureAwait(false);
            JsonElement verified = await Call(
                "verifytxoutproof", [proofHex], true, false, cancellationToken).ConfigureAwait(false);
            if (verified.ValueKind != JsonValueKind.Array || !verified.EnumerateArray().Any(item =>
                string.Equals(item.GetString(), transactionId, StringComparison.OrdinalIgnoreCase)))
            {
                throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
            }

            return BitcoinMerkleProof.Extract(Convert.FromHexString(proofHex), transactionId, blockHash);
        }
        catch (RegisterException exception) when (exception.ErrorCode is RegisterErrorCodes.NotFound or RegisterErrorCodes.InvalidEvent)
        {
            return null;
        }
        catch (RpcCallException exception) when (exception.RpcCode is -5 or -8)
        {
            return null;
        }
        catch (RpcCallException exception)
        {
            throw Map(exception);
        }
        catch (Exception exception) when (exception is InvalidDataException or FormatException or ArgumentException)
        {
            throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
        }
    }

    public async Task<ChainUnspentOutput?> GetUnspentOutput(
        ChainOutPoint outPoint,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(outPoint);
        try
        {
            JsonElement output = await Call(
                "gettxout", [outPoint.TransactionId, outPoint.OutputIndex, true], true, false, cancellationToken).ConfigureAwait(false);
            if (output.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            JsonElement script = Required(output, "scriptPubKey");
            return new ChainUnspentOutput(ToNodeUnits(RequiredDecimal(output, "value")), RequiredString(script, "hex"));
        }
        catch (RegisterException exception) when (exception.ErrorCode is RegisterErrorCodes.NotFound or RegisterErrorCodes.InvalidEvent)
        {
            return null;
        }
        catch (RpcCallException exception) when (exception.RpcCode is -5 or -8)
        {
            return null;
        }
        catch (RpcCallException exception)
        {
            throw Map(exception);
        }
    }

    public async Task<ChainTip> GetTip(CancellationToken cancellationToken = default)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            long height = await CallInt64("getblockcount", [], true, false, cancellationToken).ConfigureAwait(false);
            string hash = await CallString("getbestblockhash", [], true, false, cancellationToken).ConfigureAwait(false);
            ChainBlockHeader? header = await GetBlockHeader(hash, cancellationToken).ConfigureAwait(false);
            if (header is not null && header.Height == height)
            {
                return new ChainTip(hash, height);
            }
        }

        throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
    }

    /// <summary>Selects a wallet outpoint after startup has validated the configured chain and wallet.</summary>
    public async Task<ChainOutPoint> GetWalletFundingOutPoint(CancellationToken cancellationToken = default)
    {
        JsonElement outputs = await Call("listunspent", [0], true, true, cancellationToken).ConfigureAwait(false);
        JsonElement selected = outputs.EnumerateArray().FirstOrDefault();
        if (selected.ValueKind != JsonValueKind.Object)
        {
            throw new RegisterException(RegisterErrorCodes.PolicyDenied);
        }

        return new ChainOutPoint(RequiredString(selected, "txid"), RequiredInt32(selected, "vout"));
    }

    /// <summary>Mines regtest blocks only; this method is intended for the explicit live smoke test.</summary>
    public async Task MineRegtestBlocks(int count, CancellationToken cancellationToken = default)
    {
        RequireRegtest();
        if (count is < 1 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        string address = await CallString("getnewaddress", [], false, true, cancellationToken).ConfigureAwait(false);

        // generatetoaddress gives up after a bounded number of hash attempts and then returns fewer block hashes
        // than requested. A regtest chain whose difficulty is not minimal does that routinely, so the remainder is
        // requested again until the count is reached. Rounds that produce no block are bounded.
        int remaining = count;
        int idleRounds = 0;
        while (remaining > 0 && idleRounds < MaxIdleMiningRounds)
        {
            JsonElement mined = await Call(
                "generatetoaddress", [remaining, address], false, false, cancellationToken).ConfigureAwait(false);
            if (mined.ValueKind != JsonValueKind.Array)
            {
                throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
            }

            int produced = Math.Min(remaining, mined.GetArrayLength());
            remaining -= produced;
            idleRounds = produced == 0 ? idleRounds + 1 : 0;
        }

        if (remaining > 0)
        {
            throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
        }
    }

    private const int MaxIdleMiningRounds = 50;

    /// <summary>Checks a branch from <see cref="GetMerkleBranch"/> in the node's own little-endian byte order.</summary>
    public bool VerifyTransactionInclusion(
        string transactionId,
        IReadOnlyList<string> branch,
        int transactionIndex,
        string merkleRoot) =>
        BitcoinMerkleProof.VerifyBranch(transactionId, branch, transactionIndex, merkleRoot);

    /// <summary>Captures the raw header needed by the node-specific offline receipt proof checker.</summary>
    public async Task<byte[]> GetRawBlockHeader(string blockHash, CancellationToken cancellationToken = default)
    {
        string hex = await CallString("getblockheader", [blockHash, false], true, false, cancellationToken).ConfigureAwait(false);
        return Convert.FromHexString(hex);
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    private async Task Initialize(CancellationToken cancellationToken)
    {
        string? observedChain = null;
        string? observedGenesis = null;
        for (var index = 0; index < _rpc.NodeCount; index++)
        {
            JsonElement info = await CallAt(index, "getblockchaininfo", [], true, false, cancellationToken).ConfigureAwait(false);
            string actualChain = RequiredString(info, "chain");
            if (!_options.AllowMainNet && actualChain is not ("regtest" or "test"))
            {
                throw new RegisterException(RegisterErrorCodes.PolicyDenied);
            }

            if (!string.Equals(actualChain, _options.ExpectedChainName, StringComparison.Ordinal) ||
                observedChain is not null && !string.Equals(actualChain, observedChain, StringComparison.Ordinal))
            {
                throw StartupMismatch(index, ScooterCoinRpcDiagnosticCodes.ChainMismatch);
            }

            string genesis = await CallStringAt(index, "getblockhash", [0], true, false, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(genesis, _options.ExpectedGenesisHash, StringComparison.OrdinalIgnoreCase) ||
                observedGenesis is not null && !string.Equals(genesis, observedGenesis, StringComparison.OrdinalIgnoreCase))
            {
                throw StartupMismatch(index, ScooterCoinRpcDiagnosticCodes.GenesisMismatch);
            }

            observedChain = actualChain;
            observedGenesis = genesis;
            await ValidateWallet(index, cancellationToken).ConfigureAwait(false);
            _rpc.SetNodeAgreement(index, "startup_validated");
        }

        _rpc.SetDiagnostic(null);
    }

    private ScooterCoinRpcStartupException StartupMismatch(int index, string diagnosticCode)
    {
        ScooterCoinRpcNodeStatus status = diagnosticCode == ScooterCoinRpcDiagnosticCodes.ChainMismatch
            ? ScooterCoinRpcNodeStatus.ChainMismatch
            : ScooterCoinRpcNodeStatus.GenesisMismatch;
        _rpc.SetNodeStatus(index, status, diagnosticCode);
        _rpc.SetDiagnostic(diagnosticCode);
        return new ScooterCoinRpcStartupException(diagnosticCode);
    }

    private async Task ValidateWallet(int index, CancellationToken cancellationToken)
    {
        try
        {
            JsonElement wallet = await _rpc.InvokeAt(
                index, "getwalletinfo", [], idempotentRead: true, wallet: true, cancellationToken).ConfigureAwait(false);
            string expectedName = _options.EffectiveNodes()[index].WalletName ?? _options.WalletName;
            string actualName = RequiredString(wallet, "walletname");
            if (!string.Equals(actualName, expectedName, StringComparison.Ordinal))
            {
                throw WalletFailure(index, ScooterCoinRpcDiagnosticCodes.WalletMissing);
            }

            if (wallet.TryGetProperty("unlocked_until", out JsonElement unlockedUntil) &&
                unlockedUntil.TryGetInt64(out long unlockedAt) && unlockedAt == 0)
            {
                throw WalletFailure(index, ScooterCoinRpcDiagnosticCodes.WalletLocked);
            }
        }
        catch (RpcCallException exception) when (exception.RpcCode is -18 or -13)
        {
            throw WalletFailure(
                index,
                exception.RpcCode == -18
                    ? ScooterCoinRpcDiagnosticCodes.WalletMissing
                    : ScooterCoinRpcDiagnosticCodes.WalletLocked);
        }
        catch (RpcTransportException)
        {
            throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
        }
        catch (RpcCallException exception)
        {
            throw Map(exception);
        }
    }

    private ScooterCoinRpcStartupException WalletFailure(int index, string diagnosticCode)
    {
        ScooterCoinRpcNodeStatus status = diagnosticCode == ScooterCoinRpcDiagnosticCodes.WalletMissing
            ? ScooterCoinRpcNodeStatus.WalletMissing
            : ScooterCoinRpcNodeStatus.WalletLocked;
        _rpc.SetNodeStatus(index, status, diagnosticCode);
        _rpc.SetNodeAgreement(index, "wallet_unavailable");
        _rpc.SetDiagnostic(diagnosticCode);
        return new ScooterCoinRpcStartupException(diagnosticCode);
    }

    private async Task<bool> HasAnchorAgreement(
        long anchorHeight,
        string expectedBlockHash,
        CancellationToken cancellationToken)
    {
        var reachable = 0;
        var matching = 0;
        for (var index = 0; index < _rpc.NodeCount; index++)
        {
            try
            {
                string hash = await CallStringAt(
                    index, "getblockhash", [anchorHeight], true, false, cancellationToken).ConfigureAwait(false);
                reachable++;
                if (string.Equals(hash, expectedBlockHash, StringComparison.OrdinalIgnoreCase))
                {
                    matching++;
                    _rpc.SetNodeAgreement(index, "agreeing");
                }
                else
                {
                    _rpc.SetNodeStatus(index, ScooterCoinRpcNodeStatus.Disagreeing, ScooterCoinRpcDiagnosticCodes.NodeDisagreement);
                    _rpc.SetNodeAgreement(index, "disagreeing");
                }
            }
            catch (RegisterException exception) when (exception.ErrorCode is RegisterErrorCodes.NotFound or RegisterErrorCodes.InvalidEvent)
            {
                _rpc.SetNodeStatus(index, ScooterCoinRpcNodeStatus.Lagging, ScooterCoinRpcDiagnosticCodes.NodeLagging);
                _rpc.SetNodeAgreement(index, "lagging");
            }
            catch (RegisterException exception) when (exception.ErrorCode == RegisterErrorCodes.RegisterUnavailable)
            {
                // InvokeAt has already recorded the unavailable alias. This node does not count toward quorum.
                _rpc.SetNodeAgreement(index, "unavailable");
            }
        }

        int required = _options.RequiredAgreementNodes ?? reachable;
        if (required < 1 || reachable < required)
        {
            _rpc.SetDiagnostic(ScooterCoinRpcDiagnosticCodes.AgreementQuorumUnavailable);
            return false;
        }

        if (matching < required)
        {
            _rpc.SetDiagnostic(ScooterCoinRpcDiagnosticCodes.NodeDisagreement);
            return false;
        }

        _rpc.SetDiagnostic(null);
        return true;
    }

    private async Task<DecodedTransaction> Decode(string hex, CancellationToken cancellationToken)
    {
        JsonElement decoded = await Call("decoderawtransaction", [hex], true, false, cancellationToken).ConfigureAwait(false);
        var outputs = new List<DecodedOutput>();
        foreach (JsonElement output in Required(decoded, "vout").EnumerateArray())
        {
            JsonElement script = Required(output, "scriptPubKey");
            outputs.Add(new DecodedOutput(
                RequiredInt32(output, "n"),
                ToNodeUnits(RequiredDecimal(output, "value")),
                RequiredString(script, "hex"),
                OptionalString(script, "asm") ?? string.Empty,
                OptionalString(script, "type") ?? string.Empty));
        }

        return new DecodedTransaction(RequiredString(decoded, "txid"), outputs);
    }

    /// <summary>
    /// True only for a transaction in the mempool or in a block on the observed best chain. With txindex a node
    /// keeps returning a transaction from an abandoned block; 0.18.1 then reports the stale block hash with zero
    /// confirmations (and -1 on the header), so that historical knowledge must not suppress a rebroadcast.
    /// </summary>
    private async Task<bool> IsInMempoolOrActiveChain(string transactionId, CancellationToken cancellationToken)
    {
        JsonElement? transaction = await TryGetRawTransaction(transactionId, cancellationToken).ConfigureAwait(false);
        if (transaction is null)
        {
            return false;
        }

        string? blockHash = OptionalString(transaction.Value, "blockhash");
        if (blockHash is null)
        {
            return true;
        }

        if (OptionalInt32(transaction.Value, "confirmations") <= 0)
        {
            return false;
        }

        ChainBlockHeader? header = await GetBlockHeader(blockHash, cancellationToken).ConfigureAwait(false);
        return header is not null &&
            await IsActiveBlock(blockHash, header.Height, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Checks best-chain membership by height lookup, which every supported node version answers.</summary>
    private async Task<bool> IsActiveBlock(string blockHash, long height, CancellationToken cancellationToken)
    {
        try
        {
            string hashAtHeight = await CallString(
                "getblockhash", [height], true, false, cancellationToken).ConfigureAwait(false);
            return string.Equals(hashAtHeight, blockHash, StringComparison.OrdinalIgnoreCase);
        }
        catch (RegisterException exception) when (exception.ErrorCode is RegisterErrorCodes.NotFound or RegisterErrorCodes.InvalidEvent)
        {
            return false;
        }
        catch (RpcCallException exception) when (exception.RpcCode is -5 or -8)
        {
            return false;
        }
    }

    private async Task<JsonElement?> TryGetRawTransaction(string transactionId, CancellationToken cancellationToken)
    {
        try
        {
            JsonElement result = await _rpc.Invoke(
                "getrawtransaction", [transactionId, true], true, false, cancellationToken, skipNotFound: true).ConfigureAwait(false);
            return result;
        }
        catch (RegisterException exception) when (exception.ErrorCode is RegisterErrorCodes.NotFound or RegisterErrorCodes.InvalidEvent)
        {
            return null;
        }
        catch (RpcCallException exception) when (exception.RpcCode is -5 or -8)
        {
            return null;
        }
        catch (RpcCallException exception)
        {
            throw Map(exception);
        }
        catch (RpcTransportException)
        {
            throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
        }
    }

    private async Task<JsonElement> Call(
        string method,
        object?[] parameters,
        bool idempotentRead,
        bool wallet,
        CancellationToken cancellationToken,
        bool skipNotFound = false)
    {
        try
        {
            return await _rpc.Invoke(
                method, parameters, idempotentRead, wallet, cancellationToken, skipNotFound).ConfigureAwait(false);
        }
        catch (RpcTransportException)
        {
            throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
        }
        catch (RpcCallException exception)
        {
            throw Map(exception);
        }
    }

    private async Task<JsonElement> CallAt(
        int nodeIndex,
        string method,
        object?[] parameters,
        bool idempotentRead,
        bool wallet,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _rpc.InvokeAt(
                nodeIndex, method, parameters, idempotentRead, wallet, cancellationToken).ConfigureAwait(false);
        }
        catch (RpcTransportException)
        {
            throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
        }
        catch (RpcCallException exception)
        {
            throw Map(exception);
        }
    }

    private async Task<string> CallStringAt(
        int nodeIndex,
        string method,
        object?[] parameters,
        bool idempotentRead,
        bool wallet,
        CancellationToken cancellationToken)
    {
        JsonElement result = await CallAt(nodeIndex, method, parameters, idempotentRead, wallet, cancellationToken).ConfigureAwait(false);
        return result.ValueKind == JsonValueKind.String
            ? result.GetString()!
            : throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
    }

    private async Task<long> CallInt64At(
        int nodeIndex,
        string method,
        object?[] parameters,
        bool idempotentRead,
        bool wallet,
        CancellationToken cancellationToken)
    {
        JsonElement result = await CallAt(nodeIndex, method, parameters, idempotentRead, wallet, cancellationToken).ConfigureAwait(false);
        return result.TryGetInt64(out long value)
            ? value
            : throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
    }

    private async Task<string> CallString(
        string method,
        object?[] parameters,
        bool idempotentRead,
        bool wallet,
        CancellationToken cancellationToken)
    {
        JsonElement result = await Call(method, parameters, idempotentRead, wallet, cancellationToken).ConfigureAwait(false);
        return result.ValueKind == JsonValueKind.String
            ? result.GetString()!
            : throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
    }

    private async Task<long> CallInt64(
        string method,
        object?[] parameters,
        bool idempotentRead,
        bool wallet,
        CancellationToken cancellationToken)
    {
        JsonElement result = await Call(method, parameters, idempotentRead, wallet, cancellationToken).ConfigureAwait(false);
        return result.TryGetInt64(out long value)
            ? value
            : throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
    }

    private void RequireRegtest()
    {
        if (!string.Equals(ChainId, "regtest", StringComparison.Ordinal))
        {
            throw new RegisterException(RegisterErrorCodes.PolicyDenied);
        }
    }

    private static Dictionary<string, object?> OutPointMap(ChainOutPoint value) => new()
    {
        ["txid"] = value.TransactionId,
        ["vout"] = value.OutputIndex,
    };

    private static bool IsDataCarrier(DecodedOutput output) =>
        string.Equals(output.Type, "nulldata", StringComparison.Ordinal) ||
        output.Asm.StartsWith("OP_RETURN", StringComparison.Ordinal);

    private static long ToNodeUnits(decimal value)
    {
        decimal units = value * 100_000_000m;
        if (units < 0 || units > long.MaxValue || units != decimal.Truncate(units))
        {
            throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
        }

        return (long)units;
    }

    private static RegisterException Map(RpcCallException exception) => exception.RpcCode switch
    {
        -28 => new RegisterException(RegisterErrorCodes.RegisterUnavailable),
        -13 => new RegisterException(RegisterErrorCodes.PolicyDenied),
        -4 or -6 => new RegisterException(RegisterErrorCodes.PolicyDenied),
        -5 => new RegisterException(RegisterErrorCodes.NotFound),
        -1 => new RegisterException(RegisterErrorCodes.RegisterUnavailable),
        -8 => new RegisterException(RegisterErrorCodes.InvalidEvent),
        _ => new RegisterException(RegisterErrorCodes.RegisterUnavailable),
    };

    private static JsonElement Required(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out JsonElement field)
            ? field
            : throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);

    private static string RequiredString(JsonElement value, string name)
    {
        JsonElement field = Required(value, name);
        return field.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(field.GetString())
            ? field.GetString()!
            : throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
    }

    private static string? OptionalString(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out JsonElement field) &&
        field.ValueKind == JsonValueKind.String ? field.GetString() : null;

    private static int RequiredInt32(JsonElement value, string name) =>
        Required(value, name).TryGetInt32(out int result)
            ? result
            : throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);

    private static long RequiredInt64(JsonElement value, string name) =>
        Required(value, name).TryGetInt64(out long result)
            ? result
            : throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);

    private static int OptionalInt32(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out JsonElement field) &&
        field.TryGetInt32(out int result) ? result : 0;

    private static bool RequiredBoolean(JsonElement value, string name) =>
        Required(value, name).ValueKind is JsonValueKind.True or JsonValueKind.False &&
        Required(value, name).GetBoolean();

    private static decimal RequiredDecimal(JsonElement value, string name)
    {
        JsonElement field = Required(value, name);
        if (field.ValueKind == JsonValueKind.Number && field.TryGetDecimal(out decimal number))
        {
            return number;
        }

        if (field.ValueKind == JsonValueKind.String && decimal.TryParse(
            field.GetString(), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out number))
        {
            return number;
        }

        throw new RegisterException(RegisterErrorCodes.RegisterUnavailable);
    }

    private sealed record DecodedTransaction(string TransactionId, IReadOnlyList<DecodedOutput> Outputs);

    private sealed record DecodedOutput(int Index, long Value, string ScriptHex, string Asm, string Type);
}

internal static class NodeScripts
{
    internal static bool TryGetNulldataPayload(string scriptHex, out byte[]? payload)
    {
        payload = null;
        try
        {
            byte[] script = Convert.FromHexString(scriptHex);
            if (script.Length < 2 || script[0] != 0x6a)
            {
                return false;
            }

            int offset = 1;
            int length = script[offset++];
            if (length == 0x4c)
            {
                length = script[offset++];
            }
            else if (length == 0x4d)
            {
                length = script[offset] | script[offset + 1] << 8;
                offset += 2;
            }
            else if (length == 0x4e)
            {
                return false;
            }

            if (length is < 1 or > 80 || offset + length != script.Length)
            {
                return false;
            }

            payload = script[offset..];
            return true;
        }
        catch (Exception exception) when (exception is FormatException or IndexOutOfRangeException)
        {
            return false;
        }
    }
}
