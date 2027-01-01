// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace Vdo.Docs.Tests;

public sealed class TutorialExecutionTests
{
    [Fact]
    [Trait("KraverTutorialExecution", "true")]
    public async Task Every_marked_tutorial_block_executes_in_order()
    {
        var blocks = TutorialBlock.Parse(File.ReadAllText(RepositoryFiles.Path("docs", "en", "tutorial.md")));
        Assert.NotEmpty(blocks);
        using var directory = new TemporaryDirectory("tutorial");
        await using var runner = new TutorialRunner(directory.Path);
        var executed = 0;
        foreach (var block in blocks)
        {
            if (block.Values.TryGetValue("stop", out var stop))
            {
                await runner.StopService(stop);
            }

            if (block.Values.TryGetValue("service", out var service))
            {
                await runner.StartService(block, service);
            }
            else
            {
                await runner.Execute(block);
            }

            executed++;
        }

        Assert.Equal(blocks.Count, executed);
        Console.WriteLine($"TUTORIAL_BLOCKS_EXECUTED={executed}");
    }
}

internal sealed record TutorialBlock(int Number, string Body, IReadOnlyDictionary<string, string> Values)
{
    private static readonly string[] MarkerKeys = ["exit", "status", "contains", "service", "stop", "kind"];

    internal static IReadOnlyList<TutorialBlock> Parse(string markdown)
    {
        var lines = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var blocks = new List<TutorialBlock>();
        var number = 0;
        for (var index = 0; index < lines.Length; index++)
        {
            if (!lines[index].StartsWith("```", StringComparison.Ordinal))
            {
                continue;
            }

            var language = lines[index][3..].Trim();
            var content = new List<string>();
            for (index++; index < lines.Length && lines[index] != "```"; index++)
            {
                content.Add(lines[index]);
            }

            Assert.True(index < lines.Length, "An unterminated fenced block was found.");
            if (content.Count == 0)
            {
                continue;
            }

            if (content[0].StartsWith("# vdo-tutorial:", StringComparison.Ordinal))
            {
                Assert.Equal("powershell", language);
                var values = content[0]["# vdo-tutorial:".Length..]
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(token => token.Split('=', 2))
                    .ToDictionary(parts => parts[0], parts => parts.Length == 2 ? parts[1] : throw new Xunit.Sdk.XunitException("Marker values must use key=value."));
                Assert.True(values.ContainsKey("exit") ^ values.ContainsKey("status"), $"Block {number + 1} needs exactly one expected exit or status.");
                Assert.True(values.TryGetValue("contains", out var fragment) && fragment.Length > 0, $"Block {number + 1} needs an output fragment.");
                Assert.All(values.Keys, key => Assert.Contains(key, MarkerKeys));
                blocks.Add(new TutorialBlock(++number, string.Join('\n', content.Skip(1)), values));
            }
            else
            {
                Assert.NotEqual("powershell", language);
            }
        }

        return blocks;
    }
}

internal sealed class TutorialRunner : IAsyncDisposable
{
    private static readonly TimeSpan BlockTimeout = TimeSpan.FromSeconds(180);
    private readonly string _directory;
    private readonly Dictionary<string, ServiceProcess> _services = new(StringComparer.Ordinal);
    private readonly int _memoryPort = FreePort();
    private readonly int _scooterCoinPort = FreePort();

    internal TutorialRunner(string directory)
    {
        _directory = directory;
        if (_memoryPort == _scooterCoinPort)
        {
            throw new InvalidOperationException("The tutorial ports must be distinct.");
        }
    }

    internal async Task Execute(TutorialBlock block)
    {
        var script = Replace(block.Body) + "\nif ($null -ne $LASTEXITCODE) { exit $LASTEXITCODE }\n";
        var path = Path.Combine(_directory, $"tutorial-block-{block.Number:D2}.ps1");
        var outputPath = Path.Combine(_directory, $"tutorial-block-{block.Number:D2}.output.log");
        var wrapperPath = Path.Combine(_directory, $"tutorial-block-{block.Number:D2}.wrapper.ps1");
        File.WriteAllText(path, script, new UTF8Encoding(false));
        File.WriteAllText(
            wrapperPath,
            $"& '{path.Replace("'", "''", StringComparison.Ordinal)}' *> '{outputPath.Replace("'", "''", StringComparison.Ordinal)}'\n" +
            "if ($null -ne $LASTEXITCODE) { exit $LASTEXITCODE }\n",
            new UTF8Encoding(false));
        var startInfo = StartInfo("pwsh", _directory);
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-File");
        startInfo.ArgumentList.Add(wrapperPath);
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("pwsh did not start.");
        var stopwatch = Stopwatch.StartNew();
        // Restore and build blocks run the whole solution; allow for slow or busy machines and CI runners.
        using var timeout = new CancellationTokenSource(BlockTimeout);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            throw new TimeoutException($"Tutorial block {block.Number} exceeded {BlockTimeout.TotalSeconds:0} seconds. Output: {ReadOutput(outputPath)}");
        }

