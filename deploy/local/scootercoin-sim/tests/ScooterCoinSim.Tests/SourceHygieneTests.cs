// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

namespace ScooterCoinSim.Tests;

public sealed class SourceHygieneTests
{
    [Fact]
    public void SimulatorSourcesContainNoNetworkApis()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !string.Equals(directory.Name, "ScooterCoinSim.Tests", StringComparison.Ordinal))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        string simulatorRoot = Path.GetFullPath(Path.Combine(directory.Parent!.Parent!.FullName, "src", "ScooterCoinSim"));
        Assert.True(Directory.Exists(simulatorRoot), $"Simulator source directory was not found: {simulatorRoot}");
        string[] forbidden = ["System.Net", "HttpClient", "Socket"];

        foreach (string sourcePath in Directory.EnumerateFiles(simulatorRoot, "*.cs", SearchOption.AllDirectories))
        {
            string relativePath = Path.GetRelativePath(simulatorRoot, sourcePath);
            if (relativePath.StartsWith($"bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
                relativePath.StartsWith($"obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string source = File.ReadAllText(sourcePath);
            foreach (string api in forbidden)
            {
                Assert.False(source.Contains(api, StringComparison.Ordinal), $"{sourcePath} contains forbidden API marker {api}.");
            }
        }
    }
}
