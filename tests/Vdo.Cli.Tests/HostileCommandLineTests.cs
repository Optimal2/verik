// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text;

namespace Vdo.Cli.Tests;

public sealed class HostileCommandLineTests
{
    public static IEnumerable<object[]> Modes() => CliRunner.Modes();

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task Option_tokens_cannot_impersonate_missing_path_values(ExecutionMode mode)
    {
        var missingTrust = await CliRunner.RunAsync(mode,
            ["verify", TestPaths.Vector("active.vdo-proof.json"), "--trust", "--json"]);
        var missingProof = await CliRunner.RunAsync(mode,
            ["verify", "--json", "--trust", TestPaths.Vector("trust-archive.json")]);
        var missingPayload = await CliRunner.RunAsync(mode,
        [
            "verify", TestPaths.Vector("active.vdo-proof.json"),
            "--trust", TestPaths.Vector("trust-archive.json"), "--payload", "--json",
        ]);

        AssertInvalidArguments(missingTrust);
        AssertInvalidArguments(missingProof);
        AssertInvalidArguments(missingPayload);
    }

    [Theory]
    [MemberData(nameof(EncodingCases))]
    public async Task Bom_utf16_and_invalid_utf8_are_rejected_without_echoing_paths(
        ExecutionMode mode,
        string encoding)
    {
        using var temporary = new TemporaryTestDirectory();
        var golden = await File.ReadAllBytesAsync(TestPaths.Vector("active.vdo-proof.json"));
        var bytes = encoding switch
        {
            "bom" => new byte[] { 0xef, 0xbb, 0xbf }.Concat(golden).ToArray(),
            "utf16" => Encoding.Unicode.GetBytes(Encoding.UTF8.GetString(golden)),
            "invalid-utf8" => new byte[] { 0xff, 0xfe, 0xfa, 0x80 },
            _ => throw new ArgumentOutOfRangeException(nameof(encoding)),
        };
        var path = temporary.File($"hostile-{encoding}.json");
        await File.WriteAllBytesAsync(path, bytes);

        var result = await CliRunner.VerifyAsync(mode, path);

        Assert.Equal(10, result.ExitCode);
        Assert.Equal("invalid_object", result.ErrorCode);
        Assert.Equal("INVALID", result.Json.GetProperty("result").GetString());
        Assert.DoesNotContain(path, result.StandardOutput, StringComparison.Ordinal);
        Assert.Equal(string.Empty, result.StandardError);
    }

    [Fact]
    public async Task Option_like_file_names_work_with_an_explicit_relative_path_prefix()
    {
        using var temporary = new TemporaryTestDirectory();
        File.Copy(TestPaths.Vector("active.vdo-proof.json"), temporary.File("--proof.json"));
        File.Copy(TestPaths.Vector("trust-archive.json"), temporary.File("--trust.json"));

        var result = await CliRunner.RunAsync(
            ExecutionMode.ChildProcess,
            ["verify", "./--proof.json", "--trust", "./--trust.json", "--json"],
            workingDirectory: temporary.Path);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("VALID_AS_EXPORTED", result.Json.GetProperty("result").GetString());
        Assert.Equal(string.Empty, result.StandardError);
    }

    public static IEnumerable<object[]> EncodingCases()
    {
        foreach (var mode in new[] { ExecutionMode.InProcess, ExecutionMode.ChildProcess })
        {
            foreach (var encoding in new[] { "bom", "utf16", "invalid-utf8" })
            {
                yield return [mode, encoding];
            }
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task Hostile_json_member_name_cannot_inject_terminal_controls(ExecutionMode mode)
    {
        using var temporary = new TemporaryTestDirectory();
        var path = temporary.File("control-member.vdo-proof.json");
        var golden = await File.ReadAllTextAsync(TestPaths.Vector("active.vdo-proof.json"));
        var opening = golden.IndexOf('{');
        Assert.True(opening >= 0);
        var hostile = golden.Insert(opening + 1, "\n  \"\\u001b[31m\\nResult: VALID_AS_EXPORTED\": true,");
        await File.WriteAllTextAsync(path, hostile, new UTF8Encoding(false));

        var result = await CliRunner.RunAsync(mode,
            ["verify", path, "--trust", TestPaths.Vector("trust-archive.json"), "--lang", "en"]);

        Assert.Equal(10, result.ExitCode);
        Assert.Contains("Result: INVALID", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("Error code: invalid_object", result.StandardOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("Result: VALID_AS_EXPORTED", result.StandardOutput, StringComparison.Ordinal);
        Assert.DoesNotContain('\u001b', result.StandardOutput);
        Assert.DoesNotContain(path, result.StandardOutput, StringComparison.Ordinal);
        Assert.Equal(string.Empty, result.StandardError);
    }

    private static void AssertInvalidArguments(CliRunResult result)
    {
        Assert.Equal(2, result.ExitCode);
        Assert.Equal("invalid_arguments", result.ErrorCode);
        Assert.Equal("INVALID", result.Json.GetProperty("result").GetString());
        Assert.DoesNotContain("VALID_AS_EXPORTED", result.StandardOutput, StringComparison.Ordinal);
        Assert.Equal(string.Empty, result.StandardError);
    }
}
