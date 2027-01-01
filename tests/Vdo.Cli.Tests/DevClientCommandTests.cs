// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Globalization;
using System.Text.Json;
using Vdo.Core;
using Vdo.Crypto;
using Vdo.DevCli;

namespace Vdo.Cli.Tests;

public sealed class DevClientCommandTests
{
    [Fact]
    public void Dev_init_creates_synthetic_keys_and_a_usable_trust_archive_without_leaking_private_material()
    {
        using var directory = new TemporaryTestDirectory();
        var keys = directory.File("keys");
        var result = Run(["dev-init", "--directory", keys]);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("SYNTHETIC_KEYS_CREATED", result.StandardOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("private_key", result.StandardOutput, StringComparison.Ordinal);
        var archive = VdoTrustArchiveJson.Deserialize(File.ReadAllBytes(Path.Combine(keys, "trust-archive.json")));
        Assert.Equal(7, archive.Keys.Count);
        Assert.Contains(archive.Keys, key => key.Role == VdoTrustRoles.Register && key.Network == "synthetic-tutorial-memory");
        Assert.Contains(archive.Keys, key => key.Role == VdoTrustRoles.Register && key.Network == "scootercoin-simnet");
        Assert.Equal(7, Directory.GetFiles(keys, "*.private.json").Length);
    }

    [Fact]
    public void Dev_init_refuses_to_overwrite_an_existing_work_directory()
    {
        using var directory = new TemporaryTestDirectory();
        Assert.Equal(0, Run(["dev-init", "--directory", directory.Path]).ExitCode);

        var repeated = Run(["dev-init", "--directory", directory.Path]);

        Assert.Equal(2, repeated.ExitCode);
        Assert.Equal("invalid_arguments", repeated.ErrorCode);
    }

    [Fact]
    public void Dev_client_rejects_a_non_loopback_service_before_reading_keys_or_sending_http()
    {
        using var directory = new TemporaryTestDirectory();
        var result = Run([
            "dev-export",
            "--directory", directory.File("missing"),
            "--service", "http://example.invalid",
            "--output", directory.File("proof.json"),
        ]);

        Assert.Equal(2, result.ExitCode);
        Assert.Equal("invalid_arguments", result.ErrorCode);
        Assert.False(File.Exists(directory.File("proof.json")));
    }

    private static CliRunResult Run(string[] arguments)
    {
        using var output = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
        var exitCode = VdoDevCliApplication.Run(arguments, output);
        return new CliRunResult(exitCode, output.ToString(), string.Empty);
    }
}
