// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text.Encodings.Web;
using System.Text.Json;
using Vdo.Core;
using Vdo.Register.Fabric;

namespace Vdo.Cli;

internal sealed record VerificationReport(
    bool IsValid,
    string ErrorCode,
    VdoProof? Proof,
    int? TrustArchiveVersion,
    bool PayloadChecked,
    IReadOnlyList<AnchorCheck>? AnchorChecks,
    string? Detail)
{
    internal const string SuccessResult = "VALID_AS_EXPORTED";
    internal const string FailureResult = "INVALID";
    private const string RevokedState = "revoked";

    private static string CurrentStateNotice => CliText.Get(CliLanguage.Swedish, "notice.current_state");
    private static string HistoricalNotice => CliText.Get(CliLanguage.Swedish, "notice.historical");
    private static string RevokedNotice => CliText.Get(CliLanguage.Swedish, "notice.revoked");
    private static string AnchorNotice => CliText.Get(CliLanguage.Swedish, "notice.anchor");
    private static string SqlAnchorNotice => CliText.Get(CliLanguage.Swedish, "notice.sql_anchor");
    private static string RegisterModelNotice => CliText.Get(CliLanguage.Swedish, "notice.register_model");

    internal int ExitCode => IsValid ? 0 : CliErrorCodes.ExitCode(ErrorCode);

    internal string Message => IsValid
        ? CliText.Get(CliLanguage.Swedish, "outcome.valid_as_exported")
        : CliErrorCodes.Message(ErrorCode, CliLanguage.Swedish);

    internal static VerificationReport Success(
        VdoProof proof,
        int trustArchiveVersion,
        bool payloadChecked,
        IReadOnlyList<AnchorCheck> anchorChecks) =>
        new(true, string.Empty, proof, trustArchiveVersion, payloadChecked, anchorChecks, null);

    internal static VerificationReport Failure(string errorCode, string? detail = null) =>
        new(false, errorCode, null, null, false, null, detail);

    internal void Write(TextWriter output, bool json, CliLanguage language = CliLanguage.Swedish)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (json)
        {
            WriteJson(output);
        }
        else
        {
            WriteHuman(output, language);
        }
    }

    private void WriteHuman(TextWriter output, CliLanguage language)
    {
        WriteLabel(output, language, "label.result", IsValid ? SuccessResult : FailureResult);
        if (!IsValid)
        {
            WriteLabel(output, language, "label.error_code", ErrorCode);
            WriteLabel(output, language, "label.description", CliErrorCodes.Message(ErrorCode, language));
            if (Detail is not null)
            {
                WriteLabel(output, language, "label.detail", Detail);
            }

            output.WriteLine(CliText.Get(language, "notice.current_state"));
            return;
        }

        var proof = Proof!;
        WriteLabel(output, language, "label.description", CliText.Get(language, "outcome.valid_as_exported"));
        WriteLabel(output, language, "label.object_id", proof.Object.ObjectId.ToString("D"));
        WriteLabel(output, language, "label.state_at_export", proof.Head.State);
        WriteLabel(output, language, "label.head_sequence", proof.Head.Sequence);
        WriteLabel(output, language, "label.head_event_hash", proof.Head.EventHash);
        WriteLabel(output, language, "label.exported_at", VdoTime.Format(proof.ExportedAt));
        WriteLabel(output, language, "label.trust_archive_version", TrustArchiveVersion);
        WriteLabel(
            output,
            language,
            "label.payload_checked",
            CliText.Get(language, PayloadChecked ? "common.yes" : "common.no"));
        foreach (var check in AnchorChecks!)
        {
            output.WriteLine(CliText.Format(
                language,
                "anchor.receipt",
                check.Sequence,
                check.ProtocolVersion,
                OptionalResult(check.InclusionPathValid, language),
                OptionalResult(check.HeaderHashValid, language),
                OptionalResult(check.BatchInclusionPathValid, language),
                OptionalResult(check.PreviousOutputLinkValid, language),
                check.ConfirmationDepth,
                check.RequiredConfirmationDepth));
        }

        if (AnchorChecks.Count > 0)
        {
            output.WriteLine(CliText.Get(language, "notice.anchor"));
            if (AnchorChecks.Any(check => check.BatchId.HasValue))
            {
                output.WriteLine(CliText.Get(language, "notice.sql_anchor"));
            }
            output.WriteLine(CliText.Get(language, "notice.register_model"));
        }

        if (proof.Object.Register.Track == FabricRegisterOptions.Track)
        {
            WriteLabel(output, language, "label.fabric_guarantee", CliText.Get(language, "fabric.verified_guarantee"));
        }

        if (proof.Head.State == RevokedState)
        {
            output.WriteLine(CliText.Get(language, "notice.revoked"));
        }

        output.WriteLine(CliText.Get(language, "notice.historical"));
    }

    private static void WriteLabel(TextWriter output, CliLanguage language, string key, object? value) =>
        output.WriteLine(CliText.Format(language, "label.value", CliText.Get(language, key), value));

    private void WriteJson(TextWriter output)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            Indented = true,
        }))
        {
            writer.WriteStartObject();
            writer.WriteString("result", IsValid ? SuccessResult : FailureResult);
            if (IsValid)
            {
                writer.WriteNull("error_code");
            }
            else
            {
                writer.WriteString("error_code", ErrorCode);
            }

            writer.WriteString("message", Message);
            writer.WriteString("detail", IsValid ? null : Detail);
            writer.WriteString("object_id", IsValid ? Proof!.Object.ObjectId.ToString("D") : null);
            writer.WriteString("state", IsValid ? Proof!.Head.State : null);
            if (IsValid)
            {
                writer.WriteNumber("head_sequence", Proof!.Head.Sequence);
                writer.WriteString("head_event_hash", Proof.Head.EventHash);
                writer.WriteString("exported_at", VdoTime.Format(Proof.ExportedAt));
                writer.WriteNumber("trust_archive_version", TrustArchiveVersion!.Value);
            }
            else
            {
                writer.WriteNull("head_sequence");
                writer.WriteNull("head_event_hash");
                writer.WriteNull("exported_at");
                writer.WriteNull("trust_archive_version");
            }

            writer.WriteBoolean("payload_checked", PayloadChecked);
            writer.WriteBoolean("current_register_state_checked", false);
            writer.WriteString("current_state_notice", CurrentStateNotice);
            writer.WriteString("historical_notice", IsValid ? HistoricalNotice : null);
            writer.WriteString("revocation_notice", IsValid && Proof!.Head.State == RevokedState ? RevokedNotice : null);
            if (IsValid)
            {
                writer.WriteStartArray("anchor_checks");
                foreach (var check in AnchorChecks!)
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("sequence", check.Sequence);
                    writer.WriteString("event_hash", check.EventHash);
                    writer.WriteString("protocol_version", check.ProtocolVersion);
                    writer.WriteString("batch_id", check.BatchId?.ToString("D"));
                    writer.WriteString("batch_root", check.BatchRoot);
                    writer.WriteBoolean("commitment_matches", check.CommitmentMatches);
                    WriteOptionalCheck(writer, "batch_inclusion_path_valid", check.BatchInclusionPathValid);
                    WriteOptionalCheck(writer, "inclusion_path_valid", check.InclusionPathValid);
                    WriteOptionalCheck(writer, "header_hash_valid", check.HeaderHashValid);
                    WriteOptionalCheck(writer, "previous_output_link_valid", check.PreviousOutputLinkValid);
                    writer.WriteStartObject("depth_declared");
                    writer.WriteNumber("confirmation_depth", check.ConfirmationDepth);
                    writer.WriteNumber("required_confirmation_depth", check.RequiredConfirmationDepth);
                    writer.WriteEndObject();
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                if (AnchorChecks.Count > 0)
                {
                    writer.WriteBoolean("current_best_chain_checked", false);
                }
                else
                {
                    writer.WriteNull("current_best_chain_checked");
                }
            }
            else
            {
                writer.WriteNull("anchor_checks");
                writer.WriteNull("current_best_chain_checked");
            }

            writer.WriteString("anchor_notice", IsValid && AnchorChecks!.Count > 0 ? AnchorNotice : null);
            writer.WriteString("sql_anchor_notice", IsValid && AnchorChecks!.Any(check => check.BatchId.HasValue) ? SqlAnchorNotice : null);
            writer.WriteString("register_model_notice", IsValid && AnchorChecks!.Count > 0 ? RegisterModelNotice : null);
            if (IsValid && Proof!.Object.Register.Track == FabricRegisterOptions.Track)
            {
                writer.WriteString("fabric_guarantee", FabricReceiptVerifier.VerifiedGuarantee);
            }
            writer.WriteEndObject();
        }

        var json = System.Text.Encoding.UTF8.GetString(stream.ToArray()).Replace("\r\n", "\n", StringComparison.Ordinal);
        output.WriteLine(json);
    }

    private static void WriteOptionalCheck(Utf8JsonWriter writer, string name, bool? value)
    {
        if (value is null)
        {
            writer.WriteString(name, "not_present");
        }
        else
        {
            writer.WriteBoolean(name, value.Value);
        }
    }

    private static string OptionalResult(bool? value, CliLanguage language) => value switch
    {
        true => CliText.Get(language, "optional.valid"),
        false => CliText.Get(language, "optional.invalid"),
        null => CliText.Get(language, "optional.not_present"),
    };
}
