// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text.Json;
using Xunit;

namespace Vdo.Benchmarks.Tests;

public sealed class BenchmarkSmokeTests
{
    [Fact]
    public async Task Tiny_workload_runs_and_writes_a_complete_result()
    {
        var repositoryRoot = RepositoryRoot();
        var resultPath = Path.Combine(repositoryRoot, "artifacts", "benchmarks", $"smoke-{Guid.NewGuid():N}.json");
        try
        {
            using var output = new StringWriter();
            var exitCode = await BenchmarkApplication.RunAsync(
                ["--smoke", "--repo-root", repositoryRoot, "--result", resultPath], output);

            Assert.True(exitCode == 0, output.ToString());
            Assert.True(File.Exists(resultPath), output.ToString());
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(resultPath));
            var root = document.RootElement;
            Assert.Equal("vdo-benchmark-result-v1", root.GetProperty("format").GetString());
            Assert.Equal("smoke", root.GetProperty("profile").GetString());
            var measurements = root.GetProperty("measurements");
            Assert.True(measurements.GetArrayLength() >= 10);
            foreach (var measurement in measurements.EnumerateArray())
            {
                Assert.True(measurement.GetProperty("workload_size").GetInt32() <= 8);
                Assert.True(measurement.GetProperty("iterations").GetInt32() <= 5);
            }

            Assert.Contains(measurements.EnumerateArray(), item =>
                item.GetProperty("name").GetString() == "memory_append_8" &&
                item.GetProperty("status").GetString() == "measured");
            Assert.Contains(measurements.EnumerateArray(), item =>
                item.GetProperty("name").GetString() == "scootercoin_sim_anchor_8" &&
                item.GetProperty("status").GetString() == "measured");
        }
        finally
        {
            if (File.Exists(resultPath))
            {
                File.Delete(resultPath);
            }
        }
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Vdo.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("The test could not locate Vdo.slnx.");
    }
}
