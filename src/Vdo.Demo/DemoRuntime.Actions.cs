// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vdo.Cli;

namespace Vdo.Demo;

internal sealed partial class DemoRuntime
{
    internal async Task<DemoAction> IssueAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RequireOnlineAndReady();
            if (_object is not null)
            {
                throw new DemoRequestException(StatusCodes.Status409Conflict, "already_exists", "Demon har redan ett objekt. Återställ innan ett nytt utfärdas.");
            }

            var signed = RequireSigning().Issue(_register!);
            var response = await SendAsync(HttpMethod.Post, "/v1/objects", signed.Body, NewIdempotencyKey("issue"), cancellationToken).ConfigureAwait(false);
            RequireSuccess(response);
            _object = signed.Object;
            _lastReceipt = response.Body.GetProperty("receipt").Clone();
            await RefreshObjectAsync(cancellationToken).ConfigureAwait(false);
            var technical = new[] { Exchange("POST", "/v1/objects", signed.Request, response) };
            return new DemoAction(BuildState(), response.Body, technical);
        }
        finally
        {
            _ = _gate.Release();
        }
    }

    internal async Task<DemoAction> TransferAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RequireOnlineAndReady();
            var (value, head) = RequireObjectAndHead();
            if (head.Sequence != 0 || head.Owner != RequireSigning().Identities["alice"].Reference)
            {
                throw new DemoRequestException(StatusCodes.Status409Conflict, "invalid_event", "Det guidade steget Alice till Bob kräver ett nyutfärdat objekt.");
            }

            var transfer = RequireSigning().Transfer(value, head, "alice", "bob");
            var path = $"/v1/objects/{value.ObjectId:D}/transfers";
            var response = await SendAsync(HttpMethod.Post, path, transfer.Body, NewIdempotencyKey("transfer"), cancellationToken).ConfigureAwait(false);
            RequireSuccess(response);
            _lastReceipt = response.Body.GetProperty("receipt").Clone();
            await RefreshObjectAsync(cancellationToken).ConfigureAwait(false);

            var oldOwner = RequireSigning().Transfer(value, _head!, "alice", "carol");
            var refused = await SendAsync(HttpMethod.Post, path, oldOwner.Body, NewIdempotencyKey("old-owner"), cancellationToken).ConfigureAwait(false);
            var result = DemoJson.Element(new { transfer = response.Body, old_owner_attempt = refused.Body, old_owner_status = refused.Status });
            var technical = new[]
            {
                Exchange("POST", path, transfer.Request, response),
                Exchange("POST", path, oldOwner.Request, refused),
            };
            return new DemoAction(BuildState(), result, technical);
        }
        finally
        {
            _ = _gate.Release();
        }
    }

    internal async Task<DemoAction> ExportAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RequireOnlineAndReady();
            _ = RequireObjectAndHead();
            var (response, verification) = await ExportCoreAsync(cancellationToken).ConfigureAwait(false);
            var result = DemoJson.Element(new { proof = response.Body, verification });
            var path = $"/v1/objects/{_object!.ObjectId:D}/proof";
            return new DemoAction(BuildState(), result, [Exchange("GET", path, null, response)]);
        }
        finally
        {
            _ = _gate.Release();
        }
    }

    internal async Task<DemoVerification> VerifyAsync(VerifyRequest request, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (request.StopService && _serviceRunning)
            {
                await RequireService().StopAsync(cancellationToken).ConfigureAwait(false);
                _serviceRunning = false;
            }

            return await VerifyCoreAsync(request.Proof).ConfigureAwait(false);
        }
        finally
        {
            _ = _gate.Release();
        }
    }

    internal async Task<DemoVerification> TamperAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var original = _originalProof ?? throw ProofRequired();
            var copy = (byte[])original.Clone();
            var token = Encoding.ASCII.GetBytes("\"DEMO-1\"");
            var tokenIndex = Find(copy, token);
            if (tokenIndex < 0)
            {
                throw new DemoRequestException(StatusCodes.Status409Conflict, "invalid_object", "Demots syntetiska claim DEMO-1 saknas; ingen kopia ändrades.");
            }

            var changedIndex = tokenIndex + token.AsSpan().IndexOf((byte)'1');
            copy[changedIndex] = (byte)'2';
            var differences = original.Zip(copy).Count(pair => pair.First != pair.Second);
            if (original.Length != copy.Length || differences != 1)
            {
                throw new InvalidOperationException("The tamper operation did not change exactly one byte.");
            }

            File.WriteAllBytes(TamperedProofPath, copy);
            _tamperedProof = copy;
            return await VerifyCoreAsync("tampered").ConfigureAwait(false);
        }
        finally
        {
            _ = _gate.Release();
        }
    }

    internal async Task<DemoAction> RaceAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RequireOnlineAndReady();
            var (value, head) = RequireObjectAndHead();
            if (head.Sequence != 1 || head.Owner != RequireSigning().Identities["bob"].Reference)
            {
                throw new DemoRequestException(StatusCodes.Status409Conflict, "invalid_event", "Konkurrenssteget kräver att Bob är innehavare vid sekvens 1.");
            }

            var alice = RequireSigning().Transfer(value, head, "bob", "alice");
            var carol = RequireSigning().Transfer(value, head, "bob", "carol");
            var path = $"/v1/objects/{value.ObjectId:D}/transfers";
            var aliceTask = SendAsync(HttpMethod.Post, path, alice.Body, NewIdempotencyKey("race-alice"), cancellationToken);
            var carolTask = SendAsync(HttpMethod.Post, path, carol.Body, NewIdempotencyKey("race-carol"), cancellationToken);
            var responses = await Task.WhenAll(aliceTask, carolTask).ConfigureAwait(false);
            var winner = responses.SingleOrDefault(response => response.Status == StatusCodes.Status201Created);
            if (winner is not null)
            {
                _lastReceipt = winner.Body.GetProperty("receipt").Clone();
            }

            await RefreshObjectAsync(cancellationToken).ConfigureAwait(false);
            var result = DemoJson.Element(new
            {
                attempts = new[]
                {
                    new { recipient = "Alice", status = responses[0].Status, body = responses[0].Body },
                    new { recipient = "Carol", status = responses[1].Status, body = responses[1].Body },
                },
            });
            var technical = new[]
            {
                Exchange("POST", path, alice.Request, responses[0]),
                Exchange("POST", path, carol.Request, responses[1]),
            };
            return new DemoAction(BuildState(), result, technical);
        }
        finally
        {
            _ = _gate.Release();
        }
    }

    internal async Task<DemoAction> RevokeAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RequireOnlineAndReady();
            var (value, head) = RequireObjectAndHead();
            if (head.State == "revoked")
            {
                throw new DemoRequestException(StatusCodes.Status409Conflict, "revoked", "revoked");
            }

            var revoke = RequireSigning().Revoke(value, head);
            var path = $"/v1/objects/{value.ObjectId:D}/revocations";
            var response = await SendAsync(HttpMethod.Post, path, revoke.Body, NewIdempotencyKey("revoke"), cancellationToken).ConfigureAwait(false);
            RequireSuccess(response);
            _lastReceipt = response.Body.GetProperty("receipt").Clone();
            await RefreshObjectAsync(cancellationToken).ConfigureAwait(false);

            var actor = RequireSigning().Identities.Single(pair => pair.Value.Reference == _head!.Owner).Key;
            var recipient = actor == "alice" ? "bob" : "alice";
            var laterTransfer = RequireSigning().Transfer(value, _head!, actor, recipient);
            var transferPath = $"/v1/objects/{value.ObjectId:D}/transfers";
            var refused = await SendAsync(HttpMethod.Post, transferPath, laterTransfer.Body, NewIdempotencyKey("after-revoke"), cancellationToken).ConfigureAwait(false);
            var (export, verification) = await ExportCoreAsync(cancellationToken).ConfigureAwait(false);
            var result = DemoJson.Element(new
            {
                revocation = response.Body,
                transfer_attempt = refused.Body,
                transfer_status = refused.Status,
                proof = export.Body,
                verification,
            });
            var technical = new[]
            {
                Exchange("POST", path, revoke.Request, response),
                Exchange("POST", transferPath, laterTransfer.Request, refused),
                Exchange("GET", $"/v1/objects/{value.ObjectId:D}/proof", null, export),
            };
            return new DemoAction(BuildState(), result, technical);
        }
        finally
        {
            _ = _gate.Release();
        }
    }

    internal byte[] ProofBytes(string kind) => kind switch
    {
        "original" => _originalProof ?? throw ProofRequired(),
        "tampered" => _tamperedProof ?? throw new DemoRequestException(StatusCodes.Status404NotFound, "not_found", "Ingen manipulerad kopia har skapats."),
        _ => throw new DemoRequestException(StatusCodes.Status400BadRequest, "invalid_arguments", "Bevisvarianten måste vara original eller tampered."),
    };

    private async Task<(ApiResponse Response, JsonElement Verification)> ExportCoreAsync(CancellationToken cancellationToken)
    {
        var objectId = _object?.ObjectId ?? throw ProofRequired();
        var path = $"/v1/objects/{objectId:D}/proof";
        var response = RequireSuccess(await SendAsync(HttpMethod.Get, path, null, null, cancellationToken).ConfigureAwait(false));
        StoreOriginalProof(response.Bytes);
        var verification = await VerifyCoreAsync("original").ConfigureAwait(false);
        using var document = JsonDocument.Parse(verification.Json);
        return (response, document.RootElement.Clone());
    }

    private Task<DemoVerification> VerifyCoreAsync(string kind)
    {
        var proofPath = kind switch
        {
            "original" when _originalProof is not null => OriginalProofPath,
            "tampered" when _tamperedProof is not null => TamperedProofPath,
            "original" or "tampered" => throw ProofRequired(),
            _ => throw new DemoRequestException(StatusCodes.Status400BadRequest, "invalid_arguments", "Bevisvarianten måste vara original eller tampered."),
        };
        using var output = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
        var exitCode = VdoCliApplication.Run(["verify", proofPath, "--trust", _trustPath!, "--json"], output);
        return Task.FromResult(new DemoVerification(exitCode, VerificationJsonWithTranslationKeys(output.ToString()), _serviceRunning));
    }

    internal static string VerificationJsonWithTranslationKeys(string json)
    {
        var report = JsonNode.Parse(json) as JsonObject ?? throw new JsonException("The verifier report was not an object.");
        var errorCode = report["error_code"]?.GetValue<string>();
        report["message"] = errorCode is null ? "verification.validMessage" : $"error.{errorCode}";
        report["current_state_notice"] = "verification.currentState";
        ReplaceNoticeWithKey(report, "historical_notice", "verification.historical");
        ReplaceNoticeWithKey(report, "revocation_notice", "verification.revoked");
        ReplaceNoticeWithKey(report, "anchor_notice", "verification.anchorNotice");
        ReplaceNoticeWithKey(report, "register_model_notice", "verification.registerModelNotice");
        ReplaceNoticeWithKey(report, "sql_anchor_notice", "verification.sqlAnchorNotice");
        return report.ToJsonString();
    }

    private static void ReplaceNoticeWithKey(JsonObject report, string field, string key)
    {
        if (report[field] is not null)
        {
            report[field] = key;
        }
    }

    private void RequireOnlineAndReady()
    {
        if (!_serviceRunning)
        {
            throw Stopped();
        }
    }

    private (Vdo.Core.VdoObject Object, HeadInfo Head) RequireObjectAndHead() =>
        _object is not null && _head is not null
            ? (_object, _head)
            : throw new DemoRequestException(StatusCodes.Status409Conflict, "not_found", "Utfärda ett syntetiskt objekt före detta steg.");

    private static DemoRequestException ProofRequired() => new(
        StatusCodes.Status409Conflict,
        "not_found",
        "Exportera ett bevis från den verkliga tjänsten före offlinekontrollen.");

    private static TechnicalExchange Exchange(string method, string path, JsonElement? request, ApiResponse response) =>
        new(method, path, request, response.Status, response.Body);

    private static int Find(ReadOnlySpan<byte> bytes, ReadOnlySpan<byte> token)
    {
        for (var index = 0; index <= bytes.Length - token.Length; index++)
        {
            if (bytes.Slice(index, token.Length).SequenceEqual(token))
            {
                return index;
            }
        }

        return -1;
    }
}
