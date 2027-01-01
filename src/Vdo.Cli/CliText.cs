// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Globalization;
using Vdo.Core;

namespace Vdo.Cli;

internal enum CliLanguage
{
    Swedish,
    English,
}

internal sealed record CliLanguageSelection(CliLanguage Language, bool IsValid)
{
    internal static CliLanguageSelection Resolve(string[] args, string? environmentLanguage)
    {
        ArgumentNullException.ThrowIfNull(args);
        var flagFound = false;
        var flagLanguage = CliLanguage.Swedish;
        var valid = true;
        for (var index = 0; index < args.Length; index++)
        {
            if (args[index] != "--lang")
            {
                continue;
            }

            if (flagFound || index + 1 >= args.Length || !TryParse(args[index + 1], out flagLanguage))
            {
                valid = false;
                break;
            }

            flagFound = true;
            index++;
        }

        if (flagFound || !valid)
        {
            return new CliLanguageSelection(flagLanguage, valid);
        }

        if (string.IsNullOrWhiteSpace(environmentLanguage))
        {
            return new CliLanguageSelection(CliLanguage.Swedish, true);
        }

        return TryParse(environmentLanguage.Trim(), out var environmentChoice)
            ? new CliLanguageSelection(environmentChoice, true)
            : new CliLanguageSelection(CliLanguage.Swedish, false);
    }

    internal static bool TryParse(string value, out CliLanguage language)
    {
        switch (value)
        {
            case "sv":
                language = CliLanguage.Swedish;
                return true;
            case "en":
                language = CliLanguage.English;
                return true;
            default:
                language = CliLanguage.Swedish;
                return false;
        }
    }
}

