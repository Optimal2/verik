// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Diagnostics;
using System.Text;
using Vdo.Cli;

namespace Vdo.Service.Tests;

internal static class OfflineCliProcess
{
    internal static async Task<CliProcessResult> RunAsync(string proofPath, string trustPath)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        start.ArgumentList.Add(typeof(VdoCliApplication).Assembly.Location);
        start.ArgumentList.Add("verify");
        start.ArgumentList.Add(proofPath);
        start.ArgumentList.Add("--trust");
        start.ArgumentList.Add(trustPath);
        start.ArgumentList.Add("--json");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("The P06 CLI child process did not start.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            throw new TimeoutException("The P06 CLI child process did not exit within 30 seconds.");
        }

        return new CliProcessResult(process.ExitCode, await output, await error);
    }
}

internal sealed record CliProcessResult(int ExitCode, string StandardOutput, string StandardError);
