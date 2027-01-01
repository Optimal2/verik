// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vdo.Register.ScooterCoin.Node.Tests;

internal sealed record RegtestConfiguration(
    Uri Url,
    string User,
    string Password,
    string ExpectedGenesisHash,
    string WalletName,
    string? ReportPath,
    string ArtifactDirectory,
    string PythonExecutable)
{
    /// <summary>
    /// Per-request RPC timeout. Mining a regtest block on a loaded machine can take longer than the default
    /// ten seconds, so the operator may raise it with VERIK_REGTEST_REQUEST_TIMEOUT_SECONDS (1 to 600).
    /// </summary>
    internal static TimeSpan RequestTimeout =>
        int.TryParse(Environment.GetEnvironmentVariable("VERIK_REGTEST_REQUEST_TIMEOUT_SECONDS"), out int seconds) &&
        seconds is >= 1 and <= 600
            ? TimeSpan.FromSeconds(seconds)
            : TimeSpan.FromSeconds(10);

    internal static RegtestConfiguration FromEnvironment(string? simulatorGenesisHash = null)
    {
        string url = Environment.GetEnvironmentVariable("VERIK_REGTEST_RPC_URL")
            ?? throw new InvalidOperationException("VERIK_REGTEST_RPC_URL is required.");
        string user = Environment.GetEnvironmentVariable("VERIK_REGTEST_RPC_USER")
            ?? throw new InvalidOperationException("VERIK_REGTEST_RPC_USER is required.");
        string? password = Environment.GetEnvironmentVariable("VERIK_REGTEST_RPC_PASSWORD");
        string? passwordFile = Environment.GetEnvironmentVariable("VERIK_REGTEST_RPC_PASSWORD_FILE");
        if (password is not null && !string.IsNullOrWhiteSpace(passwordFile))
        {
            throw new InvalidOperationException("Set only one of VERIK_REGTEST_RPC_PASSWORD and VERIK_REGTEST_RPC_PASSWORD_FILE.");
        }

        if (password is null)
        {
            if (string.IsNullOrWhiteSpace(passwordFile))
            {
                throw new InvalidOperationException("Set VERIK_REGTEST_RPC_PASSWORD or VERIK_REGTEST_RPC_PASSWORD_FILE.");
            }

            password = File.ReadAllText(passwordFile, Encoding.UTF8).TrimEnd('\r', '\n');
        }

        string? genesis = simulatorGenesisHash ?? Environment.GetEnvironmentVariable("VERIK_REGTEST_EXPECTED_GENESIS_HASH");
        if (string.IsNullOrWhiteSpace(genesis) || genesis.Length != 64 || !genesis.All(Uri.IsHexDigit))
        {
            throw new InvalidOperationException(
                "VERIK_REGTEST_EXPECTED_GENESIS_HASH must contain the trusted 32-byte regtest genesis hash.");
        }

        string scratch = Environment.GetEnvironmentVariable("VERIK_TEST_SCRATCH") ?? Path.GetTempPath();
        string artifacts = Environment.GetEnvironmentVariable("VERIK_REGTEST_ARTIFACT_DIRECTORY")
            ?? Path.Combine(scratch, "vdo-regtest", Guid.NewGuid().ToString("N"));
        return new RegtestConfiguration(
            new Uri(url, UriKind.Absolute),
            user,
            password,
            genesis.ToLowerInvariant(),
            Environment.GetEnvironmentVariable("VERIK_REGTEST_WALLET_NAME") ?? "vdo-regtest",
            Environment.GetEnvironmentVariable("VERIK_REGTEST_REPORT_PATH"),
            artifacts,
            Environment.GetEnvironmentVariable("VERIK_REGTEST_PYTHON") ?? "python");
    }
}

internal sealed class RegtestRpcObserver : DelegatingHandler
{
    private readonly List<string> _calls = [];

    internal RegtestRpcObserver()
        : this(new HttpClientHandler { AllowAutoRedirect = false })
    {
    }

    internal RegtestRpcObserver(HttpMessageHandler inner)
        : base(inner)
    {
    }

    internal IReadOnlyList<string> Calls
    {
        get
        {
            lock (_calls)
            {
                return _calls.ToArray();
            }
        }
    }

    internal int Count
    {
        get
        {
            lock (_calls)
            {
                return _calls.Count;
            }
        }
    }

