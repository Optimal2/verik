// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Vdo.Demo.Tests;

public sealed class DemoBundleTests
{
    [Fact]
    [Trait("KraverDemoBundle", "true")]
    public async Task Published_bundle_runs_demo_and_cli_without_writing_to_the_bundle()
    {
        var repositoryRoot = RepositoryRoot();
        var runtime = CurrentRuntime();
        var outputRoot = Path.Combine(repositoryRoot, "artifacts", "demo-bundle");
        var publish = await RunProcessAsync(
            "pwsh",
            ["-NoProfile", "-File", Path.Combine(repositoryRoot, "scripts", "publish-demo-bundle.ps1"), "-Runtime", runtime],
            repositoryRoot,
            TimeSpan.FromSeconds(180));
        Assert.True(publish.ExitCode == 0, publish.Output);

        var bundle = Path.Combine(outputRoot, runtime);
        Assert.True(File.Exists(Path.Combine(bundle, "START-HERE.txt")));
        Assert.True(File.Exists(Path.Combine(bundle, "docs", "en", "overview.md")));
        Assert.True(File.Exists(Path.Combine(bundle, "docs", "en", "demo.md")));
        Assert.True(File.Exists(Path.Combine(bundle, "docs", "en", "sql-anchoring.md")));
        Assert.True(File.Exists(Path.Combine(bundle, "docs", "en", "threat-model.md")));
        Assert.DoesNotContain(BundleFileList(bundle), path => path.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase));
        var zipPath = Path.Combine(outputRoot, "verik-demo-" + runtime + ".zip");
        var hashPath = zipPath + ".sha256";
        Assert.True(File.Exists(zipPath));
        Assert.True(File.Exists(hashPath));
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(zipPath))).ToLowerInvariant() +
                "  verik-demo-" + runtime + ".zip",
            (await File.ReadAllTextAsync(hashPath)).Trim());
        using (var archive = ZipFile.OpenRead(zipPath))
        {
            var names = archive.Entries.Select(entry => entry.FullName).ToArray();
            Assert.Equal(names.OrderBy(name => name, StringComparer.Ordinal), names);
            Assert.All(archive.Entries, entry => Assert.Equal(2000, entry.LastWriteTime.Year));
        }

        var startHere = await File.ReadAllTextAsync(Path.Combine(bundle, "START-HERE.txt"));
        Assert.Contains("http://127.0.0.1:5090/?lang=en", startHere, StringComparison.Ordinal);
        Assert.Contains("unsigned and is not notarised", startHere, StringComparison.Ordinal);
        Assert.Contains(ExecutableName("vdo") + " verify sample.vdo-proof.json --trust sample-trust-archive.json --lang en", startHere, StringComparison.Ordinal);
        if (OperatingSystem.IsMacOS())
        {
            Assert.Contains("xattr -dr com.apple.quarantine .", startHere, StringComparison.Ordinal);
        }

        Assert.Contains("Bundle scan passed", publish.Output, StringComparison.Ordinal);

        var scratch = Path.Combine(
            Environment.GetEnvironmentVariable("VERIK_TEST_SCRATCH") ?? Path.GetTempPath(),
            $"vdo-demo-bundle-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(scratch);
        bundle = Path.Combine(scratch, "bundle");
        ZipFile.ExtractToDirectory(zipPath, bundle);
        var before = BundleFileList(bundle);
        var demoPath = Path.Combine(bundle, ExecutableName("Vdo.Demo"));
        var cliPath = Path.Combine(bundle, ExecutableName("vdo"));
        Assert.True(File.Exists(demoPath), $"Missing published demo in extracted zip: {demoPath}");
        Assert.True(File.Exists(cliPath), $"Missing published CLI in extracted zip: {cliPath}");
        if (!OperatingSystem.IsWindows())
        {
            const UnixFileMode executableMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
            File.SetUnixFileMode(demoPath, executableMode);
            File.SetUnixFileMode(cliPath, executableMode);
        }

        var port = FreeLoopbackPort();
        var baseUrl = $"http://127.0.0.1:{port}";
        using var demo = StartDemo(demoPath, bundle, baseUrl, scratch);
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(30) };
            var state = await WaitForStateAsync(demo, client);
            Assert.True(state.GetProperty("service_running").GetBoolean());
            Assert.Equal("memory", state.GetProperty("adapter").GetString());
            var html = await client.GetStringAsync("/?lang=en");
            Assert.Contains("<html lang=\"en\">", html, StringComparison.Ordinal);

            await PostAsync(client, "/demo/api/issue");
            await PostAsync(client, "/demo/api/transfer");
            var export = await PostAsync(client, "/demo/api/export");
            Assert.Equal("VALID_AS_EXPORTED", export.GetProperty("result").GetProperty("verification").GetProperty("result").GetString());
            var proofPath = Path.Combine(scratch, "http-export.vdo-proof.json");
            await File.WriteAllBytesAsync(proofPath, await client.GetByteArrayAsync("/demo/api/proof/original"));
            var trustPath = Assert.Single(Directory.GetFiles(scratch, "trust-archive.json", SearchOption.AllDirectories));
            await VerifyAsync(cliPath, bundle, proofPath, trustPath);
            var sampleProof = Path.Combine(bundle, "sample.vdo-proof.json");
            var sampleTrust = Path.Combine(bundle, "sample-trust-archive.json");
            await VerifyAsync(cliPath, bundle, sampleProof, sampleTrust);
            await VerifyEnglishHumanOutputAsync(cliPath, bundle, sampleProof, sampleTrust);
        }
        finally
        {
            if (!demo.HasExited)
            {
                demo.Kill(entireProcessTree: true);
            }

            await demo.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(before, BundleFileList(bundle));
            if (Directory.Exists(scratch))
            {
                Directory.Delete(scratch, recursive: true);
            }
        }
    }

    private static Process StartDemo(string demoPath, string bundle, string baseUrl, string workingRoot)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = demoPath,
            WorkingDirectory = bundle,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add("--Demo:Url");
        startInfo.ArgumentList.Add(baseUrl);
        startInfo.ArgumentList.Add("--Demo:WorkingDirectory");
        startInfo.ArgumentList.Add(workingRoot);
        var process = new Process { StartInfo = startInfo };
        Assert.True(process.Start(), "The published demo process did not start.");
        _ = process.StandardOutput.ReadToEndAsync();
        _ = process.StandardError.ReadToEndAsync();
        return process;
    }

    private static async Task<JsonElement> WaitForStateAsync(Process demo, HttpClient client)
    {
        for (var attempt = 0; attempt < 120; attempt++)
        {
            if (demo.HasExited)
            {
                throw new InvalidOperationException($"The published demo exited early with code {demo.ExitCode}.");
            }

            try
            {
                var state = await client.GetFromJsonAsync<JsonElement>("/demo/api/state");
                if (state.GetProperty("service_running").GetBoolean())
                {
                    return state;
                }
            }
            catch (HttpRequestException)
            {
                // A bounded retry covers only the process startup interval.
            }

            await Task.Delay(250);
        }

        throw new TimeoutException("The published demo did not become ready within 30 seconds.");
    }

    private static async Task<JsonElement> PostAsync(HttpClient client, string path)
    {
        using var content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var response = await client.PostAsync(path, content);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{path} returned {(int)response.StatusCode}: {body}");
        using var document = JsonDocument.Parse(body);
        return document.RootElement.Clone();
    }

    private static async Task VerifyAsync(string cliPath, string workingDirectory, string proofPath, string trustPath)
    {
        var result = await RunProcessAsync(
            cliPath,
            ["verify", proofPath, "--trust", trustPath, "--json"],
            workingDirectory,
            TimeSpan.FromSeconds(30));
        Assert.True(result.ExitCode == 0, result.Output);
        using var report = JsonDocument.Parse(result.Output);
        Assert.Equal("VALID_AS_EXPORTED", report.RootElement.GetProperty("result").GetString());
        Assert.False(report.RootElement.GetProperty("current_register_state_checked").GetBoolean());
    }

    private static async Task VerifyEnglishHumanOutputAsync(
        string cliPath,
        string workingDirectory,
        string proofPath,
        string trustPath)
    {
        var result = await RunProcessAsync(
            cliPath,
            ["verify", proofPath, "--trust", trustPath, "--lang", "en"],
            workingDirectory,
            TimeSpan.FromSeconds(30));
        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Contains("Result: VALID_AS_EXPORTED", result.Output, StringComparison.Ordinal);
        Assert.Contains("Description: The proof's structure", result.Output, StringComparison.Ordinal);
        Assert.Contains("Object ID:", result.Output, StringComparison.Ordinal);
        Assert.Contains("State at export:", result.Output, StringComparison.Ordinal);
        Assert.Contains("Head sequence:", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("Resultat:", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("Beskrivning:", result.Output, StringComparison.Ordinal);
    }

    private static async Task<ProcessResult> RunProcessAsync(
        string fileName,
        IEnumerable<string> arguments,
        string workingDirectory,
        TimeSpan timeout)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException($"Could not start {fileName}.");
        }

        var standardOutput = process.StandardOutput.ReadToEndAsync();
        var standardError = process.StandardError.ReadToEndAsync();
        using var timeoutSource = new CancellationTokenSource(timeout);
        try
        {
            await process.WaitForExitAsync(timeoutSource.Token);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            throw new TimeoutException($"{fileName} exceeded {timeout.TotalSeconds:0} seconds.");
        }

        var output = await standardOutput + await standardError;
        return new ProcessResult(process.ExitCode, output);
    }

    private static string[] BundleFileList(string bundle) => Directory.GetFiles(bundle, "*", SearchOption.AllDirectories)
        .Select(path => Path.GetRelativePath(bundle, path).Replace('\\', '/') + ":" + new FileInfo(path).Length)
        .OrderBy(value => value, StringComparer.Ordinal)
        .ToArray();

    private static int FreeLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static string ExecutableName(string name) => OperatingSystem.IsWindows() ? name + ".exe" : name;

    private static string CurrentRuntime()
    {
        var suffix = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            _ => throw new PlatformNotSupportedException($"Unsupported architecture {RuntimeInformation.OSArchitecture}."),
        };
        if (OperatingSystem.IsWindows())
        {
            return "win-" + suffix;
        }

        if (OperatingSystem.IsMacOS())
        {
            return "osx-" + suffix;
        }

        if (OperatingSystem.IsLinux())
        {
            return "linux-" + suffix;
        }

        throw new PlatformNotSupportedException("Unsupported operating system.");
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Vdo.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new DirectoryNotFoundException("Repository root was not found.");
    }

    private sealed record ProcessResult(int ExitCode, string Output);
}
