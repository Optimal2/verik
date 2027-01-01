// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

namespace Vdo.Acceptance.Tests.Samlad;

public sealed class SkippedRows
{
    [Fact(Skip = "Live ScooterCoin node is intentionally not used by P11; the acceptance gate permits only the in-process scootercoin-simnet simulator.")]
    [Trait("KraverScooterCoinLive", "true")]
    [Trait("Acceptansrad", "LIVE-SCOOTERCOIN-NODE")]
    public void LiveScooterCoinNodeIsOutsideTheSyntheticAcceptanceGate()
    {
    }
}
