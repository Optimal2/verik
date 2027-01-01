// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

namespace Vdo.Register.ScooterCoin.Node;

public static class ScooterCoinRpcDiagnosticCodes
{
    public const string ChainMismatch = "VDO_SCOOTERCOIN_CHAIN_MISMATCH";
    public const string GenesisMismatch = "VDO_SCOOTERCOIN_GENESIS_MISMATCH";
    public const string NodeUnavailable = "VDO_SCOOTERCOIN_NODE_UNAVAILABLE";
    public const string NodeLagging = "VDO_SCOOTERCOIN_NODE_LAGGING";
    public const string NodeDisagreement = "VDO_SCOOTERCOIN_NODE_DISAGREEMENT";
    public const string AgreementQuorumUnavailable = "VDO_SCOOTERCOIN_AGREEMENT_QUORUM_UNAVAILABLE";
    public const string WalletMissing = "VDO_SCOOTERCOIN_WALLET_MISSING";
    public const string WalletLocked = "VDO_SCOOTERCOIN_WALLET_LOCKED";
}

public enum ScooterCoinRpcNodeStatus
{
    Unknown,
    Healthy,
    Unavailable,
    Lagging,
    Disagreeing,
    ChainMismatch,
    GenesisMismatch,
    WalletMissing,
    WalletLocked,
}

/// <summary>A credential-free snapshot. Nodes are identified only by their configured aliases.</summary>
public sealed record ScooterCoinRpcNodeHealth(
    string Alias,
    ScooterCoinRpcNodeStatus Status,
    string? DiagnosticCode,
    long? Height = null,
    long? Lag = null,
    string AgreementState = "unknown");

public sealed class ScooterCoinRpcStartupException : Exception
{
    internal ScooterCoinRpcStartupException(string errorCode)
        : base(GetSafeMessage(errorCode))
    {
        ErrorCode = errorCode;
    }

    public string ErrorCode { get; }

    private static string GetSafeMessage(string errorCode) => errorCode switch
    {
        ScooterCoinRpcDiagnosticCodes.ChainMismatch => "The configured ScooterCoin nodes do not report the expected, shared chain.",
        ScooterCoinRpcDiagnosticCodes.GenesisMismatch => "The configured ScooterCoin nodes do not report the expected, shared genesis hash.",
        ScooterCoinRpcDiagnosticCodes.WalletMissing => "A configured ScooterCoin node does not have the selected wallet.",
        ScooterCoinRpcDiagnosticCodes.WalletLocked => "A configured ScooterCoin node has a locked selected wallet.",
        _ => throw new ArgumentException("Unknown ScooterCoin startup error code.", nameof(errorCode)),
    };
}
