// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text.RegularExpressions;
using Vdo.Cli;
using Xunit;

namespace Vdo.Demo.Tests;

public sealed class EnglishDocumentationTests
{
    private static readonly string[] Guides = ["overview.md", "scootercoin.md", "demo.md", "sql-anchoring.md", "threat-model.md", "keys.md", "tutorial.md", "api.md"];

    [Fact]
    public void English_guides_exist_and_every_relative_markdown_link_resolves()
    {
        foreach (var guide in Guides)
        {
            AssertRelativeMarkdownLinksResolve($"docs/en/{guide}");
        }
    }

    [Fact]
    public void English_readme_exists_and_every_relative_markdown_link_resolves()
    {
        AssertRelativeMarkdownLinksResolve("README.md");
    }

    [Fact]
    public void English_readme_cli_examples_use_real_commands_and_options()
    {
        var markdown = File.ReadAllText(RepositoryPath("README.md"));
        var commandLines = Regex.Matches(
                markdown,
                @"(?m)^dotnet run --project src/Vdo\.Cli/Vdo\.Cli\.csproj --configuration Release -- (?<arguments>[^\r\n]+)$")
            .Select(match => match.Groups["arguments"].Value)
            .ToArray();
        Assert.NotEmpty(commandLines);

        foreach (var commandLine in commandLines)
        {
            Assert.Contains("--lang en", commandLine, StringComparison.Ordinal);
            var arguments = Regex.Matches(commandLine, @"""[^""]*""|\S+")
                .Select(match => match.Value.Trim('"'))
                .ToArray();
            for (var index = 0; index < arguments.Length; index++)
            {
                if (Path.IsPathRooted(arguments[index]))
                {
                    continue;
                }

                var repositoryCandidate = Path.GetFullPath(Path.Combine(
                    RepositoryRoot(),
                    arguments[index].Replace('/', Path.DirectorySeparatorChar)));
                if (File.Exists(repositoryCandidate))
                {
                    arguments[index] = repositoryCandidate;
                }
            }

            using var output = new StringWriter();
            var exitCode = VdoCliApplication.Run(arguments, output);
            Assert.True(
                exitCode == 0,
                $"README.md contains an invalid CLI command, option or input: {commandLine}\n{output}");
            Assert.Contains("VALID_AS_EXPORTED", output.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void English_cli_examples_explicitly_select_english_human_output()
    {
        var commandLines = Guides
            .SelectMany(guide => File.ReadLines(RepositoryPath("docs", "en", guide)))
            .Where(line => line.Contains("src/Vdo.Cli/Vdo.Cli.csproj", StringComparison.Ordinal) && line.Contains(" -- ", StringComparison.Ordinal))
            .ToArray();
        Assert.NotEmpty(commandLines);
        Assert.All(commandLines, line => Assert.Contains("--lang en", line, StringComparison.Ordinal));
    }

    [Fact]
    public void Bundle_script_contains_the_complete_macos_start_sequence()
    {
        var script = File.ReadAllText(RepositoryPath("scripts", "publish-demo-bundle.ps1"));
        Assert.Contains("unzip $bundleName.zip -d $bundleName", script, StringComparison.Ordinal);
        Assert.Contains("cd $bundleName", script, StringComparison.Ordinal);
        Assert.Contains("xattr -dr com.apple.quarantine .", script, StringComparison.Ordinal);
        Assert.Contains("chmod +x ./Vdo.Demo ./vdo", script, StringComparison.Ordinal);
        Assert.Contains("http://127.0.0.1:5090/?lang=en", script, StringComparison.Ordinal);
        Assert.Contains("Ctrl+C", script, StringComparison.Ordinal);
    }

    [Fact]
    public void Readme_is_english_first_and_links_to_the_overview_and_the_swedish_section_at_the_top()
    {
        var firstLines = File.ReadLines(RepositoryPath("README.md")).Take(12).ToArray();
        Assert.Contains(firstLines, line => line.Contains("[English overview](docs/en/overview.md)", StringComparison.Ordinal));
        Assert.Contains(firstLines, line => line.Contains("[På svenska](#på-svenska)", StringComparison.Ordinal));
        Assert.Contains("## På svenska", File.ReadLines(RepositoryPath("README.md")));
    }

    private static void AssertRelativeMarkdownLinksResolve(string document)
    {
        var path = RepositoryPath(document.Split('/'));
        Assert.True(File.Exists(path), $"Missing English documentation: {document}");
        var markdown = File.ReadAllText(path);
        var links = Regex.Matches(markdown, @"(?<!!)\[[^\]\r\n]+\]\((?<destination>[^)\r\n]+)\)");
        Assert.NotEmpty(links);

        foreach (Match link in links)
        {
            var destination = link.Groups["destination"].Value.Trim();
            if (destination.StartsWith('<') && destination.Contains('>'))
            {
                destination = destination[1..destination.IndexOf('>')];
            }
            else
            {
                destination = destination.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[0];
            }

            if (destination.StartsWith('#') || destination.StartsWith("//", StringComparison.Ordinal) ||
                Regex.IsMatch(destination, "^[A-Za-z][A-Za-z0-9+.-]*:"))
            {
                continue;
            }

            var withoutFragment = destination.Split('#')[0].Split('?')[0];
            if (withoutFragment.Length == 0)
            {
                continue;
            }

            var relativePath = Uri.UnescapeDataString(withoutFragment).Replace('/', Path.DirectorySeparatorChar);
            Assert.False(Path.IsPathRooted(relativePath), $"Link is not relative in {document}: {destination}");
            var resolved = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, relativePath));
            Assert.True(File.Exists(resolved) || Directory.Exists(resolved),
                $"Broken relative link in {document}: {destination} -> {resolved}");
        }
    }

    private static string RepositoryPath(params string[] parts) =>
        Path.Combine(new[] { RepositoryRoot() }.Concat(parts).ToArray());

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
