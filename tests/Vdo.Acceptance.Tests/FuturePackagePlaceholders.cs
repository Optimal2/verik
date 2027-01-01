// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

namespace Vdo.Acceptance.Tests;

public sealed class FuturePackagePlaceholders
{
    [Fact(Skip = "P09: ScooterCoin-simulatorns reorg- och återställningsacceptans kopplas in här när paketet finns på main.")]
    [Trait("KraverScooterCoinSim", "true")]
    public void ScooterCoinReorgAcceptanceIsOwnedByP09()
    {
    }
}