internal static class CliText
{
    private static readonly Dictionary<string, Dictionary<CliLanguage, string>> ResourceTable =
        new(StringComparer.Ordinal)
        {
            ["label.value"] = Text("{0}: {1}", "{0}: {1}"),
            ["label.result"] = Text("Resultat", "Result"),
            ["label.error_code"] = Text("Felkod", "Error code"),
            ["label.description"] = Text("Beskrivning", "Description"),
            ["label.detail"] = Text("Detalj", "Detail"),
            ["label.object_id"] = Text("Objekt-ID", "Object ID"),
            ["label.state_at_export"] = Text("Tillstånd vid exporten", "State at export"),
            ["label.head_sequence"] = Text("Huvudsekvens", "Head sequence"),
            ["label.head_event_hash"] = Text("Huvudets händelsehash", "Head event hash"),
            ["label.exported_at"] = Text("Exporttid", "Export time"),
            ["label.trust_archive_version"] = Text("Tillitsarkivversion", "Trust archive version"),
            ["label.payload_checked"] = Text("Originalfil kontrollerad", "Original file checked"),
            ["label.fabric_guarantee"] = Text("Fabric-garanti", "Fabric guarantee"),
            ["common.yes"] = Text("ja", "yes"),
            ["common.no"] = Text("nej", "no"),
            ["outcome.valid_as_exported"] = Text(
                "Bevisets struktur, hashar, historik, signaturer, tillit och kvitton är giltiga vid exporttiden.",
                "The proof's structure, hashes, history, signatures, trust and receipts are valid as exported."),
            ["notice.current_state"] = Text(
                "Nuvarande registertillstånd har inte kontrollerats.",
                "The current register state has not been checked."),
            ["notice.historical"] = Text(
                "Beviset gäller historiken vid exporttiden. Nuvarande registertillstånd har inte kontrollerats.",
                "The proof covers the history at export time. The current register state has not been checked."),
            ["notice.revoked"] = Text(
                "Objektet var återkallat vid exporttiden. Resultatet är inte ett godkännande för fortsatt användning.",
                "The object was revoked at export time. The result is not an approval for continued use."),
            ["notice.anchor"] = Text(
                "ScooterCoin-åtagandet är kontrollerat som exporterat. Detta bevisar inte att blocket finns på den aktuella bästa kedjan eller att registrets tillstånd är aktuellt.",
                "The ScooterCoin commitment is checked as exported. This does not prove that the block is on the current best chain or that the register state is current."),
            ["notice.sql_anchor"] = Text(
                "För en SQL-batch är händelsehashens gren till batchroten och transaktionens gren till blockheadern kontrollerade. Detta visar batchrotens existens i blockheadern vid exporttiden, inte aktuell bästa kedja, aktuellt registerägande eller anspråkens sanningshalt.",
                "For a SQL batch, the event hash's branch to the batch root and the transaction's branch to the block header are checked. This shows the batch root's presence in the block header at export time, not the current best chain, current register ownership or the truth of the claims."),
            ["notice.register_model"] = Text(
                "Ett hashkvitto är inte ett auktoritativt register. Klientvaliderad överlåtelse kontrolleras separat genom objektutgångarnas händelse-, ägar- och utgiftskedja.",
                "A hash receipt is not an authoritative register. Client-validated transfer is checked separately through the object outputs' event, owner and spending chain."),
            ["anchor.receipt"] = Text(
                "ScooterCoin-kvitto sekvens {0} ({1}): åtagande matchar; Merkle-inkludering: {2}; blockheaderhash: {3}; batch-Merkle-gren: {4}; föregående objektutgång: {5}; deklarerat djup: {6}; krävt djup: {7}.",
                "ScooterCoin receipt sequence {0} ({1}): commitment matches; Merkle inclusion: {2}; block header hash: {3}; batch Merkle branch: {4}; previous object output: {5}; declared depth: {6}; required depth: {7}."),
            ["optional.valid"] = Text("kontrollerad och giltig", "checked and valid"),
            ["optional.invalid"] = Text("ogiltig", "invalid"),
            ["optional.not_present"] = Text("ingår inte i kvittot", "not present in the receipt"),
            ["fabric.verified_guarantee"] = Text(
                "Verifierat att transaktionen är VALID i det hashbundna blocket och att de konfigurerade MSP-attesterna är giltiga. Organisationernas oberoende har inte bedömts.",
                "Verified that the transaction is VALID in the hash-bound block and that the configured MSP attestations are valid. Organisational independence has not been assessed."),
            ["error.invalid_arguments"] = Text(
                "Kommandoraden är ogiltig. Använd: vdo verify <bevis.json> --trust <tillitsarkiv.json> [--payload <fil>] [--msp <msp-arkiv.json>] [--json] [--lang en|sv].",
                "The command line is invalid. Use: vdo verify <proof.json> --trust <trust-archive.json> [--payload <file>] [--msp <msp-archive.json>] [--json] [--lang en|sv]."),
            ["error.input_unavailable"] = Text(
                "En angiven fil saknas eller kan inte läsas.",
                "A specified file is missing or cannot be read."),
            ["error.input_too_large"] = Text(
                "En JSON-fil överskrider formatets storleksgräns.",
                "A JSON file exceeds the format's size limit."),
            ["error.invalid_object"] = Text(
                "Beviset eller tillitsarkivet har ogiltig struktur eller en ogiltig hashbindning.",
                "The proof or trust archive has an invalid structure or hash binding."),
            ["error.invalid_event"] = Text(
                "Historiken, händelsehasharna eller det deklarerade huvudet är ogiltiga.",
                "The history, event hashes or declared head is invalid."),
            ["error.invalid_signature"] = Text(
                "En signatur eller tillitsbindning är ogiltig.",
                "A signature or trust binding is invalid."),
            ["error.not_final"] = Text(
                "Ett slutligt auktoritativt kvitto för exporthuvudet saknas.",
                "A final authoritative receipt for the export head is missing."),
            ["error.unsupported_version"] = Text(
                "En format- eller protokollversion stöds inte av denna verifierare.",
                "A format or protocol version is not supported by this verifier."),
            ["error.unsupported_algorithm"] = Text(
                "En hash- eller signaturalgoritm stöds inte av denna verifierare.",
                "A hash or signature algorithm is not supported by this verifier."),
            ["error.wrong_owner"] = Text(
                "En överlåtelse är inte signerad av den historiska innehavaren.",
                "A transfer is not signed by the historical owner."),
            ["error.revoked"] = Text(
                "Objektet är återkallat och kontrollen kan inte godkännas.",
                "The object is revoked and the check cannot be approved."),
            ["error.stale_head"] = Text(
                "En händelse pekar på ett föråldrat huvud.",
                "An event references a stale head."),
            ["error.conflicting_transfer"] = Text(
                "Historiken innehåller en konkurrerande överlåtelse.",
                "The history contains a conflicting transfer."),
            ["error.payload_mismatch"] = Text(
                "Originalfilens byteantal eller SHA-256-hash matchar inte objektets payload-bindning.",
                "The original file's byte count or SHA-256 hash does not match the object's payload binding."),
            ["error.invalid_anchor_commitment"] = Text(
                "ScooterCoin-transaktionens åtagande matchar inte den händelse eller mottagare som kvittot avser.",
                "The ScooterCoin transaction commitment does not match the event or recipient named by the receipt."),
            ["error.receipt_event_mismatch"] = Text(
                "Ett ScooterCoin-kvitto pekar inte på rätt objekt, händelsehash och sekvens.",
                "A ScooterCoin receipt does not reference the correct object, event hash and sequence."),
            ["error.invalid_anchor_inclusion"] = Text(
                "ScooterCoin-kvittots Merkle-gren bevisar inte transaktionens inkludering i blockheaderns Merkle-rot.",
                "The ScooterCoin receipt's Merkle branch does not prove the transaction's inclusion in the block header's Merkle root."),
            ["error.invalid_anchor_header"] = Text(
                "ScooterCoin-blockheaderns hash eller höjd matchar inte kvittots blockreferens.",
                "The ScooterCoin block header hash or height does not match the receipt's block reference."),
            ["error.malformed_anchor_receipt"] = Text(
                "ScooterCoin-kvittot har ogiltiga eller ofullständiga adapteruppgifter.",
                "The ScooterCoin receipt has invalid or incomplete adapter details."),
            ["error.policy_denied"] = Text(
                "Fabric-kvittots organisationer uppfyller inte MSP-arkivets uttryckliga policy.",
                "The Fabric receipt's organisations do not satisfy the MSP archive's explicit policy."),
            ["error.internal"] = Text(
                "Verifieringen kunde inte slutföras på grund av ett internt fel.",
                "Verification could not be completed because of an internal error."),
        };

