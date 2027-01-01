// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using Vdo.Cli;
using Vdo.Service.Tests;

namespace Vdo.Acceptance.Tests.Samlad;

public sealed class VersionAndAuditTests
{
    [Fact]
    [Trait("Acceptansrad", "A-VERSION")]
    public async Task AVersionOlderRealCliRejectsProofV2Fixture()
    {
        await AssertNextVersionRejectedAsync();
    }

    [Fact]
    [Trait("Acceptansrad", "P11-VERSION")]
    public async Task P11VersionNextFormatHasNoPartialAcceptance()
    {
        await AssertNextVersionRejectedAsync();
    }

    [Fact]
    [Trait("Acceptansrad", "P11-AUDIT")]
    public async Task P11AuditRealOperationsLogsAndEffectiveConfigurationAreLoopbackAndSynthetic()
    {
        await using var service = await SamladServiceHarness.StartAsync("memory");
        var flow = await SamladServiceFlow.IssueAndTransferAsync(service, "p11-audit");
        var proof = await service.ProofBytesAsync(flow.Issue.Object.ObjectId);
        await service.StopAsync();
        var verified = await service.VerifyOfflineAsync(proof, "p11-audit");
        Assert.Equal(0, verified.ExitCode);

        var repositoryRoot = FindRepositoryRoot();
        var files = new List<string>
        {
            service.OperationLogPath,
            service.EffectiveConfigurationPath,
        };
        var results = Path.Combine(repositoryRoot, "artifacts", "local-ci", "test-results");
        if (Directory.Exists(results))
        {
            files.AddRange(Directory.GetFiles(results, "*.trx"));
        }
        foreach (var directory in new[]
                 {
                     Path.Combine(repositoryRoot, "src", "Vdo.Service"),
                     Path.Combine(repositoryRoot, "deploy", "local"),
                 })
        {
            if (Directory.Exists(directory))
            {
                files.AddRange(Directory.GetFiles(directory, "appsettings*.json", SearchOption.AllDirectories)
                    .Where(path => !IsBuildOutput(path)));
                files.AddRange(Directory.GetFiles(directory, "*.json", SearchOption.AllDirectories)
                    .Where(path => !IsBuildOutput(path) &&
                                   (Path.GetFileName(path).StartsWith("appsettings", StringComparison.OrdinalIgnoreCase) ||
                                    path.StartsWith(Path.Combine(repositoryRoot, "deploy", "local"), StringComparison.Ordinal))));
            }
        }

        var rulesPath = Path.Combine(repositoryRoot, "test-vectors", "acceptance", "audit-rules.json");
        var rules = JsonSerializer.Deserialize<AuditRules>(await File.ReadAllBytesAsync(rulesPath), JsonOptions)
            ?? throw new JsonException("The acceptance audit rules are empty.");
        var endpointPattern = new Regex("https?://[^\\s<>\"']+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        var hostPattern = new Regex(@"(?im)\bHost\s*=\s*([^;\s]+)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        var forbiddenPattern = new Regex(rules.ForbiddenPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        Assert.True(files.Distinct(StringComparer.Ordinal).Count() >= 2);
        foreach (var file in files.Distinct(StringComparer.Ordinal))
        {
            var text = await ReadLogTextAsync(file);
            Assert.DoesNotMatch(forbiddenPattern, text);
            foreach (Match match in endpointPattern.Matches(text))
            {
                var candidate = match.Value.TrimEnd('.', ',', ';', ')');
                Assert.True(Uri.TryCreate(candidate, UriKind.Absolute, out var endpoint), $"Invalid logged endpoint in {file}: {candidate}");
                Assert.True(endpoint.IsLoopback, $"Non-loopback endpoint in {file}: {endpoint}");
                Assert.DoesNotContain(endpoint.Port, rules.ForbiddenPorts);
            }
            foreach (Match match in hostPattern.Matches(text))
            {
                var host = match.Groups[1].Value;
                Assert.True(host is "127.0.0.1" or "::1" or "localhost", $"Non-loopback database host in {file}: {host}");
            }
        }
    }

    private static async Task AssertNextVersionRejectedAsync()
    {
        var root = FindRepositoryRoot();
        var proof = Path.Combine(root, "test-vectors", "acceptance", "proof-v2.vdo-proof.json");
        var trust = Path.Combine(root, "test-vectors", "offline", "trust-archive.json");
        var result = await OfflineCliProcess.RunAsync(proof, trust);
        Assert.Equal(14, result.ExitCode);
        Assert.DoesNotContain("VALID_AS_EXPORTED", result.StandardOutput, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(result.StandardOutput);
        Assert.Equal("INVALID", document.RootElement.GetProperty("result").GetString());
        Assert.Equal(Vdo.Core.VdoErrorCodes.UnsupportedVersion, document.RootElement.GetProperty("error_code").GetString());
        Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("head_sequence").ValueKind);
        Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("object_id").ValueKind);
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Vdo.slnx")))
            {
                return directory.FullName;
            }
        }
        throw new DirectoryNotFoundException("Could not locate Vdo.slnx from the acceptance test output directory.");
    }

    private static bool IsBuildOutput(string path) => path
        .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries)
        .Any(segment => segment is "bin" or "obj");

    private static async Task<string> ReadLogTextAsync(string path)
    {
        var bytes = await File.ReadAllBytesAsync(path);
        if (!string.Equals(Path.GetExtension(path), ".trx", StringComparison.OrdinalIgnoreCase))
        {
            return Encoding.UTF8.GetString(bytes);
        }

        var document = new XmlDocument();
        using (var stream = new MemoryStream(bytes))
        {
            document.Load(stream);
        }
        return document.InnerText;
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private sealed record AuditRules(int[] ForbiddenPorts, string ForbiddenPattern);
}
