// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Vdo.Core;

namespace Vdo.Demo;

internal sealed record ApiResponse(int Status, JsonElement Body, byte[] Bytes);

internal sealed partial class DemoRuntime
{
    private async Task<ApiResponse> SendAsync(
        HttpMethod method,
        string path,
        byte[]? body,
        string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        if (!_serviceRunning)
        {
            throw Stopped();
        }

        var client = _client ?? throw Stopped();
        using var request = new HttpRequestMessage(method, path);
        if (!string.IsNullOrWhiteSpace(idempotencyKey))
        {
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        }

        if (body is not null)
        {
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        if (bytes.Length > VdoConstants.MaxJsonBytes)
        {
            throw new DemoRequestException(StatusCodes.Status502BadGateway, "internal", "Tjänstens svar överstiger demon:s lokala storleksgräns.");
        }

        using var document = JsonDocument.Parse(bytes);
        return new ApiResponse((int)response.StatusCode, document.RootElement.Clone(), bytes);
    }

    private static ApiResponse RequireSuccess(ApiResponse response)
    {
        if (response.Status is >= 200 and < 300)
        {
            return response;
        }

        var code = response.Body.TryGetProperty("code", out var codeElement) ? codeElement.GetString() : null;
        code = string.IsNullOrWhiteSpace(code) ? "internal" : code;
        var details = new Dictionary<string, object?> { ["api_response"] = response.Body };
        throw new DemoRequestException(response.Status, code, code, details);
    }

    private async Task RefreshRegisterAsync(CancellationToken cancellationToken)
    {
        var response = RequireSuccess(await SendAsync(HttpMethod.Get, "/v1/register", null, null, cancellationToken).ConfigureAwait(false));
        _register = JsonSerializer.Deserialize<RegisterInfo>(response.Body, DemoJson.Options)
            ?? throw new JsonException("The register response was null.");
        _registerElement = response.Body;
    }

    private async Task RefreshObjectAsync(CancellationToken cancellationToken)
    {
        var objectId = _object?.ObjectId ?? throw new InvalidOperationException("No object is active.");
        var objectResponse = RequireSuccess(await SendAsync(HttpMethod.Get, $"/v1/objects/{objectId:D}", null, null, cancellationToken).ConfigureAwait(false));
        var headResponse = RequireSuccess(await SendAsync(HttpMethod.Get, $"/v1/objects/{objectId:D}/head", null, null, cancellationToken).ConfigureAwait(false));
        var historyResponse = RequireSuccess(await SendAsync(HttpMethod.Get, $"/v1/objects/{objectId:D}/history?after_sequence=-1&limit=1000", null, null, cancellationToken).ConfigureAwait(false));
        _object = VdoJson.DeserializeObject(objectResponse.Body.GetProperty("object").GetRawText());
        _objectElement = objectResponse.Body.GetProperty("object").Clone();
        _objectHash = objectResponse.Body.GetProperty("object_hash").GetString();
        _head = JsonSerializer.Deserialize<HeadInfo>(headResponse.Body, DemoJson.Options)
            ?? throw new JsonException("The head response was null.");
        _headElement = headResponse.Body;
        foreach (var item in historyResponse.Body.GetProperty("events").EnumerateArray())
        {
            _ = VdoJson.DeserializeEvent(item.GetRawText());
        }

        _historyElement = historyResponse.Body.GetProperty("events").Clone();
    }

    private void StoreOriginalProof(byte[] bytes)
    {
        var proof = VdoJson.DeserializeProof(bytes);
        File.WriteAllBytes(OriginalProofPath, bytes);
        _originalProof = bytes;
        _tamperedProof = null;
        if (File.Exists(TamperedProofPath))
        {
            File.Delete(TamperedProofPath);
        }

        _proofInfo = new DemoProofInfo(
            proof.ProofId,
            proof.Format,
            VdoTime.Format(proof.ExportedAt),
            proof.Head.State,
            proof.Head.Sequence);
    }

    private string OriginalProofPath => Path.Combine(_sessionDirectory ?? throw new InvalidOperationException("No demo session exists."), "original.vdo-proof.json");

    private string TamperedProofPath => Path.Combine(_sessionDirectory ?? throw new InvalidOperationException("No demo session exists."), "tampered.vdo-proof.json");

    private static string NewIdempotencyKey(string operation) => $"demo-{operation}-{Guid.NewGuid():N}";
}
