// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Globalization;
using System.Text.Json;
using Vdo.Core;

namespace Vdo.Service;

internal static class StrictRequestReader
{
    private static readonly string[] IssueFields = ["object", "event"];
    private static readonly string[] ChangeFields = ["event", "expected_previous_hash"];

    internal static async Task<IssueRequest> ReadIssueAsync(
        HttpRequest request,
        HttpRequestLimits limits,
        CancellationToken cancellationToken)
    {
        var root = await ReadObjectAsync(request, limits, VdoErrorCodes.InvalidObject, cancellationToken);
        RequireExactFields(root, IssueFields, VdoErrorCodes.InvalidObject);
        RequireObject(root, "object", VdoErrorCodes.InvalidObject);
        RequireObject(root, "event", VdoErrorCodes.InvalidObject);
        return new IssueRequest(
            VdoJson.DeserializeObject(root.GetProperty("object").GetRawText()),
            VdoJson.DeserializeEvent(root.GetProperty("event").GetRawText()));
    }

    internal static async Task<ChangeRequest> ReadChangeAsync(
        HttpRequest request,
        HttpRequestLimits limits,
        CancellationToken cancellationToken)
    {
        var root = await ReadObjectAsync(request, limits, VdoErrorCodes.InvalidEvent, cancellationToken);
        RequireExactFields(root, ChangeFields, VdoErrorCodes.InvalidEvent);
        RequireObject(root, "event", VdoErrorCodes.InvalidEvent);
        var expected = RequiredString(root, "expected_previous_hash", VdoErrorCodes.InvalidEvent);
        return new ChangeRequest(VdoJson.DeserializeEvent(root.GetProperty("event").GetRawText()), expected);
    }

    internal static string IdempotencyKey(HttpRequest request, string errorCode)
    {
        if (!request.Headers.TryGetValue("Idempotency-Key", out var values) || values.Count != 1)
        {
            throw new ApiRequestException(StatusCodes.Status400BadRequest, errorCode, "Exactly one Idempotency-Key header is required.");
        }

        var value = values[0];
        if (string.IsNullOrWhiteSpace(value) || value.Length > 256 || value != value.Trim())
        {
            throw new ApiRequestException(StatusCodes.Status400BadRequest, errorCode, "The idempotency key is invalid.");
        }

        return value;
    }

    private static async Task<JsonElement> ReadObjectAsync(
        HttpRequest request,
        HttpRequestLimits limits,
        string errorCode,
        CancellationToken cancellationToken)
    {
        RequireJsonContentType(request);
        if (request.ContentLength > limits.MaxBodyBytes)
        {
            throw TooLarge(errorCode);
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        while (true)
        {
            var read = await request.Body.ReadAsync(chunk, cancellationToken);
            if (read == 0)
            {
                break;
            }

            if (buffer.Length + read > limits.MaxBodyBytes)
            {
                throw TooLarge(errorCode);
            }

            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
        }

        if (buffer.Length == 0)
        {
            throw new ApiRequestException(StatusCodes.Status400BadRequest, errorCode, "A JSON request body is required.");
        }

        try
        {
            using var document = JsonDocument.Parse(buffer.ToArray(), new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = limits.MaxJsonDepth,
            });
            ValidateElement(document.RootElement, limits, errorCode, depth: 0);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new ApiRequestException(StatusCodes.Status400BadRequest, errorCode, "The request body must be a JSON object.");
            }

            return document.RootElement.Clone();
        }
        catch (Exception exception) when (exception is JsonException or FormatException or InvalidOperationException)
        {
            throw new ApiRequestException(StatusCodes.Status400BadRequest, errorCode, "The request body is not valid JSON.");
        }
    }

    private static void RequireJsonContentType(HttpRequest request)
    {
        if (!System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(request.ContentType, out var contentType) ||
            !string.Equals(contentType.MediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
            contentType.CharSet is { } charset && !string.Equals(charset, "utf-8", StringComparison.OrdinalIgnoreCase))
        {
            throw new ApiRequestException(
                StatusCodes.Status415UnsupportedMediaType,
                ServiceErrorCodes.UnsupportedMediaType,
                "The request body must use application/json with UTF-8 encoding.");
        }
    }

    private static ApiRequestException TooLarge(string errorCode) =>
        new(StatusCodes.Status413PayloadTooLarge, errorCode, "The JSON request body exceeds the service size limit.");

    private static void RequireObject(JsonElement value, string name, string errorCode)
    {
        if (value.GetProperty(name).ValueKind != JsonValueKind.Object)
        {
            throw new ApiRequestException(StatusCodes.Status400BadRequest, errorCode, $"The field {name} must be a JSON object.");
        }
    }

    private static string RequiredString(JsonElement value, string name, string errorCode)
    {
        var element = value.GetProperty(name);
        if (element.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(element.GetString()))
        {
            throw new ApiRequestException(StatusCodes.Status400BadRequest, errorCode, $"The field {name} must be a non-empty string.");
        }

        return element.GetString()!;
    }

    private static void RequireExactFields(JsonElement value, string[] expected, string errorCode)
    {
        var actual = value.EnumerateObject().Select(property => property.Name).ToArray();
        if (actual.Length != expected.Length || actual.Any(name => !expected.Contains(name, StringComparer.Ordinal)))
        {
            throw new ApiRequestException(StatusCodes.Status400BadRequest, errorCode, "The request fields do not match the strict v1 schema.");
        }
    }

    private static void ValidateElement(JsonElement element, HttpRequestLimits limits, string errorCode, int depth)
    {
        if (depth > limits.MaxJsonDepth)
        {
            throw new ApiRequestException(StatusCodes.Status400BadRequest, errorCode, "The JSON nesting depth exceeds the service limit.");
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (property.Name.Length > limits.MaxStringLength || names.Count >= limits.MaxCollectionSize)
                {
                    throw new ApiRequestException(StatusCodes.Status400BadRequest, errorCode, "A JSON string or collection exceeds the service limit.");
                }

                if (!names.Add(property.Name))
                {
                    throw new ApiRequestException(StatusCodes.Status400BadRequest, errorCode, "Duplicate JSON fields are not allowed.");
                }

                ValidateElement(property.Value, limits, errorCode, depth + 1);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            if (element.GetArrayLength() > limits.MaxCollectionSize)
            {
                throw new ApiRequestException(StatusCodes.Status400BadRequest, errorCode, "A JSON array exceeds the service limit.");
            }

            foreach (var child in element.EnumerateArray())
            {
                ValidateElement(child, limits, errorCode, depth + 1);
            }
        }
        else if (element.ValueKind == JsonValueKind.String && element.GetString()!.Length > limits.MaxStringLength)
        {
            throw new ApiRequestException(StatusCodes.Status400BadRequest, errorCode, "A JSON string exceeds the service limit.");
        }
    }
}

internal sealed record IssueRequest(VdoObject Object, VdoHistoryEvent Event);

internal sealed record ChangeRequest(VdoHistoryEvent Event, string ExpectedPreviousHash);
