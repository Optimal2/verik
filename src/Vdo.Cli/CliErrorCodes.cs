// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using Vdo.Core;

namespace Vdo.Cli;

internal static class CliErrorCodes
{
    internal const string InvalidArguments = "invalid_arguments";
    internal const string InputUnavailable = "input_unavailable";
    internal const string InputTooLarge = "input_too_large";
    internal const string PayloadMismatch = "payload_mismatch";
    internal const string InvalidAnchorCommitment = "invalid_anchor_commitment";
    internal const string ReceiptEventMismatch = "receipt_event_mismatch";
    internal const string InvalidAnchorInclusion = "invalid_anchor_inclusion";
    internal const string InvalidAnchorHeader = "invalid_anchor_header";
    internal const string MalformedAnchorReceipt = "malformed_anchor_receipt";
    internal const string PolicyDenied = "policy_denied";
    internal const string Internal = "internal";

    internal static int ExitCode(string errorCode) => errorCode switch
    {
        InvalidArguments => 2,
        InputUnavailable => 3,
        InputTooLarge => 4,
        VdoErrorCodes.InvalidObject => 10,
        VdoErrorCodes.InvalidEvent => 11,
        VdoErrorCodes.InvalidSignature => 12,
        VdoErrorCodes.NotFinal => 13,
        VdoErrorCodes.UnsupportedVersion => 14,
        VdoErrorCodes.UnsupportedAlgorithm => 15,
        VdoErrorCodes.WrongOwner => 16,
        VdoErrorCodes.Revoked => 17,
        VdoErrorCodes.StaleHead => 18,
        VdoErrorCodes.ConflictingTransfer => 19,
        PayloadMismatch => 20,
        InvalidAnchorCommitment => 21,
        ReceiptEventMismatch => 22,
        InvalidAnchorInclusion => 23,
        InvalidAnchorHeader => 24,
        MalformedAnchorReceipt => 25,
        PolicyDenied => 27,
        _ => 70,
    };

    internal static string Message(string errorCode, CliLanguage language) => CliText.Error(language, errorCode);
}

internal sealed class CliFailureException(string errorCode)
    : Exception(CliErrorCodes.Message(errorCode, CliLanguage.Swedish))
{
    internal string ErrorCode { get; } = errorCode;
}
