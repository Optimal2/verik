// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Net;
using System.Net.Sockets;

namespace Vdo.Register.ScooterCoin.Node;

public sealed record ScooterCoinRpcNodeOptions
{
    public required string Alias { get; init; }

    public required Uri RpcUrl { get; init; }

    public required string RpcUser { get; init; }

    public required string Password { get; init; }

    /// <summary>Optional per-node wallet. The legacy single-node shape uses ScooterCoinRpcOptions.WalletName.</summary>
    public string? WalletName { get; init; }

    /// <summary>An opaque reference understood by the caller's secret store. It is never used as a credential.</summary>
    public required string CredentialsReference { get; init; }
}

public sealed record ScooterCoinRpcOptions
{
    // These three properties retain the original single-node configuration shape.
    public Uri? RpcUrl { get; init; }

    public string? RpcUser { get; init; }

    public string? Password { get; init; }

    /// <summary>Ordered failover nodes. When empty, RpcUrl/RpcUser/Password define one node.</summary>
    public IReadOnlyList<ScooterCoinRpcNodeOptions> Nodes { get; init; } = [];

    public required string ExpectedChainName { get; init; }

    public required string ExpectedGenesisHash { get; init; }

    public int RequiredConfirmationDepth { get; init; } = 1;

    /// <summary>Minimum matching nodes before finality. Null requires every node reachable for the height check.</summary>
    public int? RequiredAgreementNodes { get; init; }

    public string WalletName { get; init; } = "vdo-regtest";

    public decimal MaxAnchorFee { get; init; }

    public bool AllowMainNet { get; init; }

    public bool AllowPublicRpcUrl { get; init; }

    public int MaxNulldataBytes { get; init; } = 80;

    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Retries per node for idempotent reads. Every configured node is tried at most once per operation.</summary>
    public int MaxReadRetries { get; init; } = 2;

    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromMilliseconds(100);

    public void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ExpectedChainName);
        ArgumentException.ThrowIfNullOrWhiteSpace(ExpectedGenesisHash);
        ArgumentException.ThrowIfNullOrWhiteSpace(WalletName);
        IReadOnlyList<ScooterCoinRpcNodeOptions> nodes = EffectiveNodes();
        if (Nodes.Count > 0 &&
            (RpcUrl is not null || RpcUser is not null || Password is not null))
        {
            throw new ArgumentException("Use either the legacy single-node properties or Nodes, not both.", nameof(Nodes));
        }

        var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ScooterCoinRpcNodeOptions node in nodes)
        {
            ArgumentNullException.ThrowIfNull(node);
            ArgumentException.ThrowIfNullOrWhiteSpace(node.Alias);
            ArgumentException.ThrowIfNullOrWhiteSpace(node.RpcUser);
            ArgumentNullException.ThrowIfNull(node.Password);
            ArgumentException.ThrowIfNullOrWhiteSpace(node.CredentialsReference);
            if (node.WalletName is not null)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(node.WalletName);
            }
            if (node.Alias.Length > 64 || node.Alias.Any(char.IsControl) || !aliases.Add(node.Alias))
            {
                throw new ArgumentException("Node aliases must be unique, printable and at most 64 characters.", nameof(Nodes));
            }

            ValidateUrl(node.RpcUrl);
        }

        if (ExpectedGenesisHash.Length != 64 || !ExpectedGenesisHash.All(Uri.IsHexDigit))
        {
            throw new ArgumentException("The expected genesis hash must contain 32 bytes in hexadecimal form.", nameof(ExpectedGenesisHash));
        }

        if (RequiredConfirmationDepth < 1 || MaxAnchorFee < 0 || MaxNulldataBytes is < 1 or > 80 ||
            RequestTimeout <= TimeSpan.Zero || MaxReadRetries is < 0 or > 5 || RetryDelay < TimeSpan.Zero ||
            RequiredAgreementNodes is < 1 || RequiredAgreementNodes > nodes.Count)
        {
            throw new ArgumentException("The RPC safety limits are invalid.");
        }
    }

    internal IReadOnlyList<ScooterCoinRpcNodeOptions> EffectiveNodes()
    {
        if (Nodes.Count > 0)
        {
            return Nodes;
        }

        if (RpcUrl is null || string.IsNullOrWhiteSpace(RpcUser) || Password is null)
        {
            throw new ArgumentException("Configure Nodes or all of RpcUrl, RpcUser and Password.");
        }

        return
        [
            new ScooterCoinRpcNodeOptions
            {
                Alias = "primary",
                RpcUrl = RpcUrl,
                RpcUser = RpcUser,
                Password = Password,
                CredentialsReference = "legacy-single-node",
            },
        ];
    }

    private void ValidateUrl(Uri? rpcUrl)
    {
        if (rpcUrl is null || !rpcUrl.IsAbsoluteUri ||
            rpcUrl.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(rpcUrl.UserInfo))
        {
            throw new ArgumentException("The RPC URL must be an absolute HTTP(S) URL without user information.", nameof(rpcUrl));
        }

        if (!AllowPublicRpcUrl && !IsLoopbackOrPrivate(rpcUrl))
        {
            throw new ArgumentException("The RPC URL must use loopback or a private IP address unless public access is explicitly allowed.", nameof(rpcUrl));
        }
    }

    public static bool IsLoopbackOrPrivate(Uri uri)
    {
        if (string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!IPAddress.TryParse(uri.Host, out IPAddress? address))
        {
            return false;
        }

        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return address.IsIPv6LinkLocal || address.IsIPv6UniqueLocal;
        }

        if (address.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        byte[] bytes = address.GetAddressBytes();
        return bytes[0] == 10 ||
            bytes[0] == 172 && bytes[1] is >= 16 and <= 31 ||
            bytes[0] == 192 && bytes[1] == 168 ||
            bytes[0] == 169 && bytes[1] == 254;
    }
}
