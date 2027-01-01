// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text.RegularExpressions;
using Vdo.Crypto;
using Vdo.Register.Fabric;

namespace Vdo.Cli.Tests;

public sealed partial class LanguageTests
{
    public static IEnumerable<object[]> Modes() => CliRunner.Modes();

    [Fact]
    public void Every_resource_has_both_languages_and_every_stable_error_code_has_a_description()
    {
        Assert.NotEmpty(CliText.Entries);
        foreach (var (key, translations) in CliText.Entries)
        {
            Assert.Equal(2, translations.Count);
            Assert.False(string.IsNullOrWhiteSpace(Assert.Contains(CliLanguage.Swedish, translations)));
            Assert.False(string.IsNullOrWhiteSpace(Assert.Contains(CliLanguage.English, translations)));
        }

        foreach (var errorCode in CliText.StableErrorCodes())
        {
            var key = "error." + errorCode;
            Assert.True(CliText.Entries.ContainsKey(key), $"Missing CLI translations for {key}.");
        }

        Assert.Equal(
            FabricReceiptVerifier.VerifiedGuarantee,
            CliText.Get(CliLanguage.Swedish, "fabric.verified_guarantee"));
    }

    [Fact]
    public void Human_output_contains_resource_keys_not_new_user_facing_string_literals()
    {
        var reportPath = Path.Combine(TestPaths.RepositoryRoot, "src", "Vdo.Cli", "VerificationReport.cs");
        var source = File.ReadAllText(reportPath);
        var start = source.IndexOf("private void WriteHuman", StringComparison.Ordinal);
        var end = source.IndexOf("private static void WriteLabel", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "The human-output method boundary could not be audited.");
        var humanOutput = source[start..end];
        foreach (Match match in Regex.Matches(humanOutput, "\"(?:[^\"\\\\]|\\\\.)*\""))
        {
            var literal = match.Value[1..^1];
            var allowed = literal == "D" || Regex.IsMatch(literal, "^[a-z]+(?:\\.[a-z_]+)+$");
            Assert.True(allowed, $"User-facing literal outside CliText.cs: {match.Value}");
        }

        foreach (var path in Directory.GetFiles(Path.Combine(TestPaths.RepositoryRoot, "src", "Vdo.Cli"), "*.cs"))
        {
            if (Path.GetFileName(path) == "CliText.cs")
            {
                continue;
            }

            var text = File.ReadAllText(path);
            Assert.DoesNotMatch(RegexPattern.DirectOutputLiteral(), text);
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task Flag_environment_and_default_follow_the_documented_precedence(ExecutionMode mode)
    {
        var swedishDefault = await VerifyHumanAsync(mode);
        var swedishEnvironment = await VerifyHumanAsync(mode, environmentLanguage: "sv");
        var englishEnvironment = await VerifyHumanAsync(mode, environmentLanguage: "en");
        var englishFlagWins = await VerifyHumanAsync(mode, "en", "sv");
        var swedishFlagWins = await VerifyHumanAsync(mode, "sv", "en");

        AssertSwedish(swedishDefault);
        AssertSwedish(swedishEnvironment);
        AssertEnglish(englishEnvironment);
        AssertEnglish(englishFlagWins);
        AssertSwedish(swedishFlagWins);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task English_failures_keep_the_stable_error_code_and_exit_code(ExecutionMode mode)
    {
        using var temporary = new TemporaryTestDirectory();
        var result = await CliRunner.RunAsync(
            mode,
            ["verify", temporary.File("missing.json"), "--trust", TestPaths.Vector("trust-archive.json"), "--lang", "en"]);

        Assert.Equal(3, result.ExitCode);
        Assert.Contains("Result: INVALID", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("Error code: input_unavailable", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("Description: A specified file is missing or cannot be read.", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("The current register state has not been checked.", result.StandardOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("Felkod:", result.StandardOutput, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task Invalid_or_duplicate_language_settings_are_invalid_arguments(ExecutionMode mode)
    {
        var baseArguments = new List<string>
        {
            "verify", TestPaths.Vector("active.vdo-proof.json"), "--trust", TestPaths.Vector("trust-archive.json"), "--json",
        };
        var unsupportedFlag = await CliRunner.RunAsync(mode, baseArguments.Concat(["--lang", "de"]));
        var duplicateFlag = await CliRunner.RunAsync(mode, baseArguments.Concat(["--lang", "en", "--lang", "sv"]));
        var unsupportedEnvironment = await CliRunner.RunAsync(
            mode,
            baseArguments,
            new Dictionary<string, string> { ["VDO_LANG"] = "de" });

        foreach (var result in new[] { unsupportedFlag, duplicateFlag, unsupportedEnvironment })
        {
            Assert.Equal(2, result.ExitCode);
            Assert.Equal("invalid_arguments", result.ErrorCode);
            Assert.Equal("INVALID", result.Json.GetProperty("result").GetString());
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task Verify_json_is_byte_identical_in_both_languages_for_success_and_failure(ExecutionMode mode)
    {
        var successArguments = new List<string>
        {
            "verify", TestPaths.Vector("active.vdo-proof.json"), "--trust", TestPaths.Vector("trust-archive.json"), "--json",
        };
        var successDefault = await CliRunner.RunAsync(mode, successArguments);
        var successEnglish = await CliRunner.RunAsync(mode, successArguments.Concat(["--lang", "en"]));
        var successSwedishEnvironment = await CliRunner.RunAsync(
            mode,
            successArguments.Concat(["--lang", "sv"]),
            new Dictionary<string, string> { ["VDO_LANG"] = "en" });
        Assert.Equal(0, successDefault.ExitCode);
        Assert.Equal(successDefault.StandardOutput, successEnglish.StandardOutput);
        Assert.Equal(successDefault.StandardOutput, successSwedishEnvironment.StandardOutput);

        using var temporary = new TemporaryTestDirectory();
        var failureArguments = new List<string>
        {
            "verify", temporary.File("missing.json"), "--trust", TestPaths.Vector("trust-archive.json"), "--json",
        };
        var failureDefault = await CliRunner.RunAsync(mode, failureArguments);
        var failureEnglish = await CliRunner.RunAsync(mode, failureArguments.Concat(["--lang", "en"]));
        var failureSwedishEnvironment = await CliRunner.RunAsync(
            mode,
            failureArguments.Concat(["--lang", "sv"]),
            new Dictionary<string, string> { ["VDO_LANG"] = "en" });
        Assert.Equal(3, failureDefault.ExitCode);
        Assert.Equal(failureDefault.StandardOutput, failureEnglish.StandardOutput);
        Assert.Equal(failureDefault.StandardOutput, failureSwedishEnvironment.StandardOutput);

        var invalidDefault = await CliRunner.RunAsync(mode, ["verify", "only-a-proof.json", "--json"]);
        var invalidEnglish = await CliRunner.RunAsync(mode, ["verify", "only-a-proof.json", "--json", "--lang", "en"]);
        Assert.Equal(2, invalidDefault.ExitCode);
        Assert.Equal(invalidDefault.StandardOutput, invalidEnglish.StandardOutput);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task Trust_entry_json_is_byte_identical_in_both_languages(ExecutionMode mode)
    {
        var scenario = RotationVectorGenerator.Create();
        var publicKey = scenario.Keys.IssuerNew.Public;
        var arguments = new List<string>
        {
            "trust-entry",
            "--public-key", publicKey.PublicKey,
            "--suite", publicKey.Suite,
            "--role", VdoTrustRoles.Issuer,
            "--network", RotationVectorGenerator.Network,
            "--valid-from", "2026-01-01T00:00:00.000Z",
            "--valid-to", "2027-01-01T00:00:00.000Z",
        };
        var defaultResult = await CliRunner.RunAsync(mode, arguments);
        var english = await CliRunner.RunAsync(mode, arguments.Concat(["--lang", "en"]));
        var swedish = await CliRunner.RunAsync(
            mode,
            arguments.Concat(["--lang", "sv"]),
            new Dictionary<string, string> { ["VDO_LANG"] = "en" });

        Assert.Equal(0, defaultResult.ExitCode);
        Assert.Equal(defaultResult.StandardOutput, english.StandardOutput);
        Assert.Equal(defaultResult.StandardOutput, swedish.StandardOutput);
    }

    private static Task<CliRunResult> VerifyHumanAsync(
        ExecutionMode mode,
        string? flagLanguage = null,
        string? environmentLanguage = null)
    {
        var arguments = new List<string>
        {
            "verify", TestPaths.Vector("active.vdo-proof.json"), "--trust", TestPaths.Vector("trust-archive.json"),
        };
        if (flagLanguage is not null)
        {
            arguments.Add("--lang");
            arguments.Add(flagLanguage);
        }

        var environment = environmentLanguage is null
            ? null
            : new Dictionary<string, string> { ["VDO_LANG"] = environmentLanguage };
        return CliRunner.RunAsync(mode, arguments, environment);
    }

    private static void AssertEnglish(CliRunResult result)
    {
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Result: VALID_AS_EXPORTED", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("Description:", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("Object ID:", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("State at export: active", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("Head sequence: 1", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("Head event hash:", result.StandardOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("Resultat:", result.StandardOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("Beskrivning:", result.StandardOutput, StringComparison.Ordinal);
    }

    private static void AssertSwedish(CliRunResult result)
    {
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Resultat: VALID_AS_EXPORTED", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("Beskrivning:", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("Objekt-ID:", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("Tillstånd vid exporten: active", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("Huvudsekvens: 1", result.StandardOutput, StringComparison.Ordinal);
    }

    private static partial class RegexPattern
    {
        [GeneratedRegex("output\\.WriteLine\\(\\s*\\$?@?\"", RegexOptions.CultureInvariant)]
        internal static partial Regex DirectOutputLiteral();
    }
}
