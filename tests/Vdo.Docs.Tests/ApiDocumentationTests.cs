// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Vdo.Service;

namespace Vdo.Docs.Tests;

public sealed class ApiDocumentationTests
{
    [Fact]
    public async Task Every_actual_route_has_a_complete_reference_section()
    {
        using var directory = new TemporaryDirectory("api-routes");
        var application = ServiceApplication.Create([
            "--environment", "Development",
            "--dev-keys",
            "--Development:KeyDirectory", directory.Path,
            "--Register:Adapter", "memory",
            "--urls", "http://127.0.0.1:0",
        ]);
        await using (application)
        {
            var actual = ((IEndpointRouteBuilder)application).DataSources
                .SelectMany(source => source.Endpoints)
                .OfType<RouteEndpoint>()
                .SelectMany(endpoint => endpoint.Metadata.GetRequiredMetadata<HttpMethodMetadata>().HttpMethods
                    .Select(method => method + " " + endpoint.RoutePattern.RawText))
                .Order(StringComparer.Ordinal)
                .ToArray();
            var markdown = File.ReadAllText(RepositoryFiles.Path("docs", "en", "api.md"));
            var matches = Regex.Matches(
                markdown,
                @"<!--\s*vdo-api-route:\s*(?<method>GET|POST)\s+(?<path>/[^ ]+)\s*-->");
            var documented = matches.Select(match => match.Groups["method"].Value + " " + match.Groups["path"].Value)
                .Order(StringComparer.Ordinal)
                .ToArray();

            Assert.Equal(actual, documented);
            Assert.NotEmpty(documented);
            for (var index = 0; index < matches.Count; index++)
            {
                var start = matches[index].Index;
                var end = index + 1 < matches.Count ? matches[index + 1].Index : markdown.Length;
                var section = markdown[start..end];
                Assert.Contains("**Request schema:**", section, StringComparison.Ordinal);
                Assert.Contains("**Response schema:**", section, StringComparison.Ordinal);
                Assert.Contains("**Status codes:**", section, StringComparison.Ordinal);
                Assert.Contains("**Error codes:**", section, StringComparison.Ordinal);
            }
        }
    }
}
