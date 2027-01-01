// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Timeouts;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Vdo.Core;
using Vdo.Crypto;
using Vdo.Register.Abstractions;
using Vdo.Register.ScooterCoin.Node;

namespace Vdo.Service;

public static partial class ServiceApplication
{
    public static WebApplication Create(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var developmentKeys = args.Contains("--dev-keys", StringComparer.Ordinal);
        var runtimeArguments = args.Where(argument => argument != "--dev-keys").ToArray();
        var builder = WebApplication.CreateBuilder(runtimeArguments);
        if (builder.Environment.IsProduction())
        {
            throw new ServiceConfigurationException(
                "VDO_CONFIG_DEV_AUTH_PRODUCTION",
                "The VdoDevelopment authentication scheme is synthetic and is refused in Production.");
        }

        var configuredDevelopmentKey = builder.Configuration["Development:Key"];
        if (configuredDevelopmentKey is not null && string.IsNullOrWhiteSpace(configuredDevelopmentKey))
        {
            throw new ServiceConfigurationException(
                "VDO_CONFIG_DEV_AUTH_KEY_INVALID",
                "Development:Key must be non-empty when explicitly configured.");
        }

        if (string.IsNullOrWhiteSpace(builder.Configuration["urls"]))
        {
            builder.WebHost.UseUrls("http://127.0.0.1:5080");
        }

        var requestLimits = HttpRequestLimits.Load(builder.Configuration);
        builder.Services.AddSingleton(requestLimits);
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = requestLimits.MaxBodyBytes;
        });
        builder.Services.AddRequestTimeouts(options => options.DefaultPolicy = new RequestTimeoutPolicy
        {
            Timeout = TimeSpan.FromSeconds(requestLimits.TimeoutSeconds),
            WriteTimeoutResponse = context => ApiProblem.WriteAsync(
                context,
                StatusCodes.Status408RequestTimeout,
                RegisterErrorCodes.Internal,
                "The request exceeded its time limit.",
                cancellationToken: CancellationToken.None),
        });
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<VdoVerifier>();
        builder.Services.AddSingleton<VdoTrustedVerifier>();
        var adapterRegistration = RegisterAdapterCatalog.Select(builder.Configuration);
        var keyMaterial = ServiceKeyMaterial.Load(builder.Configuration, developmentKeys);
        if (developmentKeys)
        {
            builder.Configuration["Security:TrustArchivePath"] = Path.Combine(keyMaterial.DevelopmentDirectory!, "trust-archive.json");
        }

        var adapter = adapterRegistration.Register(builder.Services, builder.Configuration);
        builder.Services.AddSingleton(keyMaterial);
        builder.Services.AddSingleton(keyMaterial.TrustArchive);
        builder.Services.AddSingleton(adapter);
        builder.Services.AddSingleton<VdoOperationService>();
        builder.Services.AddAuthentication(DevelopmentAuthenticationDefaults.Scheme)
            .AddScheme<AuthenticationSchemeOptions, DevelopmentAuthenticationHandler>(DevelopmentAuthenticationDefaults.Scheme, _ => { });
        builder.Services.AddAuthorizationBuilder()
            .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());

        var application = builder.Build();
        application.UseMiddleware<ApiExceptionMiddleware>();
        application.UseRequestTimeouts();
        application.UseAuthentication();
        application.UseAuthorization();
        MapEndpoints(application);
        if (keyMaterial.DevelopmentDirectory is not null)
        {
            LogDevelopmentKeys(application.Logger, keyMaterial.DevelopmentDirectory);
        }

        return application;
    }

    private static void MapEndpoints(WebApplication application)
    {
        application.MapGet("/health", async (HttpContext context, IServiceProvider services, CancellationToken cancellationToken) =>
        {
            ApiInput.NoQuery(context.Request);
            ScooterCoinRpcOwner? rpc = services.GetService<ScooterCoinRpcOwner>();
            if (rpc is null)
            {
                return Results.Json(new { status = "ok" }, ServiceJson.Options);
            }

            ScooterCoinRpcHealthSnapshot snapshot = await rpc.GetHealth(cancellationToken);
            var nodes = snapshot.Nodes.Select(node => new
            {
                alias = node.Alias,
                reachable = node.Status is not (ScooterCoinRpcNodeStatus.Unknown or ScooterCoinRpcNodeStatus.Unavailable),
                height = node.Height,
                lag = node.Lag,
                agreement_state = node.AgreementState,
                status = node.Status.ToString().ToLowerInvariant(),
                diagnostic_code = node.DiagnosticCode,
            }).ToArray();
            bool degraded = snapshot.Nodes.Any(node => node.Status != ScooterCoinRpcNodeStatus.Healthy);
            return Results.Json(new
            {
                status = degraded ? "degraded" : "ok",
                scootercoin_rpc = new
                {
                    diagnostic_code = snapshot.DiagnosticCode,
                    nodes,
                },
            }, ServiceJson.Options);
        })
            .AllowAnonymous()
            .WithRequestTimeout(TimeSpan.FromSeconds(10));
        application.MapGet("/v1/register", (HttpContext context, RegisterAdapterDescriptor adapter) =>
        {
            ApiInput.NoQuery(context.Request);
            return Results.Json(adapter, ServiceJson.Options);
        });

        application.MapPost("/v1/objects", async (HttpContext context, VdoOperationService service, HttpRequestLimits limits, CancellationToken cancellationToken) =>
        {
            var request = await StrictRequestReader.ReadIssueAsync(context.Request, limits, cancellationToken);
            var idempotencyKey = StrictRequestReader.IdempotencyKey(context.Request, VdoErrorCodes.InvalidObject);
            var result = await service.IssueAsync(request, idempotencyKey, cancellationToken);
            context.Response.Headers.Location = $"/v1/objects/{request.Object.ObjectId:D}";
            return Results.Json(result, ServiceJson.Options, statusCode: CommitStatus(result));
        });

        application.MapGet("/v1/objects/{id}", async (HttpContext context, string id, IRegister register, CancellationToken cancellationToken) =>
        {
            ApiInput.NoQuery(context.Request);
            var objectId = ApiInput.ObjectId(id);
            return Results.Json(await register.GetObject(objectId, cancellationToken), ServiceJson.Options);
        });

        application.MapGet("/v1/objects/{id}/head", async (HttpContext context, string id, IRegister register, CancellationToken cancellationToken) =>
        {
            ApiInput.NoQuery(context.Request);
            var objectId = ApiInput.ObjectId(id);
            return Results.Json(await register.GetHead(objectId, cancellationToken), ServiceJson.Options);
        });

        application.MapGet("/v1/objects/{id}/history", async (HttpContext context, string id, IRegister register, CancellationToken cancellationToken) =>
        {
            var objectId = ApiInput.ObjectId(id);
            var (after, limit) = ApiInput.HistoryPage(context.Request);
            var page = await register.GetHistory(objectId, after, limit, cancellationToken);
            return Results.Json(new HistoryResponse(page.Events, page.NextAfterSequence, page.NextAfterSequence is not null), ServiceJson.Options);
        });

        application.MapPost("/v1/objects/{id}/transfers", async (HttpContext context, string id, VdoOperationService service, HttpRequestLimits limits, CancellationToken cancellationToken) =>
        {
            var objectId = ApiInput.ObjectId(id);
            var request = await StrictRequestReader.ReadChangeAsync(context.Request, limits, cancellationToken);
            var idempotencyKey = StrictRequestReader.IdempotencyKey(context.Request, VdoErrorCodes.InvalidEvent);
            var result = await service.TransferAsync(objectId, request, idempotencyKey, cancellationToken);
            return Results.Json(result, ServiceJson.Options, statusCode: CommitStatus(result));
        });

        application.MapPost("/v1/objects/{id}/revocations", async (HttpContext context, string id, VdoOperationService service, HttpRequestLimits limits, CancellationToken cancellationToken) =>
        {
            var objectId = ApiInput.ObjectId(id);
            var request = await StrictRequestReader.ReadChangeAsync(context.Request, limits, cancellationToken);
            var idempotencyKey = StrictRequestReader.IdempotencyKey(context.Request, VdoErrorCodes.InvalidEvent);
            var result = await service.RevokeAsync(objectId, request, idempotencyKey, cancellationToken);
            return Results.Json(result, ServiceJson.Options, statusCode: CommitStatus(result));
        });

        application.MapGet("/v1/objects/{id}/proof", async (HttpContext context, string id, VdoOperationService service, CancellationToken cancellationToken) =>
        {
            ApiInput.NoQuery(context.Request);
            var objectId = ApiInput.ObjectId(id);
            var proof = await service.ExportProofAsync(objectId, cancellationToken);
            context.Response.Headers.ContentDisposition = $"attachment; filename=\"{objectId:D}.vdo-proof.json\"";
            return Results.Bytes(proof, "application/json");
        });
    }

    private static int CommitStatus(CommitResult result) => result.Status == FinalityStatus.Final
        ? StatusCodes.Status201Created
        : StatusCodes.Status202Accepted;

    [LoggerMessage(Level = LogLevel.Information, Message = "Generated synthetic development key material in {DevelopmentDirectory}")]
    private static partial void LogDevelopmentKeys(ILogger logger, string developmentDirectory);
}
