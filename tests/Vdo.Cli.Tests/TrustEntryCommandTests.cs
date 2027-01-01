// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text.Json;
using Vdo.Core;
using Vdo.Crypto;

namespace Vdo.Cli.Tests;

public sealed class TrustEntryCommandTests
{
    public static IEnumerable<object[]> Modes() => CliRunner.Modes();

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task Trust_entry_is_derived_offline_from_explicit_public_material(ExecutionMode mode)
    {
        var scenario = RotationVectorGenerator.Create();
        var publicKey = scenario.Keys.IssuerNew.Public;
        var result = await CliRunner.RunAsync(mode,
        [
            "trust-entry",
            "--public-key", publicKey.PublicKey,
            "--suite", publicKey.Suite,
            "--role", VdoTrustRoles.Issuer,
            "--network", RotationVectorGenerator.Network,
            "--valid-from", "2026-01-01T00:00:00.000Z",
            "--valid-to", "2027-01-01T00:00:00.000Z",
        ]);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(string.Empty, result.StandardError);
        using var document = JsonDocument.Parse(result.StandardOutput);
        var entry = document.RootElement;
        Assert.Equal(publicKey.KeyId, entry.GetProperty("key_id").GetString());
        Assert.Equal(publicKey.PublicKey, entry.GetProperty("public_key").GetString());
        Assert.Equal(VdoTrustRoles.Issuer, entry.GetProperty("role").GetString());
        Assert.Equal(JsonValueKind.Null, entry.GetProperty("successor").ValueKind);
        Assert.False(entry.TryGetProperty("compromised_from", out _));
        Assert.DoesNotContain("private", result.StandardOutput, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task Trust_entry_rejects_missing_arguments_and_invalid_period(ExecutionMode mode)
    {
        var scenario = RotationVectorGenerator.Create();
        var publicKey = scenario.Keys.IssuerNew.Public;
        var missing = await CliRunner.RunAsync(mode, ["trust-entry", "--public-key", publicKey.PublicKey, "--json"]);
        var invalidPeriod = await CliRunner.RunAsync(mode,
        [
            "trust-entry",
            "--public-key", publicKey.PublicKey,
            "--suite", publicKey.Suite,
            "--role", VdoTrustRoles.Issuer,
            "--network", RotationVectorGenerator.Network,
            "--valid-from", "2027-01-01T00:00:00.000Z",
            "--valid-to", "2026-01-01T00:00:00.000Z",
        ]);

        Assert.Equal(2, missing.ExitCode);
        Assert.Equal("invalid_arguments", missing.ErrorCode);
        Assert.Equal(10, invalidPeriod.ExitCode);
        Assert.Contains("Felkod: invalid_object", invalidPeriod.StandardOutput, StringComparison.Ordinal);
    }
}
