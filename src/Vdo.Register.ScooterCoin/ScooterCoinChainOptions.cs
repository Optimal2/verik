// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using ScooterCoinSim;

namespace Vdo.Register.ScooterCoin;

public sealed record ScooterCoinChainOptions
{
    public const string SimnetChainId = SimulatedChain.RequiredChainId;

    public static string SimnetGenesisHash { get; } = new SimulatedChain(SimnetChainId).GenesisHash;

    public required ChainOutPoint InitialFundingOutPoint { get; init; }

    public int RequiredConfirmationDepth { get; init; } = 1;

    public string FundingScript { get; init; } = "simkey:vdo-register-funding";

    public string? ExpectedGenesisHash { get; init; }

    internal void Validate(IScooterCoinChain chain)
    {
        ArgumentNullException.ThrowIfNull(chain);
        ArgumentNullException.ThrowIfNull(InitialFundingOutPoint);
        if (RequiredConfirmationDepth < 1)
        {
            throw new InvalidOperationException("The required confirmation depth must be positive.");
        }

        if (string.IsNullOrWhiteSpace(FundingScript) ||
            !FundingScript.StartsWith(TransactionOutput.SyntheticKeyPrefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The funding script must be a synthetic key label.");
        }

        string? expectedGenesis = ExpectedGenesisHash;
        if (chain.ChainId == SimnetChainId)
        {
            expectedGenesis ??= SimnetGenesisHash;
        }
        else if (string.IsNullOrWhiteSpace(expectedGenesis))
        {
            throw new ArgumentException("A non-simnet chain requires an explicit expected genesis hash.", nameof(chain));
        }

        if (chain.GenesisHash != expectedGenesis)
        {
            throw new ArgumentException("The chain genesis hash does not match the configured binding.", nameof(chain));
        }
    }
}
