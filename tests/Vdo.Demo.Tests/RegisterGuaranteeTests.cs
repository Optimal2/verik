// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace Vdo.Demo.Tests;

public sealed class RegisterGuaranteeTests
{
    [Fact]
    public void Demo_guarantees_match_every_english_overview_table_row()
    {
        var source = RepositoryFile("src", "Vdo.Demo", "wwwroot", "i18n.js");
        var englishBlock = Regex.Match(source, @"en: Object\.freeze\(\{(?<body>.*?)\}\),", RegexOptions.Singleline);
        Assert.True(englishBlock.Success);
        var strings = Regex.Matches(englishBlock.Groups["body"].Value,
            "\"(?<key>guarantees\\.[^\"]+)\"\\s*:\\s*(?<value>\"(?:\\\\.|[^\"\\\\])*\")\\s*,")
            .ToDictionary(
                match => match.Groups["key"].Value,
                match => JsonSerializer.Deserialize<string>(match.Groups["value"].Value)!,
                StringComparer.Ordinal);

        var overview = RepositoryFile("docs", "en", "overview.md");
        var rows = Regex.Matches(overview,
            @"^\| \*\*(?<adapter>Memory|PostgreSQL|ScooterCoin|Fabric)\*\* \| (?<proves>[^|]+) \| (?<doesNotProve>[^|]+) \|$",
            RegexOptions.Multiline);
        Assert.Equal(4, rows.Count);
        foreach (Match row in rows)
        {
            var adapter = row.Groups["adapter"].Value.ToLowerInvariant();
            Assert.Equal(row.Groups["proves"].Value.Trim(), strings[$"guarantees.{adapter}.proves"]);
            Assert.Equal(row.Groups["doesNotProve"].Value.Trim(), strings[$"guarantees.{adapter}.doesNotProve"]);
        }
    }

    [Fact]
    public async Task Receipt_and_simulator_controls_are_same_origin_and_covered_by_static_markup()
    {
        await using var demo = new DemoFixture();
        var html = await demo.Client.GetStringAsync("/");
        var javascript = await demo.Client.GetStringAsync("/demo.js");
        Assert.Contains("id=\"adapter-select\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"receipt-raw\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"mine-button\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"reorganise-button\"", html, StringComparison.Ordinal);
        Assert.Contains("post(\"/demo/api/adapter\"", javascript, StringComparison.Ordinal);
        Assert.Contains("post(\"/demo/api/scootercoin/mine\")", javascript, StringComparison.Ordinal);
        Assert.Contains("post(\"/demo/api/scootercoin/reorganise\")", javascript, StringComparison.Ordinal);
    }

    private static string RepositoryFile(params string[] parts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Vdo.slnx")))
        {
            directory = directory.Parent;
        }

        var root = directory?.FullName ?? throw new DirectoryNotFoundException("Repository root was not found.");
        return File.ReadAllText(Path.Combine([root, .. parts]));
    }
}
