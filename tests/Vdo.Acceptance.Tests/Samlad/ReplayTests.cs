// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

namespace Vdo.Acceptance.Tests.Samlad;

public sealed class ReplayTests(SamladPostgreSqlClusterFixture fixture) : IClassFixture<SamladPostgreSqlClusterFixture>
{
    [PostgreSqlFact]
    [Trait("KraverPostgres", "true")]
    [Trait("Acceptansrad", "A-REPLAY")]
    public async Task AReplayCanonicalExportTwiceInTwoEmptyPostgreSqlDatabasesIsIdentical()
    {
        await ReplayAndRestoreTests.RunReplayComparisonAsync("a-replay", fixture.Cluster);
    }

    [PostgreSqlFact]
    [Trait("KraverPostgres", "true")]
    [Trait("Acceptansrad", "P11-REPLAY")]
    public async Task P11ReplayTwoEmptyEnvironmentsHashIdenticalResultsAndInvalidBranchErrors()
    {
        await ReplayAndRestoreTests.RunReplayComparisonAsync("p11-replay", fixture.Cluster);
    }
}
