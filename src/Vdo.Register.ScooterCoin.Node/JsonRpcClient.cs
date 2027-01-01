// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Vdo.Register.Abstractions;

namespace Vdo.Register.ScooterCoin.Node;

internal sealed class RpcTransportException : Exception
{
    internal RpcTransportException()
        : base("The ScooterCoin node is unavailable.")
    {
    }
}

internal sealed class RpcCallException : Exception
{
    internal RpcCallException(int rpcCode)
        : base("The ScooterCoin node rejected the request.")
    {
        RpcCode = rpcCode;
    }

    internal int RpcCode { get; }
}

internal sealed class JsonRpcClient
{
    internal const int MaxResponseBytes = 1024 * 1024;

    private static readonly JsonSerializerOptions SerializerOptions = new() { PropertyNamingPolicy = null };
    private readonly HttpClient _httpClient;
    private readonly ScooterCoinRpcOptions _options;
    private readonly ScooterCoinRpcNodeOptions _node;
    private readonly string _basicCredentials;
    private long _nextId;

    internal JsonRpcClient(HttpClient httpClient, ScooterCoinRpcOptions options, ScooterCoinRpcNodeOptions node)
    {
        _httpClient = httpClient;
        _options = options;
        _node = node;
        _basicCredentials = Convert.ToBase64String(Encoding.UTF8.GetBytes(node.RpcUser + ":" + node.Password));
    }

    internal async Task<JsonElement> Invoke(
        string method,
        object?[] parameters,
        bool idempotentRead,
        bool wallet,
        CancellationToken cancellationToken)
    {
        var attempts = idempotentRead ? _options.MaxReadRetries + 1 : 1;
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            try
            {
                return await InvokeOnce(method, parameters, wallet, cancellationToken).ConfigureAwait(false);
            }
            catch (RpcTransportException) when (attempt < attempts)
            {
                await Delay(cancellationToken).ConfigureAwait(false);
            }
            catch (RpcCallException exception) when (exception.RpcCode == -28)
            {
                if (attempt >= attempts)
                {
                    throw new RpcTransportException();
                }

                await Delay(cancellationToken).ConfigureAwait(false);
            }
        }

        throw new RpcTransportException();
    }

    private async Task Delay(CancellationToken cancellationToken)
    {
        if (_options.RetryDelay > TimeSpan.Zero)
        {
            await Task.Delay(_options.RetryDelay, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<JsonElement> InvokeOnce(
        string method,
        object?[] parameters,
        bool wallet,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.RequestTimeout);
        long id = Interlocked.Increment(ref _nextId);
        var requestBody = new Dictionary<string, object?>
        {
            ["jsonrpc"] = "1.0",
            ["id"] = id,
            ["method"] = method,
            ["params"] = parameters,
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, RequestUri(wallet));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", _basicCredentials);
        request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(requestBody, SerializerOptions));
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException ||
            exception is TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new RpcTransportException();
        }

        using (response)
        {
            if (response.RequestMessage?.RequestUri is Uri responseUri && responseUri != request.RequestUri)
            {
                // Also reject a redirect followed by an injected/custom HttpClient handler.
                throw new RpcTransportException();
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                throw new RegisterException(RegisterErrorCodes.PolicyDenied);
            }

            // Bitcoin-family nodes answer a JSON-RPC error with HTTP 400, 404 or 500 and the error object in the
            // body. Such a response is read below; any other failed status, or one without a well-formed error
            // object for this request, stays transient for failover. No node response text is exposed.
            bool httpSuccess = response.IsSuccessStatusCode;
            if (!httpSuccess && response.StatusCode is not (HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.InternalServerError))
            {
                throw new RpcTransportException();
            }

            JsonDocument document;
            try
            {
                document = await ParseResponse(response, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is JsonException or IOException ||
                exception is TaskCanceledException && !cancellationToken.IsCancellationRequested)
            {
                throw new RpcTransportException();
            }

            using (document)
            {
                JsonElement root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("error", out JsonElement error))
                {
                    throw new RpcTransportException();
                }

                if (!root.TryGetProperty("id", out JsonElement responseId) ||
                    !responseId.TryGetInt64(out long parsedId) || parsedId != id)
                {
                    throw new RpcTransportException();
                }

                if (error.ValueKind != JsonValueKind.Null)
                {
                    bool hasCode = error.ValueKind == JsonValueKind.Object &&
                        error.TryGetProperty("code", out JsonElement codeElement) &&
                        codeElement.TryGetInt32(out int parsed);
                    int code = hasCode ? error.GetProperty("code").GetInt32() : -1;
                    if (!httpSuccess && !hasCode)
                    {
                        throw new RpcTransportException();
                    }

                    throw new RpcCallException(code);
                }

                if (!httpSuccess)
                {
                    throw new RpcTransportException();
                }

                if (!root.TryGetProperty("result", out JsonElement result))
                {
                    throw new RpcTransportException();
                }

                return result.Clone();
            }
        }
    }

    private static async Task<JsonDocument> ParseResponse(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength > MaxResponseBytes)
        {
            throw new RpcTransportException();
        }

        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffered = new MemoryStream();
        byte[] buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            while (true)
            {
                int remaining = MaxResponseBytes + 1 - (int)buffered.Length;
                int read = await stream.ReadAsync(
                    buffer.AsMemory(0, Math.Min(buffer.Length, remaining)), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                buffered.Write(buffer, 0, read);
                if (buffered.Length > MaxResponseBytes)
                {
                    throw new RpcTransportException();
                }
            }

            return JsonDocument.Parse(buffered.ToArray());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private Uri RequestUri(bool wallet)
    {
        if (!wallet)
        {
            return _node.RpcUrl;
        }

        var builder = new UriBuilder(_node.RpcUrl);
        string basePath = builder.Path.TrimEnd('/');
        string walletName = _node.WalletName ?? _options.WalletName;
        builder.Path = basePath + "/wallet/" + Uri.EscapeDataString(walletName);
        return builder.Uri;
    }
}
