// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Vdo.Core;
using Vdo.Register.Abstractions;
using Xunit;

namespace Vdo.Demo.Tests;

public sealed class LanguageTests
{
    [Fact]
    public void Dictionaries_have_exactly_the_same_nonempty_keys_and_a_safe_fallback()
    {
        var source = ReadDemoFile("i18n.js");
        var english = ParseDictionary(source, "en");
        var swedish = ParseDictionary(source, "sv");
        Assert.NotEmpty(english);
        Assert.Equal(english.Keys.Order(StringComparer.Ordinal), swedish.Keys.Order(StringComparer.Ordinal));
        Assert.All(english, pair => Assert.False(string.IsNullOrWhiteSpace(pair.Value)));
        Assert.All(swedish, pair => Assert.False(string.IsNullOrWhiteSpace(pair.Value)));
        foreach (var pair in english)
        {
            Assert.DoesNotMatch("[åäöÅÄÖ]", pair.Value.Replace("Utfärdare Demo AB", string.Empty, StringComparison.Ordinal));
        }
        Assert.Contains("dictionaries[selected][key] || dictionaries[fallback][key]", source, StringComparison.Ordinal);
        Assert.Contains("Text unavailable.", source, StringComparison.Ordinal);
        Assert.Contains("Text saknas.", source, StringComparison.Ordinal);
        Assert.DoesNotContain("return key", source, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Every_html_javascript_and_backend_translation_key_exists()
    {
        await using var demo = new DemoFixture();
        var html = await demo.Client.GetStringAsync("/");
        var javascript = await demo.Client.GetStringAsync("/demo.js");
        var dictionaries = ParseDictionaries(await demo.Client.GetStringAsync("/i18n.js"));
        var keys = Regex.Matches(html, "data-i18n(?:-aria-label)?=\"(?<key>[^\"]+)\"")
            .Select(match => match.Groups["key"].Value)
            .Concat(Regex.Matches(javascript, "\\bt\\(\\s*\"(?<key>[^\"]+)\"")
                .Select(match => match.Groups["key"].Value))
            .Concat(Regex.Matches(ReadDemoSource("DemoRuntime.cs") + ReadDemoSource("DemoRuntime.Actions.cs") + ReadDemoSource("DemoRuntime.Adapters.cs"),
                "\"(?<key>(?:anchor|verification|receipt|adapter|guarantees)\\.[A-Za-z0-9]+)\"")
                .Select(match => match.Groups["key"].Value))
            .ToHashSet(StringComparer.Ordinal);
        Assert.NotEmpty(keys);
        foreach (var key in keys)
        {
            Assert.True(dictionaries["en"].ContainsKey(key), $"Missing English dictionary key: {key}");
            Assert.True(dictionaries["sv"].ContainsKey(key), $"Missing Swedish dictionary key: {key}");
        }
    }

    [Fact]
    public void Every_stable_service_and_offline_verifier_error_code_has_a_sentence_in_both_languages()
    {
        var dictionaries = ParseDictionaries(ReadDemoFile("i18n.js"));
        var codes = typeof(VdoErrorCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Concat(typeof(RegisterErrorCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
            .Where(field => field.IsLiteral && field.FieldType == typeof(string))
            .Select(field => (string)field.GetRawConstantValue()!)
            .Concat(Regex.Matches(ReadRepositoryFile("src", "Vdo.Cli", "CliErrorCodes.cs"),
                "internal const string [A-Za-z]+ = \"(?<code>[a-z_]+)\"")
                .Select(match => match.Groups["code"].Value))
            .ToHashSet(StringComparer.Ordinal);
        Assert.Contains("wrong_owner", codes);
        Assert.Contains("invalid_anchor_commitment", codes);
        Assert.Contains("invalid_arguments", codes);
        foreach (var code in codes)
        {
            var key = $"error.{code}";
            Assert.True(dictionaries["en"].TryGetValue(key, out var english) && !string.IsNullOrWhiteSpace(english),
                $"Missing English sentence for stable error code: {code}");
            Assert.True(dictionaries["sv"].TryGetValue(key, out var swedish) && !string.IsNullOrWhiteSpace(swedish),
                $"Missing Swedish sentence for stable error code: {code}");
        }
    }

    [Fact]
    public async Task English_page_has_no_swedish_diacritics_and_swedish_page_uses_swedish_strings()
    {
        await using var demo = new DemoFixture();
        var englishHtml = await demo.Client.GetStringAsync("/?lang=en");
        var swedishHtml = await demo.Client.GetStringAsync("/?lang=sv");
        var dictionaries = ParseDictionaries(await demo.Client.GetStringAsync("/i18n.js"));
        var renderedEnglish = LocalizeStaticHtml(englishHtml, "en", dictionaries["en"]);
        var renderedSwedish = LocalizeStaticHtml(swedishHtml, "sv", dictionaries["sv"]);
        var englishWithoutAllowedNames = Regex.Replace(renderedEnglish,
            "<div class=\"language-switch\".*?</div>", string.Empty, RegexOptions.Singleline)
            .Replace("Utfärdare Demo AB", string.Empty, StringComparison.Ordinal);
        Assert.DoesNotMatch("[åäöÅÄÖ]", englishWithoutAllowedNames);
        Assert.Contains("<html lang=\"en\">", renderedEnglish, StringComparison.Ordinal);
        Assert.Contains("Verifiable digital objects", renderedEnglish, StringComparison.Ordinal);
        Assert.Contains("simulated chain, not a real network", renderedEnglish, StringComparison.Ordinal);
        Assert.Contains("Alter the stored transfer recipient", renderedEnglish, StringComparison.Ordinal);
        Assert.Contains("<html lang=\"sv\">", renderedSwedish, StringComparison.Ordinal);
        Assert.Contains("Verifierbara digitala objekt", renderedSwedish, StringComparison.Ordinal);
        Assert.Contains("simulerad kedja, inte ett verkligt nätverk", renderedSwedish, StringComparison.Ordinal);
        Assert.Contains("Ändra den lagrade överlåtelsens mottagare", renderedSwedish, StringComparison.Ordinal);
        Assert.Contains("Återställ demon", renderedSwedish, StringComparison.Ordinal);
        Assert.Contains("Visa tekniskt", renderedSwedish, StringComparison.Ordinal);
    }

    [Fact]
    public void Default_language_pure_function_covers_query_storage_browser_languages_and_english_fallback()
    {
        var source = ReadDemoFile("i18n.js");
        Assert.Contains("normalizeChoice(queryLanguage) ?? normalizeChoice(storedLanguage)", source, StringComparison.Ordinal);
        Assert.Contains("if (explicit) return explicit", source, StringComparison.Ordinal);
        Assert.Contains("languages.some", source, StringComparison.Ordinal);
        Assert.Contains("? \"sv\" : \"en\"", source, StringComparison.Ordinal);
        Assert.Equal("^sv(?:-|$)", Regex.Match(source, "/(?<pattern>\\^sv\\(\\?:-\\|\\$\\))/i").Groups["pattern"].Value);
        var swedishLanguage = new Regex("^sv(?:-|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        Assert.Matches(swedishLanguage, "sv-SE");
        Assert.Matches(swedishLanguage, "SV");
        Assert.DoesNotMatch(swedishLanguage, "en-US");
        Assert.DoesNotMatch(swedishLanguage, "sven");
        Assert.Contains("queryLanguage: new URLSearchParams(window.location.search).get(\"lang\")", ReadDemoFile("demo.js"), StringComparison.Ordinal);
        Assert.Contains("storedLanguage: readStoredLanguage()", ReadDemoFile("demo.js"), StringComparison.Ordinal);
        Assert.Contains("preferredLanguages: navigator.languages", ReadDemoFile("demo.js"), StringComparison.Ordinal);
    }

    [Fact]
    public void Language_switch_persists_updates_accessibility_and_rerenders_without_reloading()
    {
        var javascript = ReadDemoFile("demo.js");
        Assert.Contains("window.localStorage.setItem(languageStorageKey, language)", javascript, StringComparison.Ordinal);
        Assert.Contains("document.documentElement.lang = currentLanguage", javascript, StringComparison.Ordinal);
        Assert.Contains("document.title = t(\"document.title\")", javascript, StringComparison.Ordinal);
        Assert.Contains("aria-pressed", javascript, StringComparison.Ordinal);
        Assert.Contains("for (const id of resultViews.keys()) renderResult(id)", javascript, StringComparison.Ordinal);
        Assert.Contains("for (const step of technicalViews.keys()) renderTechnical(step)", javascript, StringComparison.Ordinal);
        Assert.Contains("language.switched", ReadDemoFile("i18n.js"), StringComparison.Ordinal);
        Assert.DoesNotContain("location.reload", javascript, StringComparison.Ordinal);
        Assert.DoesNotContain("window.location.assign", javascript, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Verification_responses_contain_translation_keys_instead_of_backend_prose()
    {
        await using var demo = new DemoFixture();
        await demo.IssueAsync();
        await demo.TransferAsync();
        var exported = await demo.ExportAsync();
        var valid = exported.GetProperty("result").GetProperty("verification");
        Assert.Equal("verification.validMessage", valid.GetProperty("message").GetString());
        Assert.Equal("verification.currentState", valid.GetProperty("current_state_notice").GetString());
        Assert.Equal("verification.historical", valid.GetProperty("historical_notice").GetString());
        var tampered = await demo.PostAsync("/demo/api/tamper");
        var invalid = tampered.Body;
        var messageKey = invalid.GetProperty("message").GetString()!;
        var code = invalid.GetProperty("error_code").GetString();
        Assert.Equal($"error.{code}", messageKey);
        var dictionaries = ParseDictionaries(await demo.Client.GetStringAsync("/i18n.js"));
        Assert.True(dictionaries["en"].ContainsKey(messageKey));
        Assert.True(dictionaries["sv"].ContainsKey(messageKey));
    }

    [Fact]
    public void English_five_minute_script_is_linked_from_the_swedish_guide()
    {
        var swedish = ReadRepositoryFile("docs", "drift", "demonstration.md");
        var english = ReadRepositoryFile("docs", "drift", "demonstration.en.md");
        Assert.Contains("demonstration.en.md", swedish, StringComparison.Ordinal);
        Assert.Contains("Five-minute demo", english, StringComparison.Ordinal);
        Assert.Contains("VALID_AS_EXPORTED", english, StringComparison.Ordinal);
        Assert.Contains("client-validated transfer", english, StringComparison.Ordinal);
        Assert.Contains("not approval for continued use", english, StringComparison.Ordinal);
    }

    private static Dictionary<string, Dictionary<string, string>> ParseDictionaries(string source) => new(StringComparer.Ordinal)
    {
        ["en"] = ParseDictionary(source, "en"),
        ["sv"] = ParseDictionary(source, "sv"),
    };

    private static Dictionary<string, string> ParseDictionary(string source, string language)
    {
        var block = Regex.Match(source, $@"{language}: Object\.freeze\(\{{(?<body>.*?)\}}\),", RegexOptions.Singleline);
        Assert.True(block.Success, $"Dictionary block not found: {language}");
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match match in Regex.Matches(block.Groups["body"].Value,
            "\"(?<key>[^\"]+)\"\\s*:\\s*(?<value>\"(?:\\\\.|[^\"\\\\])*\")\\s*,"))
        {
            var key = match.Groups["key"].Value;
            var value = JsonSerializer.Deserialize<string>(match.Groups["value"].Value) ?? throw new JsonException($"Null dictionary value: {key}");
            Assert.True(result.TryAdd(key, value), $"Duplicate key in {language}: {key}");
        }
        return result;
    }

    private static string LocalizeStaticHtml(string html, string language, Dictionary<string, string> dictionary)
    {
        var localized = Regex.Replace(html, "<title>.*?</title>", $"<title>{dictionary["document.title"]}</title>", RegexOptions.Singleline);
        localized = Regex.Replace(localized,
            "(?<open><(?<tag>[a-z0-9]+)\\b[^>]*data-i18n=\"(?<key>[^\"]+)\"[^>]*>)(?<body>.*?)(?<close></\\k<tag>>)",
            match => match.Groups["open"].Value + dictionary[match.Groups["key"].Value] + match.Groups["close"].Value,
            RegexOptions.Singleline);
        return localized.Replace("<html lang=\"en\">", $"<html lang=\"{language}\">", StringComparison.Ordinal);
    }

    private static string ReadDemoFile(string name) => ReadRepositoryFile("src", "Vdo.Demo", "wwwroot", name);

    private static string ReadDemoSource(string name) => ReadRepositoryFile("src", "Vdo.Demo", name);

    private static string ReadRepositoryFile(params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] {RepositoryRoot()}.Concat(parts).ToArray()));

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Vdo.slnx")))
        {
            directory = directory.Parent;
        }
        return directory?.FullName ?? throw new DirectoryNotFoundException("Repository root was not found.");
    }
}
