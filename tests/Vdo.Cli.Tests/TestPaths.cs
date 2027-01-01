// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

namespace Vdo.Cli.Tests;

internal static class TestPaths
{
    internal static string RepositoryRoot { get; } = FindRepositoryRoot();

    internal static string VectorDirectory => Path.Combine(RepositoryRoot, "test-vectors", "offline");

    internal static string Vector(string fileName) => Path.Combine(VectorDirectory, fileName);

    internal static string PostgreSqlVectorDirectory => Path.Combine(VectorDirectory, "postgresql");

    internal static string PostgreSqlVector(string fileName) => Path.Combine(PostgreSqlVectorDirectory, fileName);

    internal static string PostgreSqlAnchoredVectorDirectory => Path.Combine(VectorDirectory, "postgresql-anchored");

    internal static string PostgreSqlAnchoredVector(string fileName) => Path.Combine(PostgreSqlAnchoredVectorDirectory, fileName);

    internal static string ScooterCoinVectorDirectory => Path.Combine(VectorDirectory, "scootercoin");

    internal static string ScooterCoinVector(string fileName) => Path.Combine(ScooterCoinVectorDirectory, fileName);

    internal static string FabricVectorDirectory => Path.Combine(VectorDirectory, "fabric");

    internal static string FabricVector(string fileName) => Path.Combine(FabricVectorDirectory, fileName);

    internal static string RotationVectorDirectory => Path.Combine(VectorDirectory, "rotation");

    internal static string RotationVector(string fileName) => Path.Combine(RotationVectorDirectory, fileName);

    internal static string HybridVectorDirectory => Path.Combine(VectorDirectory, "hybrid");

    internal static string HybridVector(string fileName) => Path.Combine(HybridVectorDirectory, fileName);

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Vdo.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent!;
        }

        throw new DirectoryNotFoundException("Could not locate the repository root from the test output directory.");
    }
}
