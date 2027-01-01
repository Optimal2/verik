// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Globalization;
using Vdo.Core;
using Vdo.Register.Abstractions;

namespace Vdo.Service;

internal static class ServiceText
{
    private static readonly Dictionary<string, (string English, string Swedish)> ResourceTable = new(StringComparer.Ordinal)
    {
        ["error.not_found"] = Text("The requested resource was not found.", "Den efterfrågade resursen finns inte."),
        ["error.invalid_object"] = Text("The object or request is invalid.", "Objektet eller begäran är ogiltig."),
        ["error.invalid_event"] = Text("The event or request is invalid.", "Händelsen eller begäran är ogiltig."),
        ["error.invalid_signature"] = Text(
            "The signature or trust policy check failed.",
            "Signaturen eller kontrollen mot tillitspolicyn misslyckades."),
        ["error.wrong_owner"] = Text(
            "The transfer actor is not the current owner.",
            "Aktören för överlåtelsen är inte den aktuella innehavaren."),
        ["error.revoked"] = Text("The object is terminally revoked.", "Objektet är terminalt återkallat."),
        ["error.stale_head"] = Text("The expected head is stale.", "Det förväntade huvudet är inaktuellt."),
        ["error.conflicting_transfer"] = Text(
            "Another transfer won from the expected head.",
            "En annan överlåtelse vann från det förväntade huvudet."),
        ["error.idempotency_conflict"] = Text(
            "The idempotency key is bound to another request.",
            "Idempotensnyckeln är bunden till en annan begäran."),
        ["error.not_final"] = Text(
            "A final authoritative receipt is required.",
            "Ett slutligt auktoritativt kvitto krävs."),
        ["error.register_unavailable"] = Text(
            "The configured register is unavailable.",
            "Det konfigurerade registret är inte tillgängligt."),
        ["error.policy_denied"] = Text(
            "The configured policy denied the request.",
            "Den konfigurerade policyn nekade begäran."),
        ["error.unsupported_version"] = Text(
            "The format or protocol version is unsupported.",
            "Format- eller protokollversionen stöds inte."),
        ["error.unsupported_algorithm"] = Text(
            "The requested algorithm is unsupported.",
            "Den begärda algoritmen stöds inte."),
        ["error.internal"] = Text("The request could not be completed.", "Begäran kunde inte slutföras."),
        ["request.body_too_large"] = Text(
            "The JSON request body exceeds the service size limit.",
            "JSON-begärans brödtext överskrider tjänstens storleksgräns."),
        ["request.timeout"] = Text("The request exceeded its time limit.", "Begäran överskred sin tidsgräns."),
        ["request.object_id"] = Text(
            "The object id must be a lowercase canonical UUID.",
            "Objekt-ID:t måste vara ett kanoniskt UUID med gemener."),
        ["request.no_query"] = Text(
            "This resource does not accept query fields.",
            "Den här resursen accepterar inte frågefält."),
        ["request.history_fields"] = Text(
            "History query fields are not canonical.",
            "Historikens frågefält är inte kanoniska."),
        ["request.history_bounds"] = Text("History page bounds are invalid.", "Historiksidans gränser är ogiltiga."),
        ["request.history_integers"] = Text(
            "History page values must be canonical integers.",
            "Historiksidans värden måste vara kanoniska heltal."),
        ["request.idempotency_required"] = Text(
            "Exactly one Idempotency-Key header is required.",
            "Exakt ett Idempotency-Key-huvud krävs."),
        ["request.idempotency_invalid"] = Text("The idempotency key is invalid.", "Idempotensnyckeln är ogiltig."),
        ["request.body_required"] = Text("A JSON request body is required.", "En JSON-begärans brödtext krävs."),
        ["request.body_object"] = Text(
            "The request body must be a JSON object.",
            "Begärans brödtext måste vara ett JSON-objekt."),
        ["request.body_json"] = Text("The request body is not valid JSON.", "Begärans brödtext är inte giltig JSON."),
        ["request.content_type"] = Text(
            "The request body must use application/json with UTF-8 encoding.",
            "Begärans brödtext måste använda application/json med UTF-8-kodning."),
        ["request.strict_schema"] = Text(
            "The request fields do not match the strict v1 schema.",
            "Begärans fält matchar inte det strikta v1-schemat."),
        ["request.json_depth"] = Text(
            "The JSON nesting depth exceeds the service limit.",
            "JSON-nästlingsdjupet överskrider tjänstens gräns."),
        ["request.json_string_collection"] = Text(
            "A JSON string or collection exceeds the service limit.",
            "En JSON-sträng eller -samling överskrider tjänstens gräns."),
        ["request.json_duplicate"] = Text("Duplicate JSON fields are not allowed.", "Dubbletter av JSON-fält är inte tillåtna."),
        ["request.json_array"] = Text("A JSON array exceeds the service limit.", "En JSON-array överskrider tjänstens gräns."),
        ["request.json_string"] = Text("A JSON string exceeds the service limit.", "En JSON-sträng överskrider tjänstens gräns."),
        ["request.field_object"] = Text(
            "The field {0} must be a JSON object.",
            "Fältet {0} måste vara ett JSON-objekt."),
        ["request.field_string"] = Text(
            "The field {0} must be a non-empty string.",
            "Fältet {0} måste vara en icke-tom sträng."),
        ["authentication.required"] = Text(
            "Synthetic development authentication is required.",
            "Syntetisk utvecklarautentisering krävs."),
        ["authentication.forbidden"] = Text(
            "The development identity is not authorised for this resource.",
            "Utvecklaridentiteten är inte auktoriserad för den här resursen."),
    };