    internal static IReadOnlyDictionary<string, Dictionary<CliLanguage, string>> Entries => ResourceTable;

    internal static string Get(CliLanguage language, string key) => ResourceTable[key][language];

    internal static string Format(CliLanguage language, string key, params object?[] arguments) =>
        string.Format(CultureInfo.InvariantCulture, Get(language, key), arguments);

    internal static string Error(CliLanguage language, string errorCode)
    {
        var key = ResourceTable.ContainsKey("error." + errorCode) ? "error." + errorCode : "error.internal";
        return Get(language, key);
    }

    internal static IReadOnlyCollection<string> StableErrorCodes() =>
    [
        CliErrorCodes.InvalidArguments,
        CliErrorCodes.InputUnavailable,
        CliErrorCodes.InputTooLarge,
        VdoErrorCodes.InvalidObject,
        VdoErrorCodes.InvalidEvent,
        VdoErrorCodes.InvalidSignature,
        VdoErrorCodes.NotFinal,
        VdoErrorCodes.UnsupportedVersion,
        VdoErrorCodes.UnsupportedAlgorithm,
        VdoErrorCodes.WrongOwner,
        VdoErrorCodes.Revoked,
        VdoErrorCodes.StaleHead,
        VdoErrorCodes.ConflictingTransfer,
        CliErrorCodes.PayloadMismatch,
        CliErrorCodes.InvalidAnchorCommitment,
        CliErrorCodes.ReceiptEventMismatch,
        CliErrorCodes.InvalidAnchorInclusion,
        CliErrorCodes.InvalidAnchorHeader,
        CliErrorCodes.MalformedAnchorReceipt,
        CliErrorCodes.PolicyDenied,
        CliErrorCodes.Internal,
    ];

    private static Dictionary<CliLanguage, string> Text(string swedish, string english) =>
        new()
        {
            [CliLanguage.Swedish] = swedish,
            [CliLanguage.English] = english,
        };
}