        var stdout = ReadOutput(outputPath);
        var stderr = string.Empty;
        stopwatch.Stop();
        Console.WriteLine($"TUTORIAL_BLOCK={block.Number} EXIT={process.ExitCode} SECONDS={stopwatch.Elapsed.TotalSeconds.ToString("0.000", CultureInfo.InvariantCulture)}");
        if (block.Values.TryGetValue("exit", out var expectedExit))
        {
            Assert.True(process.ExitCode == int.Parse(expectedExit, CultureInfo.InvariantCulture), Failure(block, stdout, stderr, $"exit {process.ExitCode}"));
        }
        else
        {
            Assert.True(process.ExitCode == 0, Failure(block, stdout, stderr, $"process exit {process.ExitCode}"));
            var match = Regex.Match(stdout, @"HTTP_STATUS:(?<status>\d+)");
            Assert.True(match.Success, Failure(block, stdout, stderr, "missing HTTP_STATUS marker"));
            Assert.Equal(block.Values["status"], match.Groups["status"].Value);
        }

        Assert.Contains(block.Values["contains"], stdout, StringComparison.Ordinal);
    }

    internal async Task StartService(TutorialBlock block, string name)
    {
        Assert.DoesNotContain(name, _services);
        var logPath = Path.Combine(_directory, $"tutorial-service-{name}.log");
        var scriptPath = Path.Combine(_directory, $"tutorial-service-{name}.ps1");
        var command = Replace(block.Body);
        File.WriteAllText(
            scriptPath,
            $"{command} *> '{logPath.Replace("'", "''", StringComparison.Ordinal)}'\n" +
            "if ($null -ne $LASTEXITCODE) { exit $LASTEXITCODE }\n",
            new UTF8Encoding(false));
        var startInfo = StartInfo("pwsh", _directory);
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-File");
        startInfo.ArgumentList.Add(scriptPath);
        var process = Process.Start(startInfo) ?? throw new InvalidOperationException("The service did not start.");
        var service = new ServiceProcess(process, logPath);
        _services.Add(name, service);
        using var client = new HttpClient();
        string body = string.Empty;
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (process.HasExited)
            {
                throw new Xunit.Sdk.XunitException(Failure(block, ReadOutput(service.LogPath), string.Empty, "service exited during startup"));
            }

            try
            {
                using var response = await client.GetAsync($"http://127.0.0.1:{Port(name)}/health");
                body = await response.Content.ReadAsStringAsync();
                if ((int)response.StatusCode == int.Parse(block.Values["status"], CultureInfo.InvariantCulture))
                {
                    Assert.Contains(block.Values["contains"], body, StringComparison.Ordinal);
                    return;
                }
            }
            catch (HttpRequestException)
            {
                // The bounded readiness loop waits for Kestrel to bind the loopback port.
            }

            await Task.Delay(100);
        }

        throw new Xunit.Sdk.XunitException(Failure(block, body, string.Empty, "service readiness timed out"));
    }

    internal async Task StopService(string name)
    {
        if (!_services.Remove(name, out var service))
        {
            return;
        }

        service.Process.Kill(entireProcessTree: true);
        await service.Process.WaitForExitAsync();
        _ = ReadOutput(service.LogPath);
        service.Process.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var name in _services.Keys.ToArray())
        {
            await StopService(name);
        }
    }

    private static ProcessStartInfo StartInfo(string fileName, string workingDirectory)
    {
        var startInfo = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.Environment["VDO_TUTORIAL_REPO"] = RepositoryFiles.Root;
        startInfo.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
        startInfo.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        startInfo.Environment["DOTNET_NOLOGO"] = "1";
        // A tutorial block's output is captured through a pipe. MSBuild worker nodes, the compiler server and
        // the Razor build server outlive the command that started them and inherit that pipe, so the block
        // never reaches end-of-output on a machine where no such process was already running (a fresh CI
        // runner). Keep every build helper inside the lifetime of the command that started it.
        startInfo.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        startInfo.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        startInfo.Environment["UseSharedCompilation"] = "false";
        startInfo.Environment["UseRazorBuildServer"] = "false";
        return startInfo;
    }

    private string Replace(string body) => body
        .Replace("http://127.0.0.1:5080", $"http://127.0.0.1:{_memoryPort}", StringComparison.Ordinal)
        .Replace("http://127.0.0.1:5081", $"http://127.0.0.1:{_scooterCoinPort}", StringComparison.Ordinal);

    private int Port(string name) => name switch
    {
        "memory" => _memoryPort,
        "scootercoin" => _scooterCoinPort,
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static string ReadOutput(string path) => File.Exists(path) ? File.ReadAllText(path) : string.Empty;

    private static string Failure(TutorialBlock block, string stdout, string stderr, string reason) =>
        $"Tutorial block {block.Number} failed: {reason}.\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}";

    private sealed record ServiceProcess(Process Process, string LogPath);
}
