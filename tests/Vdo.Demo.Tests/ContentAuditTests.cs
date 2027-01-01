// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace Vdo.Demo.Tests;

public sealed class ContentAuditTests
{
    [Fact]
    public async Task Served_ui_and_real_demo_data_contain_no_external_calls_private_keys_or_customer_data()
    {
        await using var demo = new DemoFixture();
        var html = await demo.Client.GetStringAsync("/");
        var javascript = await demo.Client.GetStringAsync("/demo.js");
        var translations = await demo.Client.GetStringAsync("/i18n.js");
        var css = await demo.Client.GetStringAsync("/demo.css");
        var issue = await demo.IssueAsync();
        var transfer = await demo.TransferAsync();
        var export = await demo.ExportAsync();
        var tamper = await demo.PostAsync("/demo/api/tamper");
        var state = await demo.StateAsync();
        var servedContent = new Dictionary<string, string>
        {
            ["index.html"] = html,
            ["demo.js"] = javascript,
            ["i18n.js"] = translations,
            ["demo.css"] = css,
            ["state.json"] = state.ToString(),
            ["issue.json"] = issue.ToString(),
            ["transfer.json"] = transfer.ToString(),
            ["export.json"] = export.ToString(),
            ["tamper.json"] = tamper.Body.ToString(),
        };
        foreach (var (name, text) in servedContent)
        {
            Assert.DoesNotContain("http://", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("https://", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("private_key", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("privateKey", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotMatch(EmailPattern(), text);
            Assert.DoesNotMatch(PersonalNumberPattern(), text);
            Assert.DoesNotMatch(OrganisationPattern(), text);
            foreach (var forbidden in ForbiddenTermPatterns)
            {
                Assert.DoesNotMatch(forbidden, text);
            }
        }

        var labels = state.GetProperty("identities").EnumerateArray().Select(identity => identity.GetProperty("label").GetString()).ToArray();
        Assert.Contains("Utfärdare Demo AB", labels);
        Assert.Contains("Alice", labels);
        Assert.Contains("Bob", labels);
        Assert.Contains("Carol", labels);
        Assert.Contains("public_key", state.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("mock-api", html + javascript, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Browser_transport_is_same_origin_loopback_and_has_no_alternate_network_channels()
    {
        await using var demo = new DemoFixture();
        var javascript = await demo.Client.GetStringAsync("/demo.js");
        Assert.Contains("path.startsWith(\"/demo/\")", javascript, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(javascript, "\\bfetch\\s*\\("));
        Assert.DoesNotContain("XMLHttpRequest", javascript, StringComparison.Ordinal);
        Assert.DoesNotContain("WebSocket", javascript, StringComparison.Ordinal);
        Assert.DoesNotContain("EventSource", javascript, StringComparison.Ordinal);
        Assert.DoesNotContain("sendBeacon", javascript, StringComparison.Ordinal);
        using var response = await demo.Client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var csp = response.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("default-src 'self'", csp, StringComparison.Ordinal);
        Assert.Contains("connect-src 'self'", csp, StringComparison.Ordinal);
        Assert.Contains("object-src 'none'", csp, StringComparison.Ordinal);
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal(HttpStatusCode.NotFound, (await demo.GetAsync("/mock-api.js")).Status);
        Assert.False(File.Exists(Path.Combine(RepositoryRoot(), "src", "Vdo.Demo", "wwwroot", "mock-api.js")));
        Assert.False(Directory.Exists(Path.Combine(RepositoryRoot(), "src", "Vdo.Demo", "wwwroot-proto")));
    }

    [Fact]
    public async Task Static_design_is_accessible_responsive_and_offline_without_framework_or_cdn()
    {
        await using var demo = new DemoFixture();
        var html = await demo.Client.GetStringAsync("/");
        var css = await demo.Client.GetStringAsync("/demo.css");
        Assert.Contains("<html lang=\"en\">", html, StringComparison.Ordinal);
        Assert.Contains("class=\"skip-link\"", html, StringComparison.Ordinal);
        Assert.Contains("aria-live=\"polite\"", html, StringComparison.Ordinal);
        Assert.Contains("Step 5", html, StringComparison.Ordinal);
        Assert.Contains("Revoke", html, StringComparison.Ordinal);
        Assert.Contains("data-language=\"en\"", html, StringComparison.Ordinal);
        Assert.Contains("data-language=\"sv\"", html, StringComparison.Ordinal);
        Assert.Equal(2, Regex.Count(html, "aria-pressed="));
        Assert.Equal(7, Regex.Count(html, "<summary data-i18n=\"technical.show\">Show technical details</summary>"));
        Assert.Contains("id=\"sql-anchoring\"", html, StringComparison.Ordinal);
        Assert.DoesNotMatch(new Regex("<script(?![^>]*\\bsrc=)", RegexOptions.IgnoreCase), html);
        Assert.DoesNotContain("integrity=", html, StringComparison.Ordinal);
        Assert.Contains(":focus-visible", css, StringComparison.Ordinal);
        Assert.Contains("prefers-color-scheme: dark", css, StringComparison.Ordinal);
        Assert.Contains("prefers-reduced-motion: reduce", css, StringComparison.Ordinal);
        Assert.Contains("@media (max-width: 25rem)", css, StringComparison.Ordinal);
        Assert.Contains("min-width: 0", css, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Every_guided_write_export_race_and_revoke_exposes_raw_request_response_json()
    {
        await using var demo = new DemoFixture();
        var issue = await demo.IssueAsync();
        var transfer = await demo.TransferAsync();
        var export = await demo.ExportAsync();
        var race = await demo.PostAsync("/demo/api/race");
        var revoke = await demo.PostAsync("/demo/api/revoke");
        foreach (var action in new[] { issue, transfer, export, race.Body, revoke.Body })
        {
            var exchanges = action.GetProperty("technical").EnumerateArray().ToArray();
            Assert.NotEmpty(exchanges);
            foreach (var exchange in exchanges)
            {
                Assert.False(string.IsNullOrWhiteSpace(exchange.GetProperty("method").GetString()));
                Assert.StartsWith("/v1/", exchange.GetProperty("path").GetString(), StringComparison.Ordinal);
                Assert.True(exchange.GetProperty("status").GetInt32() >= 200);
                Assert.NotEqual(JsonValueKind.Undefined, exchange.GetProperty("response").ValueKind);
            }
        }
    }

    [Fact]
    public void Demo_refuses_non_loopback_binding_and_unknown_register_adapter()
    {
        var binding = Assert.Throws<ArgumentException>(() => DemoApplication.Create(["--Demo:Url", "http://0.0.0.0:5090"]));
        Assert.Contains("loopback", binding.Message, StringComparison.Ordinal);
        var adapter = Assert.Throws<ArgumentException>(() => DemoApplication.Create(["--register", "unknown"]));
        Assert.Contains("memory, postgresql, scootercoin or fabric", adapter.Message, StringComparison.Ordinal);
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Vdo.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new DirectoryNotFoundException("Repository root was not found.");
    }

    private static Regex EmailPattern() => new("[A-Z0-9._%+-]+@[A-Z0-9.-]+\\.[A-Z]{2,}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static Regex PersonalNumberPattern() => new("\\b(?:18|19|20)?\\d{6}-?\\d{4}\\b", RegexOptions.CultureInvariant);

    [Fact]
    public void Forbidden_term_pattern_matches_standalone_terms_only()
    {
        var pattern = StandaloneTermPattern("ExampleCustomer");
        Assert.Matches(pattern, "issued for examplecustomer, region west");
        Assert.Matches(pattern, "\"ExampleCustomer\"");
        // Random base64url key material can spell the letters by chance; that is not a match.
        Assert.DoesNotMatch(pattern, "q3ExampleCustomer_9f");
        Assert.DoesNotMatch(pattern, "ExampleCustomer-a1");
    }

    // Built-in terms are synthetic. Real names that must never be served (for example customer names)
    // are supplied outside the repository through VERIK_FORBIDDEN_TERMS, separated by semicolons.
    private static readonly Regex[] ForbiddenTermPatterns =
        new[] { "ExampleCustomer", "example-customer.invalid" }
            .Concat((Environment.GetEnvironmentVariable("VERIK_FORBIDDEN_TERMS") ?? string.Empty)
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(StandaloneTermPattern)
            .ToArray();

    // Standalone token only: the term must not be embedded in a longer base64url-like token.
    private static Regex StandaloneTermPattern(string term) =>
        new("(?<![A-Za-z0-9_-])" + Regex.Escape(term) + "(?![A-Za-z0-9_-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static Regex OrganisationPattern() => new("\\bOptimal2\\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
