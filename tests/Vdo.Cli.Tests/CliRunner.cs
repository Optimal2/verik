// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Diagnostics;
using System.Globalization;

namespace Vdo.Cli.Tests;

public enum ExecutionMode
{
    InProcess,
    ChildProcess,
}

internal sealed record CliRunResult(int ExitCode, string StandardOutput, string StandardError)
{
    internal string ErrorCode
    {
        get
        {
            using var document = System.Text.Json.JsonDocument.Parse(StandardOutput);
            return document.RootElement.GetProperty("error_code").GetString() ?? string.Empty;
        }
    }

    internal System.Text.Json.JsonElement Json
    {
        get
        {
            using var document = System.Text.Json.JsonDocument.Parse(StandardOutput);
            return document.RootElement.Clone();
        }
    }
}

internal static class CliRunner
{
    public static IEnumerable<object[]> Modes()
    {
        yield return [ExecutionMode.InProcess];
        yield return [ExecutionMode.ChildProcess];
    }

    internal static Task<CliRunResult> VerifyAsync(
        ExecutionMode mode,
        string proofPath,
        string? trustPath = null,
        string? payloadPath = null,
        string? mspPath = null,
        bool json = true,
        IReadOnlyDictionary<string, string>? environment = null,
        string? signaturePolicy = null)
    {
        var arguments = new List<string> { "verify", proofPath, "--trust", trustPath ?? TestPaths.Vector("trust-archive.json") };
        if (payloadPath is not null)
        {
            arguments.Add("--payload");
            arguments.Add(payloadPath);
        }

        if (mspPath is not null)
        {
            arguments.Add("--msp");
            arguments.Add(mspPath);
        }

        if (json)
        {
            arguments.Add("--json");
        }

        if (signaturePolicy is not null)
        {
            arguments.Add("--signature-policy");
            arguments.Add(signaturePolicy);
        }

        return RunAsync(mode, arguments, environment);
    }

    internal static async Task<CliRunResult> RunAsync(
        ExecutionMode mode,
        IEnumerable<string> arguments,
        IReadOnlyDictionary<string, string>? environment = null,
        string? workingDirectory = null)
    {
        var argumentArray = arguments.ToArray();
        if (mode == ExecutionMode.InProcess)
        {
            using var output = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
            var environmentLanguage = environment is not null && environment.TryGetValue("VDO_LANG", out var configuredLanguage)
                ? configuredLanguage
                : null;
            var exitCode = VdoCliApplication.Run(argumentArray, output, environmentLanguage);
            return new CliRunResult(exitCode, output.ToString(), string.Empty);
        }

        var startInfo = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = workingDirectory ?? TestPaths.RepositoryRoot,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        startInfo.ArgumentList.Add(typeof(VdoCliApplication).Assembly.Location);
        foreach (var argument in argumentArray)
        {
            startInfo.ArgumentList.Add(argument);
        }

        if (environment is not null)
        {
            foreach (var variable in environment)
            {
                startInfo.Environment[variable.Key] = variable.Value;
            }
        }

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("The CLI child process did not start.");
        var standardOutput = process.StandardOutput.ReadToEndAsync();
        var standardError = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            throw new TimeoutException("The CLI child process did not exit within 30 seconds.");
        }

        return new CliRunResult(process.ExitCode, await standardOutput, await standardError);
    }
}

internal sealed class TemporaryTestDirectory : IDisposable
{
    internal TemporaryTestDirectory()
    {
        var scratch = Environment.GetEnvironmentVariable("VERIK_TEST_SCRATCH");
        var parent = string.IsNullOrWhiteSpace(scratch)
            ? System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vdo-cli-tests")
            : System.IO.Path.Combine(scratch, "vdo-cli-tests");
        Path = System.IO.Path.Combine(parent, Guid.NewGuid().ToString("N"));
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
