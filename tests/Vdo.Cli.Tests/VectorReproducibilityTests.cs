// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text;

namespace Vdo.Cli.Tests;

public sealed class VectorReproducibilityTests
{
    [Fact]
    public async Task Offline_vectors_are_reproducible_and_have_canonical_file_encoding()
    {
        var generated = await OfflineVectorGenerator.GenerateAsync();
        if (Environment.GetEnvironmentVariable("VDO_WRITE_OFFLINE_VECTORS") == "1")
        {
            Directory.CreateDirectory(TestPaths.VectorDirectory);
            foreach (var file in generated)
            {
                await File.WriteAllBytesAsync(TestPaths.Vector(file.Key), file.Value);
            }
        }

        foreach (var expected in generated)
        {
            var actual = await File.ReadAllBytesAsync(TestPaths.Vector(expected.Key));
            Assert.Equal(expected.Value, actual);
            if (expected.Key.EndsWith(".json", StringComparison.Ordinal))
            {
                Assert.False(actual.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }));
                Assert.DoesNotContain((byte)'\r', actual);
                Assert.Equal(Encoding.UTF8.GetString(actual), Encoding.UTF8.GetString(expected.Value));
            }
        }
    }

    [Fact]
    [Trait("KraverScooterCoinSim", "true")]
    public async Task ScooterCoin_vectors_are_reproducible_from_the_real_simulator_adapter()
    {
        var generated = await ScooterCoinVectorGenerator.GenerateAsync();
        if (Environment.GetEnvironmentVariable("VDO_WRITE_OFFLINE_VECTORS") == "1")
        {
            Directory.CreateDirectory(TestPaths.ScooterCoinVectorDirectory);
            foreach (var file in generated)
            {
                await File.WriteAllBytesAsync(TestPaths.ScooterCoinVector(file.Key), file.Value);
            }
        }

        foreach (var expected in generated)
        {
            var actual = await File.ReadAllBytesAsync(TestPaths.ScooterCoinVector(expected.Key));
            Assert.Equal(expected.Value, actual);
            Assert.False(actual.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }));
            Assert.DoesNotContain((byte)'\r', actual);
            Assert.Equal(Encoding.UTF8.GetString(actual), Encoding.UTF8.GetString(expected.Value));
        }
    }

    [Fact]
    public async Task Fabric_vectors_are_reproducible_from_the_real_adapter_and_deterministic_identities()
    {
        var generated = await FabricVectorGenerator.GenerateAsync();
        if (Environment.GetEnvironmentVariable("VDO_WRITE_OFFLINE_VECTORS") == "1")
        {
            Directory.CreateDirectory(TestPaths.FabricVectorDirectory);
            foreach (var file in generated)
            {
                await File.WriteAllBytesAsync(TestPaths.FabricVector(file.Key), file.Value);
            }
        }

        foreach (var expected in generated)
        {
            var actual = await File.ReadAllBytesAsync(TestPaths.FabricVector(expected.Key));
            Assert.Equal(expected.Value, actual);
            Assert.False(actual.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }));
            Assert.DoesNotContain((byte)'\r', actual);
            Assert.Equal(Encoding.UTF8.GetString(actual), Encoding.UTF8.GetString(expected.Value));
        }
    }

    [PostgreSqlFact]
    [Trait("KraverPostgres", "true")]
    [Trait("KraverScooterCoinSim", "true")]
    public async Task PostgreSql_anchored_vectors_are_reproducible_from_the_real_register_and_simulator()
    {
        var generated = await PostgreSqlVectorGenerator.GenerateAnchoredAsync();
        if (Environment.GetEnvironmentVariable("VDO_WRITE_OFFLINE_VECTORS") == "1")
        {
            Directory.CreateDirectory(TestPaths.PostgreSqlAnchoredVectorDirectory);
            foreach (var file in generated)
            {
                await File.WriteAllBytesAsync(TestPaths.PostgreSqlAnchoredVector(file.Key), file.Value);
            }
        }

        foreach (var expected in generated)
        {
            var actual = await File.ReadAllBytesAsync(TestPaths.PostgreSqlAnchoredVector(expected.Key));
            Assert.Equal(expected.Value, actual);
            Assert.False(actual.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }));
            Assert.DoesNotContain((byte)'\r', actual);
        }
    }

    [PostgreSqlFact]
    [Trait("KraverPostgres", "true")]
    public async Task PostgreSql_vectors_are_reproducible_from_the_real_adapter()
    {
        var generated = await PostgreSqlVectorGenerator.GenerateAsync();
        if (Environment.GetEnvironmentVariable("VDO_WRITE_OFFLINE_VECTORS") == "1")
        {
            Directory.CreateDirectory(TestPaths.PostgreSqlVectorDirectory);
            foreach (var file in generated)
            {
                await File.WriteAllBytesAsync(TestPaths.PostgreSqlVector(file.Key), file.Value);
            }
        }

        foreach (var expected in generated)
        {
            var actual = await File.ReadAllBytesAsync(TestPaths.PostgreSqlVector(expected.Key));
            Assert.Equal(expected.Value, actual);
            Assert.False(actual.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }));
            Assert.DoesNotContain((byte)'\r', actual);
            Assert.Equal(Encoding.UTF8.GetString(actual), Encoding.UTF8.GetString(expected.Value));
        }
    }
}
