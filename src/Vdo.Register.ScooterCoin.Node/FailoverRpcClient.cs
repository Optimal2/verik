// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text.Json;

namespace Vdo.Register.ScooterCoin.Node;

internal sealed class FailoverRpcClient
{
    private readonly JsonRpcClient[] _clients;
    private readonly ScooterCoinRpcNodeHealth[] _health;
    private readonly object _healthGate = new();
    private int _preferredNode;
    private string? _lastDiagnosticCode;

    internal FailoverRpcClient(HttpClient httpClient, ScooterCoinRpcOptions options)
    {
        IReadOnlyList<ScooterCoinRpcNodeOptions> nodes = options.EffectiveNodes();
        _clients = nodes.Select(node => new JsonRpcClient(httpClient, options, node)).ToArray();
        _health = nodes.Select(node => new ScooterCoinRpcNodeHealth(
            node.Alias, ScooterCoinRpcNodeStatus.Unknown, null)).ToArray();
    }

    internal int NodeCount => _clients.Length;

    internal string? LastDiagnosticCode
    {
        get
        {
            lock (_healthGate)
            {
                return _lastDiagnosticCode;
            }
        }
    }

    internal IReadOnlyList<ScooterCoinRpcNodeHealth> GetHealth()
    {
        lock (_healthGate)
        {
            return _health.ToArray();
        }
    }

    internal IEnumerable<int> NodeOrder()
    {
        int preferred = Volatile.Read(ref _preferredNode);
        return Enumerable.Range(0, _clients.Length)
            .OrderBy(index => (index - preferred + _clients.Length) % _clients.Length)
            .ToArray();
    }

    internal async Task<JsonElement> Invoke(
        string method,
        object?[] parameters,
        bool idempotentRead,
        bool wallet,
        CancellationToken cancellationToken,
        bool skipNotFound = false)
    {
        RpcCallException? lastNotFound = null;
        foreach (int index in NodeOrder())
        {
            try
            {
                JsonElement result = await InvokeAt(
                    index, method, parameters, idempotentRead, wallet, cancellationToken).ConfigureAwait(false);
                Volatile.Write(ref _preferredNode, index);
                return result;
            }
            catch (RpcCallException exception) when (skipNotFound && exception.RpcCode is -5 or -8)
            {
                // A lagging node may not know a transaction yet. A bounded lookup on the others resolves this.
                lastNotFound = exception;
            }
            catch (RpcTransportException)
            {
                // InvokeAt records the alias-safe health state. Try every remaining node at most once.
            }
        }

        if (lastNotFound is not null)
        {
            throw lastNotFound;
        }

        SetDiagnostic(ScooterCoinRpcDiagnosticCodes.NodeUnavailable);
        throw new RpcTransportException();
    }

    internal async Task<JsonElement> InvokeAt(
        int index,
        string method,
        object?[] parameters,
        bool idempotentRead,
        bool wallet,
        CancellationToken cancellationToken)
    {
        try
        {
            JsonElement result = await _clients[index].Invoke(
                method, parameters, idempotentRead, wallet, cancellationToken).ConfigureAwait(false);
            SetNodeStatus(index, ScooterCoinRpcNodeStatus.Healthy, null);
            return result;
        }
        catch (RpcTransportException)
        {
            SetNodeStatus(index, ScooterCoinRpcNodeStatus.Unavailable, ScooterCoinRpcDiagnosticCodes.NodeUnavailable);
            throw;
        }
    }

    internal void SetNodeStatus(int index, ScooterCoinRpcNodeStatus status, string? diagnosticCode)
    {
        lock (_healthGate)
        {
            _health[index] = _health[index] with { Status = status, DiagnosticCode = diagnosticCode };
        }
    }

    internal void SetDiagnostic(string? diagnosticCode)
    {
        lock (_healthGate)
        {
            _lastDiagnosticCode = diagnosticCode;
        }
    }

    internal void SetNodeAgreement(int index, string agreementState)
    {
        lock (_healthGate)
        {
            _health[index] = _health[index] with { AgreementState = agreementState };
        }
    }

    internal void SetNodeHeights(IReadOnlyList<long?> heights)
    {
        lock (_healthGate)
        {
            long? maximum = heights.Where(height => height.HasValue).Max();
            for (var index = 0; index < _health.Length; index++)
            {
                long? height = index < heights.Count ? heights[index] : null;
                _health[index] = _health[index] with
                {
                    Height = height,
                    Lag = height.HasValue && maximum.HasValue ? maximum.Value - height.Value : null,
                };
            }
        }
    }
}
