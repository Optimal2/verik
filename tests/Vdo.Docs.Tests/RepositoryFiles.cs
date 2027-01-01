// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

namespace Vdo.Docs.Tests;

internal static class RepositoryFiles
{
    internal static string Root { get; } = FindRoot();

    internal static string Path(params string[] parts) =>
        System.IO.Path.Combine(new[] { Root }.Concat(parts).ToArray());

    private static string FindRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(System.IO.Path.Combine(directory.FullName, "Vdo.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new DirectoryNotFoundException("Repository root was not found.");
    }
}

internal sealed class TemporaryDirectory : IDisposable
{
    internal TemporaryDirectory(string name)
    {
        var scratch = Environment.GetEnvironmentVariable("VERIK_TEST_SCRATCH");
        var parent = string.IsNullOrWhiteSpace(scratch)
            ? System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vdo-docs-tests")
            : System.IO.Path.Combine(scratch, "vdo-docs-tests");
        Path = System.IO.Path.Combine(parent, name, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    internal string Path { get; }

    internal string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        if (Directory.Exists(Path))
        {
            Directory.Delete(Path, recursive: true);
        }
    }
}
