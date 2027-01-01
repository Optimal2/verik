// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Vdo.Demo.Tests;

internal sealed class DemoFixture : IAsyncDisposable
{
    private readonly string _workingDirectory;

    internal DemoFixture(string adapter = "memory", string? postgresConnectionString = null, bool hybridSignature = false)
    {
        var scratch = Environment.GetEnvironmentVariable("VERIK_TEST_SCRATCH") ?? Path.GetTempPath();
        _workingDirectory = Path.Combine(scratch, $"vdo-demo-tests-{Guid.NewGuid():N}");
        Factory = new DemoFactory(adapter, _workingDirectory, postgresConnectionString, hybridSignature);
        Client = Factory.CreateClient();
    }

    internal HttpClient Client { get; }

    private DemoFactory Factory { get; }

    internal async Task<JsonElement> StateAsync()
    {
        var response = await GetAsync("/demo/api/state");
        Assert.Equal(HttpStatusCode.OK, response.Status);
        return response.Body;
    }

    internal async Task<TestResponse> GetAsync(string path)
    {
        using var response = await Client.GetAsync(path);
        return await TestResponse.ReadAsync(response);
    }

    internal async Task<TestResponse> PostAsync(string path, object? body = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }

        using var response = await Client.SendAsync(request);
        return await TestResponse.ReadAsync(response);
    }

    internal async Task<JsonElement> IssueAsync()
    {
        var response = await PostAsync("/demo/api/issue");
        Assert.Equal(HttpStatusCode.OK, response.Status);
        return response.Body;
    }

    internal async Task<JsonElement> TransferAsync()
    {
        var response = await PostAsync("/demo/api/transfer");
        Assert.Equal(HttpStatusCode.OK, response.Status);
        return response.Body;
    }

    internal async Task<JsonElement> ExportAsync()
    {
        var response = await PostAsync("/demo/api/export");
        Assert.Equal(HttpStatusCode.OK, response.Status);
        return response.Body;
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await Factory.DisposeAsync();
        if (Directory.Exists(_workingDirectory))
        {
            Directory.Delete(_workingDirectory, recursive: true);
        }
    }
}

internal sealed class DemoFactory(
    string adapter,
    string workingDirectory,
    string? postgresConnectionString,
    bool hybridSignature) : WebApplicationFactory<DemoAssemblyMarker>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(Environments.Development);
        builder.UseSetting("Demo:Adapter", adapter);
        builder.UseSetting("Demo:Url", "http://127.0.0.1:0");
        builder.UseSetting("Demo:WorkingDirectory", workingDirectory);
        builder.UseSetting("Demo:HybridSignature", hybridSignature ? "true" : "false");
        if (postgresConnectionString is not null)
        {
            builder.UseSetting("Register:PostgreSql:ConnectionString", postgresConnectionString);
        }
    }
}

internal sealed record TestResponse(
    HttpStatusCode Status,
    JsonElement Body,
    int? VerifierExitCode,
    bool? ServiceRunning)
{
    internal static async Task<TestResponse> ReadAsync(HttpResponseMessage response)
    {
        var bytes = await response.Content.ReadAsByteArrayAsync();
        JsonElement body;
        if (bytes.Length == 0)
        {
            body = JsonSerializer.SerializeToElement<object?>(null);
        }
        else
        {
            using var document = JsonDocument.Parse(bytes);
            body = document.RootElement.Clone();
        }

        int? exitCode = response.Headers.TryGetValues("X-Vdo-Verifier-Exit-Code", out var exitValues)
            ? int.Parse(exitValues.Single(), System.Globalization.CultureInfo.InvariantCulture)
            : null;
        bool? running = response.Headers.TryGetValues("X-Vdo-Service-Running", out var runningValues)
            ? bool.Parse(runningValues.Single())
            : null;
        return new TestResponse(response.StatusCode, body, exitCode, running);
    }
}

internal static class DemoJsonAssertions
{
    internal static string Code(JsonElement problem)
    {
        Assert.Equal("about:blank", problem.GetProperty("type").GetString());
        Assert.True(problem.GetProperty("title").GetString()?.Length > 0);
        return problem.GetProperty("code").GetString()!;
    }
}
