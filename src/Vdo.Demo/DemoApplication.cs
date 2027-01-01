// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace Vdo.Demo;

public static class DemoApplication
{
    public static WebApplication Create(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var options = DemoOptions.Parse(args);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = options.HostArguments,
            EnvironmentName = Environments.Development,
        });
        var bundledWebRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        if (Directory.Exists(bundledWebRoot))
        {
            builder.WebHost.UseWebRoot(bundledWebRoot);
        }

        var configuredAdapter = builder.Configuration["Demo:Adapter"];
        if (!string.IsNullOrWhiteSpace(configuredAdapter))
        {
            if (!DemoOptions.IsSupportedAdapter(configuredAdapter))
            {
                throw new ArgumentException("Demo:Adapter must be memory, postgresql, scootercoin or fabric.", nameof(args));
            }

            options = options with { Adapter = configuredAdapter };
        }

        options = options with
        {
            PostgreSqlConfigured = options.PostgreSqlConfigured ||
                !string.IsNullOrWhiteSpace(builder.Configuration["Register:PostgreSql:ConnectionString"]),
            HybridSignature = options.HybridSignature ||
                string.Equals(builder.Configuration["Demo:HybridSignature"], "true", StringComparison.OrdinalIgnoreCase),
        };

        var demoUrl = builder.Configuration["Demo:Url"] ?? "http://127.0.0.1:5090";
        if (!Uri.TryCreate(demoUrl, UriKind.Absolute, out var uri) || !IsLoopback(uri))
        {
            throw new ArgumentException("Demo:Url must be an HTTP URL on localhost or a loopback IP address.", nameof(args));
        }

        builder.WebHost.UseUrls(demoUrl);
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.AddServerHeader = false;
            server.Limits.MaxRequestBodySize = 1024 * 1024;
        });
        builder.Services.ConfigureHttpJsonOptions(json =>
        {
            json.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
        });
        builder.Services.AddSingleton(provider => new DemoRuntime(
            options,
            builder.Configuration["Demo:WorkingDirectory"]));
        builder.Services.AddHostedService(provider => provider.GetRequiredService<DemoRuntime>());
        var application = builder.Build();
        application.Use(async (context, next) =>
        {
            context.Response.Headers.ContentSecurityPolicy =
                "default-src 'self'; script-src 'self'; style-src 'self'; connect-src 'self'; img-src 'self' data:; font-src 'self'; object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            await next(context);
        });
        application.UseMiddleware<DemoErrorMiddleware>();
        application.UseDefaultFiles();
        application.UseStaticFiles();
        MapEndpoints(application);
        return application;
    }

    private static void MapEndpoints(WebApplication application)
    {
        application.MapGet("/demo/api/state", async (DemoRuntime demo, CancellationToken cancellationToken) =>
            Results.Json(await demo.StateAsync(cancellationToken), DemoJson.Options));
        application.MapPost("/demo/api/reset", async (DemoRuntime demo, CancellationToken cancellationToken) =>
            Results.Json(await demo.ResetAsync(cancellationToken), DemoJson.Options));
        application.MapPost("/demo/api/adapter", async (AdapterSwitchRequest request, DemoRuntime demo, CancellationToken cancellationToken) =>
            Results.Json(await demo.SwitchAdapterAsync(request.Adapter, cancellationToken), DemoJson.Options));
        application.MapPost("/demo/api/scootercoin/mine", async (DemoRuntime demo, CancellationToken cancellationToken) =>
            Results.Json(await demo.MineScooterCoinBlockAsync(cancellationToken), DemoJson.Options));
        application.MapPost("/demo/api/scootercoin/reorganise", async (DemoRuntime demo, CancellationToken cancellationToken) =>
            Results.Json(await demo.ReorganiseScooterCoinTipAsync(cancellationToken), DemoJson.Options));
        application.MapPost("/demo/api/issue", async (DemoRuntime demo, CancellationToken cancellationToken) =>
            Results.Json(await demo.IssueAsync(cancellationToken), DemoJson.Options));
        application.MapPost("/demo/api/transfer", async (DemoRuntime demo, CancellationToken cancellationToken) =>
            Results.Json(await demo.TransferAsync(cancellationToken), DemoJson.Options));
        application.MapPost("/demo/api/export", async (DemoRuntime demo, CancellationToken cancellationToken) =>
            Results.Json(await demo.ExportAsync(cancellationToken), DemoJson.Options));
        application.MapPost("/demo/api/race", async (DemoRuntime demo, CancellationToken cancellationToken) =>
            Results.Json(await demo.RaceAsync(cancellationToken), DemoJson.Options));
        application.MapPost("/demo/api/revoke", async (DemoRuntime demo, CancellationToken cancellationToken) =>
            Results.Json(await demo.RevokeAsync(cancellationToken), DemoJson.Options));
        application.MapPost("/demo/api/sql-anchor/object", async (DemoRuntime demo, CancellationToken cancellationToken) =>
            Results.Json(await demo.CreateSqlAnchorObjectAsync(cancellationToken), DemoJson.Options));
        application.MapPost("/demo/api/sql-anchor/transfer", async (DemoRuntime demo, CancellationToken cancellationToken) =>
            Results.Json(await demo.AppendSqlAnchorTransferAsync(cancellationToken), DemoJson.Options));
        application.MapPost("/demo/api/sql-anchor/anchor", async (DemoRuntime demo, CancellationToken cancellationToken) =>
            Results.Json(await demo.AnchorSqlBatchAsync(cancellationToken), DemoJson.Options));
        application.MapPost("/demo/api/sql-anchor/export", async (DemoRuntime demo, CancellationToken cancellationToken) =>
            Results.Json(await demo.ExportSqlAnchorProofAsync(cancellationToken), DemoJson.Options));
        application.MapPost("/demo/api/sql-anchor/tamper", async (DemoRuntime demo, CancellationToken cancellationToken) =>
            Results.Json(await demo.TamperSqlAnchorEventAsync(cancellationToken), DemoJson.Options));
        application.MapPost("/demo/api/sql-anchor/verify-original", async (DemoRuntime demo, CancellationToken cancellationToken) =>
            Results.Json(await demo.VerifySqlAnchorOriginalAsync(cancellationToken), DemoJson.Options));
        application.MapGet("/demo/api/sql-anchor/proof/{kind}", (string kind, DemoRuntime demo) =>
            Results.File(demo.SqlAnchorProofBytes(kind), "application/json", $"sql-anchor-{kind}.vdo-proof.json"));
        application.MapGet("/demo/api/sql-anchor/trust-archive", (DemoRuntime demo) =>
            Results.File(demo.SqlAnchorTrustBytes(), "application/json", "sql-anchor-trust-archive.json"));
        application.MapGet("/docs/en/{document}", (string document) =>
            DemoDocumentation.Read(document) is { } content
                ? Results.Bytes(content, "text/markdown; charset=utf-8")
                : Results.NotFound());
        application.MapPost("/demo/api/tamper", async (HttpContext context, DemoRuntime demo, CancellationToken cancellationToken) =>
        {
            var verification = await demo.TamperAsync(cancellationToken);
            WriteVerificationHeaders(context, verification);
            return Results.Text(verification.Json, "application/json");
        });
        application.MapPost("/demo/api/verify", async (HttpContext context, VerifyRequest request, DemoRuntime demo, CancellationToken cancellationToken) =>
        {
            var verification = await demo.VerifyAsync(request, cancellationToken);
            WriteVerificationHeaders(context, verification);
            return Results.Text(verification.Json, "application/json");
        });
        application.MapGet("/demo/api/proof/{kind}", (string kind, DemoRuntime demo) =>
            Results.File(demo.ProofBytes(kind), "application/json", $"{kind}.vdo-proof.json"));
    }

    private static void WriteVerificationHeaders(HttpContext context, DemoVerification verification)
    {
        context.Response.Headers["X-Vdo-Verifier-Exit-Code"] = verification.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture);
        context.Response.Headers["X-Vdo-Service-Running"] = verification.ServiceRunning ? "true" : "false";
    }

    private static bool IsLoopback(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttp &&
        (uri.Host == "localhost" || IPAddress.TryParse(uri.Host, out var address) && IPAddress.IsLoopback(address));
}

internal sealed class DemoErrorMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (DemoRequestException exception)
        {
            await WriteAsync(context, exception.StatusCode, exception.Code, exception.Details);
        }
        catch (Exception) when (context.RequestAborted.IsCancellationRequested is false)
        {
            await WriteAsync(context, StatusCodes.Status500InternalServerError, "internal", null);
        }
    }

    private static async Task WriteAsync(
        HttpContext context,
        int status,
        string code,
        IReadOnlyDictionary<string, object?>? details)
    {
        if (context.Response.HasStarted)
        {
            return;
        }

        context.Response.Clear();
        context.Response.StatusCode = status;
        var body = new Dictionary<string, object?>
        {
            ["type"] = "about:blank",
            ["title"] = code,
            ["status"] = status,
            ["code"] = code,
        };
        if (details is not null)
        {
            body["details"] = details;
        }

        await context.Response.WriteAsJsonAsync(body, DemoJson.Options, "application/problem+json", CancellationToken.None);
    }
}
