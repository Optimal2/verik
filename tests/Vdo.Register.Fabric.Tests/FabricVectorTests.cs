// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text.Json;
using Vdo.Register.Abstractions;

namespace Vdo.Register.Fabric.Tests;

[Trait("KraverFabricSim", "true")]
public sealed class FabricVectorTests
{
    [Fact]
    public async Task Receipt_matches_committed_v1_profile_vector()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "test-vectors", "registers", "fabric", "receipt-profile-v1.json");
        using JsonDocument vector = JsonDocument.Parse(await File.ReadAllBytesAsync(path));
        using var environment = new FabricTestEnvironment();
        var issue = environment.Fixture().Issue("profile-vector");
        CommitResult result = await environment.Register.Issue(issue);

        string[] expected = vector.RootElement.GetProperty("required_details").EnumerateArray()
            .Select(item => item.GetString()!).Order(StringComparer.Ordinal).ToArray();
        string[] actual = result.Receipt.Details.EnumerateObject().Select(item => item.Name).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(expected, actual);
        Assert.Equal(vector.RootElement.GetProperty("required_validation_code").GetString(),
            result.Receipt.Details.GetProperty("validation_code").GetString());
        Assert.Equal(FabricReceiptVerifier.VerifiedGuarantee, vector.RootElement.GetProperty("verified_guarantee").GetString());
        Assert.True(FabricReceiptVerifier.Verify(result.Receipt, environment.TrustArchive()));
    }
}
