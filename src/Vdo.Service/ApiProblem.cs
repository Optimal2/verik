// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Collections.ObjectModel;
using System.Text.Json;
using Vdo.Core;
using Vdo.Register.Abstractions;

namespace Vdo.Service;

internal sealed class ApiRequestException : Exception
{
    internal ApiRequestException(
        int statusCode,
        string errorCode,
        string title,
        IReadOnlyDictionary<string, object?>? details = null)
        : base(title)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
        Title = title;
        Details = details;
    }

    internal int StatusCode { get; }

    internal string ErrorCode { get; }

    internal string Title { get; }

    internal IReadOnlyDictionary<string, object?>? Details { get; }
}

internal static class ApiProblem
{
    internal static async Task WriteAsync(
        HttpContext context,
        int statusCode,
        string errorCode,
        string title,
        IReadOnlyDictionary<string, object?>? details = null,
        CancellationToken cancellationToken = default)
    {
        if (context.Response.HasStarted)
        {
            return;
        }

        context.Response.Clear();
        context.Response.StatusCode = statusCode;
        var body = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["type"] = "about:blank",
            ["title"] = ServiceText.Localize(title, context.Request.Headers.AcceptLanguage),
            ["status"] = statusCode,
            ["code"] = errorCode,
        };
        if (details is not null && details.Count > 0)
        {
            body["details"] = details;
        }

        await context.Response.WriteAsJsonAsync(body, ServiceJson.Options, "application/problem+json", cancellationToken);
    }

    internal static int RegisterStatus(string errorCode) => errorCode switch
    {
        RegisterErrorCodes.NotFound => StatusCodes.Status404NotFound,
        RegisterErrorCodes.AlreadyExists or RegisterErrorCodes.Revoked or RegisterErrorCodes.StaleHead or
            RegisterErrorCodes.ConflictingTransfer or RegisterErrorCodes.IdempotencyConflict or RegisterErrorCodes.NotFinal =>
            StatusCodes.Status409Conflict,
        RegisterErrorCodes.RegisterUnavailable => StatusCodes.Status503ServiceUnavailable,
        RegisterErrorCodes.PolicyDenied => StatusCodes.Status403Forbidden,
        RegisterErrorCodes.Internal => StatusCodes.Status500InternalServerError,
        _ => StatusCodes.Status422UnprocessableEntity,
    };

    internal static string Title(string errorCode) => ServiceText.Title(errorCode);
}

internal sealed partial class ApiExceptionMiddleware(RequestDelegate next, ILogger<ApiExceptionMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (ApiRequestException exception)
        {
            await ApiProblem.WriteAsync(context, exception.StatusCode, exception.ErrorCode, exception.Title, exception.Details, CancellationToken.None);
        }
        catch (RegisterException exception)
        {
            var details = exception.Details.ToDictionary(
                pair => pair.Key,
                pair => (object?)pair.Value,
                StringComparer.Ordinal);
            await ApiProblem.WriteAsync(
                context,
                ApiProblem.RegisterStatus(exception.ErrorCode),
                exception.ErrorCode,
                ApiProblem.Title(exception.ErrorCode),
                details,
                CancellationToken.None);
        }
        catch (VdoFormatException exception)
        {
            await ApiProblem.WriteAsync(
                context,
                StatusCodes.Status422UnprocessableEntity,
                exception.ErrorCode,
                ApiProblem.Title(exception.ErrorCode),
                cancellationToken: CancellationToken.None);
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            var errorCode = context.Request.Path.Value?.EndsWith("/transfers", StringComparison.Ordinal) == true ||
                context.Request.Path.Value?.EndsWith("/revocations", StringComparison.Ordinal) == true
                ? VdoErrorCodes.InvalidEvent
                : VdoErrorCodes.InvalidObject;
            await ApiProblem.WriteAsync(
                context,
                StatusCodes.Status413PayloadTooLarge,
                errorCode,
                "The JSON request body exceeds the service size limit.",
                cancellationToken: CancellationToken.None);
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            await ApiProblem.WriteAsync(
                context,
                StatusCodes.Status408RequestTimeout,
                RegisterErrorCodes.Internal,
                "The request exceeded its time limit.",
                cancellationToken: CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            LogUnhandledException(exception.GetType().Name);
            await ApiProblem.WriteAsync(
                context,
                StatusCodes.Status500InternalServerError,
                RegisterErrorCodes.Internal,
                ApiProblem.Title(RegisterErrorCodes.Internal),
                cancellationToken: CancellationToken.None);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Unhandled request failure {ErrorType}")]
    private partial void LogUnhandledException(string errorType);
}