    internal string? LastCall
    {
        get
        {
            lock (_calls)
            {
                return _calls.Count == 0 ? null : _calls[^1];
            }
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string method = "unknown";
        if (request.Content is not null)
        {
            using JsonDocument body = JsonDocument.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
            if (body.RootElement.TryGetProperty("method", out JsonElement name))
            {
                method = name.GetString() ?? method;
            }
        }

        lock (_calls)
        {
            _calls.Add(method);
        }

        return await base.SendAsync(request, cancellationToken);
    }
}

internal sealed class RegtestRpcException(string method, int code)
    : Exception($"RPC {method} failed with code {code}.")
{
    internal string Method { get; } = method;

    internal int Code { get; } = code;
}

internal static class RegtestRpc
{
    internal static async Task<JsonElement> Invoke(
        HttpClient client,
        RegtestConfiguration configuration,
        string method,
        object?[] parameters,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, configuration.Url);
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(configuration.User + ":" + configuration.Password)));
        request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?>
        {
            ["jsonrpc"] = "1.0",
            ["id"] = 1,
            ["method"] = method,
            ["params"] = parameters,
        }));
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using HttpResponseMessage response = await client.SendAsync(request, cancellationToken);
        // A real node answers a JSON-RPC error with HTTP 400, 404 or 500 and the error object in the body.
        JsonDocument document;
        try
        {
            document = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
        }
        catch (JsonException) when (!response.IsSuccessStatusCode)
        {
            throw new RegtestRpcException(method, (int)response.StatusCode);
        }

        using JsonDocument ownedDocument = document;
        if (!response.IsSuccessStatusCode &&
            (document.RootElement.ValueKind != JsonValueKind.Object ||
             !document.RootElement.TryGetProperty("error", out JsonElement httpError) ||
             httpError.ValueKind == JsonValueKind.Null))
        {
            throw new RegtestRpcException(method, (int)response.StatusCode);
        }

        JsonElement root = document.RootElement;
        if (root.GetProperty("error") is { ValueKind: not JsonValueKind.Null } error)
        {
            int code = error.TryGetProperty("code", out JsonElement value) && value.TryGetInt32(out int parsed) ? parsed : -1;
            throw new RegtestRpcException(method, code);
        }

        return root.GetProperty("result").Clone();
    }
}

internal sealed class RegtestReport(string? path)
{
    private static readonly JsonSerializerOptions SerializerOptions = new() { WriteIndented = true };
    private readonly List<RegtestReportStep> _steps = [];
    private int _passed;

    internal string Overall { get; private set; } = "RUNNING";

    internal string? NodeVersion { get; private set; }

    internal string? Chain { get; private set; }

    internal string? GenesisHash { get; private set; }

    internal string? ProofPath { get; set; }

    internal string? TrustArchivePath { get; set; }

    internal string? RawHeaderPath { get; set; }

    internal void SetNode(string? version, string? chain, string? genesis)
    {
        NodeVersion = version ?? NodeVersion;
        Chain = chain ?? Chain;
        GenesisHash = genesis ?? GenesisHash;
    }

    internal async Task RunStep(
        string name,
        string fallbackRpcCall,
        RegtestRpcObserver observer,
        Func<Task<string?>> action)
    {
        int firstCall = observer.Count;
        try
        {
            string? detail = await action();
            _passed++;
            _steps.Add(new RegtestReportStep(
                name,
                "PASS",
                observer.Calls.Skip(firstCall).ToArray(),
                null,
                detail));
        }
        catch (Exception exception)
        {
            string? failedCall = observer.Count > firstCall ? observer.LastCall : fallbackRpcCall;
            _steps.Add(new RegtestReportStep(
                name,
                "FAIL",
                observer.Calls.Skip(firstCall).ToArray(),
                failedCall,
                exception.Message));
            Overall = "FAIL";
            Save();
            throw;
        }
    }

    internal void Complete()
    {
        if (Overall != "FAIL")
        {
            Overall = _steps.Count == _passed ? "PASS" : "FAIL";
        }

        Save();
    }

    internal void Save()
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        string fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        var document = new
        {
            report_version = 1,
            overall = Overall,
            generated_at = DateTimeOffset.UtcNow,
            node_version = NodeVersion,
            chain = Chain,
            genesis_hash = GenesisHash,
            steps = _steps,
            artifacts = new
            {
                proof = ProofPath,
                trust_archive = TrustArchivePath,
                raw_header = RawHeaderPath,
            },
        };
        File.WriteAllText(fullPath, JsonSerializer.Serialize(document, SerializerOptions) + "\n", new UTF8Encoding(false));
    }
}

internal sealed record RegtestReportStep(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("rpc_calls")] IReadOnlyList<string> RpcCalls,
    [property: JsonPropertyName("failed_rpc_call")] string? FailedRpcCall,
    [property: JsonPropertyName("detail")] string? Detail);
