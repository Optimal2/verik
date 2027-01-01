// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text.Json;
using Vdo.Core;

namespace Vdo.Demo;

internal static class DemoJson
{
    internal static JsonSerializerOptions Options { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = false,
    };

    internal static JsonElement Element<T>(T value) => JsonSerializer.SerializeToElement(value, Options);
}

internal sealed record RegisterInfo(
    string Adapter,
    string Track,
    string Network,
    string ProtocolVersion,
    string FinalityRule,
    bool Persistent);

internal sealed record HeadInfo(
    long Sequence,
    string EventHash,
    string State,
    KeyReference Owner,
    string ReceiptStatus);

internal sealed record DemoPublicIdentity(string Label, string Role, bool Synthetic, KeyReference Key);

internal sealed record DemoAdapterChoice(
    string Id,
    string LabelKey,
    bool Enabled,
    string? DisabledReasonKey);

internal sealed record DemoReceiptField(string LabelKey, string? Value);

internal sealed record DemoReceiptView(
    string Adapter,
    string Status,
    string DescriptionKey,
    IReadOnlyList<DemoReceiptField> Fields,
    JsonElement Raw);

internal sealed record DemoProofInfo(
    Guid ProofId,
    string Format,
    string ExportedAt,
    string State,
    long HeadSequence);

internal sealed record DemoState(
    bool ServiceRunning,
    string Adapter,
    JsonElement Register,
    IReadOnlyList<DemoPublicIdentity> Identities,
    Guid? ObjectId,
    JsonElement? Object,
    string? ObjectHash,
    JsonElement? Head,
    JsonElement? History,
    DemoProofInfo? Proof,
    JsonElement? LastReceipt,
    IReadOnlyList<DemoAdapterChoice> AdapterChoices,
    DemoReceiptView? Receipt,
    JsonElement SqlAnchoring);

internal sealed record TechnicalExchange(
    string Method,
    string Path,
    JsonElement? Request,
    int Status,
    JsonElement? Response);

internal sealed record DemoAction(
    DemoState State,
    JsonElement Result,
    IReadOnlyList<TechnicalExchange> Technical);

internal sealed record VerifyRequest(string Proof = "original", bool StopService = false);

internal sealed record AdapterSwitchRequest(string Adapter);

internal sealed record DemoVerification(int ExitCode, string Json, bool ServiceRunning);

internal sealed class DemoRequestException(
    int statusCode,
    string code,
    string message,
    IReadOnlyDictionary<string, object?>? details = null) : Exception(message)
{
    internal int StatusCode { get; } = statusCode;
    internal string Code { get; } = code;
    internal IReadOnlyDictionary<string, object?>? Details { get; } = details;
}