    private static readonly Dictionary<string, string> ErrorKeys = new(StringComparer.Ordinal)
    {
        [RegisterErrorCodes.NotFound] = "error.not_found",
        [RegisterErrorCodes.InvalidObject] = "error.invalid_object",
        [RegisterErrorCodes.InvalidEvent] = "error.invalid_event",
        [RegisterErrorCodes.InvalidSignature] = "error.invalid_signature",
        [RegisterErrorCodes.WrongOwner] = "error.wrong_owner",
        [RegisterErrorCodes.Revoked] = "error.revoked",
        [RegisterErrorCodes.StaleHead] = "error.stale_head",
        [RegisterErrorCodes.ConflictingTransfer] = "error.conflicting_transfer",
        [RegisterErrorCodes.IdempotencyConflict] = "error.idempotency_conflict",
        [RegisterErrorCodes.NotFinal] = "error.not_final",
        [RegisterErrorCodes.RegisterUnavailable] = "error.register_unavailable",
        [RegisterErrorCodes.PolicyDenied] = "error.policy_denied",
        [RegisterErrorCodes.UnsupportedVersion] = "error.unsupported_version",
        [RegisterErrorCodes.UnsupportedAlgorithm] = "error.unsupported_algorithm",
    };

    private static readonly Dictionary<string, string> KeysByEnglishTitle = ResourceTable.ToDictionary(
        pair => pair.Value.English,
        pair => pair.Key,
        StringComparer.Ordinal);

    internal static string Title(string errorCode) =>
        ResourceTable[ErrorKeys.TryGetValue(errorCode, out var key) ? key : "error.internal"].English;

    internal static string Localize(string title, string? acceptLanguage)
    {
        if (SelectLanguage(acceptLanguage) == "en")
        {
            return title;
        }

        if (KeysByEnglishTitle.TryGetValue(title, out var key))
        {
            return ResourceTable[key].Swedish;
        }

        foreach (var dynamicKey in new[] { "request.field_object", "request.field_string" })
        {
            var english = ResourceTable[dynamicKey].English;
            var prefix = english[..english.IndexOf("{0}", StringComparison.Ordinal)];
            var suffix = english[(english.IndexOf("{0}", StringComparison.Ordinal) + 3)..];
            if (title.StartsWith(prefix, StringComparison.Ordinal) && title.EndsWith(suffix, StringComparison.Ordinal))
            {
                var field = title[prefix.Length..^suffix.Length];
                return string.Format(CultureInfo.InvariantCulture, ResourceTable[dynamicKey].Swedish, field);
            }
        }

        return title;
    }

    internal static string SelectLanguage(string? acceptLanguage)
    {
        if (string.IsNullOrWhiteSpace(acceptLanguage))
        {
            return "en";
        }

        var candidates = new List<(string Language, double Quality, int Index)>();
        var parts = acceptLanguage.Split(',');
        for (var index = 0; index < parts.Length; index++)
        {
            var segments = parts[index].Split(';');
            var tag = segments[0].Trim();
            var language = tag.Equals("sv", StringComparison.OrdinalIgnoreCase) ||
                tag.StartsWith("sv-", StringComparison.OrdinalIgnoreCase)
                ? "sv"
                : tag.Equals("en", StringComparison.OrdinalIgnoreCase) ||
                    tag.StartsWith("en-", StringComparison.OrdinalIgnoreCase)
                    ? "en"
                    : null;
            if (language is null)
            {
                continue;
            }

            var quality = 1.0;
            var valid = true;
            foreach (var parameter in segments.Skip(1))
            {
                var pair = parameter.Split('=', 2);
                if (pair.Length == 2 && pair[0].Trim().Equals("q", StringComparison.OrdinalIgnoreCase) &&
                    (!double.TryParse(pair[1].Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out quality) ||
                        quality is < 0 or > 1))
                {
                    valid = false;
                    break;
                }
            }

            if (valid && quality > 0)
            {
                candidates.Add((language, quality, index));
            }
        }

        return candidates.Count == 0
            ? "en"
            : candidates.OrderByDescending(candidate => candidate.Quality).ThenBy(candidate => candidate.Index).First().Language;
    }

    private static (string English, string Swedish) Text(string english, string swedish) => (english, swedish);
}
