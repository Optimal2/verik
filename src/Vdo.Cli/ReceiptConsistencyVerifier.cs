// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Globalization;
using System.Text.Json;
using Vdo.Core;

namespace Vdo.Cli;

/// <summary>Checks the signed adapter payload in addition to P01/P02's common receipt checks.</summary>
internal static class ReceiptConsistencyVerifier
{
    internal static IReadOnlyList<AnchorCheck> Verify(VdoProof proof)
    {
        ArgumentNullException.ThrowIfNull(proof);
        var memoryReceipts = new List<(VdoReceipt Receipt, long RegisterSequence)>();
        foreach (var receipt in proof.Receipts)
        {
            switch (receipt.Track)
            {
                case "memory":
                    VerifyMemory(receipt, memoryReceipts);
                    break;
                case "postgresql":
                    VerifyPostgreSql(proof, receipt);
                    break;
                case FabricReceiptProfile.Track:
                case ScooterCoinReceiptProfile.Track:
                    break;
                default:
                    throw new VdoFormatException(
                        VdoErrorCodes.UnsupportedVersion,
                        "This offline verifier has no consistency profile for the receipt track.");
            }
        }

        var anchorChecks = ScooterCoinReceiptProfile.Verify(proof);

        long previousEventSequence = -1;
        long previousRegisterSequence = 0;
        foreach (var item in memoryReceipts.OrderBy(item => item.Receipt.Sequence))
        {
            if (item.Receipt.Sequence <= previousEventSequence || item.RegisterSequence <= previousRegisterSequence)
            {
                throw new VdoFormatException(
                    VdoErrorCodes.InvalidObject,
                    "Memory receipts must have unique, monotonically ordered event and register sequences.");
            }

            previousEventSequence = item.Receipt.Sequence;
            previousRegisterSequence = item.RegisterSequence;
        }

        return anchorChecks;
    }

    private static void VerifyPostgreSql(VdoProof proof, VdoReceipt receipt)
    {
        const string protocolVersion = "vdo-sql-register-v1";
        if (receipt.ProtocolVersion != protocolVersion)
        {
            throw new VdoFormatException(
                VdoErrorCodes.UnsupportedVersion,
                "The PostgreSQL receipt protocol version is not supported by this offline verifier.");
        }

        var register = proof.Object.Register;
        if (register.Track != "postgresql" || register.ProtocolVersion != protocolVersion ||
            receipt.Network != register.Network || !Guid.TryParseExact(receipt.Network, "D", out _) ||
            receipt.Role != "authoritative" || receipt.Status != "final")
        {
            throw new VdoFormatException(
                VdoErrorCodes.InvalidObject,
                "A PostgreSQL receipt must match the object register and be a final authoritative v1 receipt.");
        }

        if (receipt.Details.ValueKind != JsonValueKind.Object)
        {
            throw new VdoFormatException(VdoErrorCodes.InvalidObject, "PostgreSQL receipt details must be an object.");
        }

        var properties = receipt.Details.EnumerateObject().ToArray();
        if (properties.Length != 1 || !properties[0].NameEquals("isolation") ||
            properties[0].Value.ValueKind != JsonValueKind.String ||
            properties[0].Value.GetString() != "serializable")
        {
            throw new VdoFormatException(
                VdoErrorCodes.InvalidObject,
                "PostgreSQL receipt details must contain exactly isolation=serializable.");
        }
    }

    private static void VerifyMemory(VdoReceipt receipt, List<(VdoReceipt Receipt, long RegisterSequence)> receipts)
    {
        if (receipt.ProtocolVersion != "vdo-memory-register-v1" ||
            receipt.Role != "authoritative" || receipt.Status != "final")
        {
            throw new VdoFormatException(
                VdoErrorCodes.InvalidObject,
                "A memory receipt must use the v1 protocol and be a final authoritative receipt.");
        }

        var properties = receipt.Details.EnumerateObject().ToArray();
        if (receipt.Details.ValueKind != JsonValueKind.Object || properties.Length != 2 ||
            properties.Count(property => property.NameEquals("register_sequence")) != 1 ||
            properties.Count(property => property.NameEquals("test_only")) != 1)
        {
            throw new VdoFormatException(VdoErrorCodes.InvalidObject, "Memory receipt details do not match the v1 profile.");
        }

        var sequenceElement = receipt.Details.GetProperty("register_sequence");
        var rawSequence = sequenceElement.GetRawText();
        if (!sequenceElement.TryGetInt64(out var registerSequence) || registerSequence < 1 ||
            registerSequence > VdoConstants.MaxSafeInteger || rawSequence.Any(character => character is < '0' or > '9') ||
            rawSequence != registerSequence.ToString(CultureInfo.InvariantCulture))
        {
            throw new VdoFormatException(VdoErrorCodes.InvalidObject, "Memory register_sequence must be a positive safe integer.");
        }

        if (receipt.Details.GetProperty("test_only").ValueKind != JsonValueKind.True ||
            !receipt.Details.GetProperty("test_only").GetBoolean())
        {
            throw new VdoFormatException(VdoErrorCodes.InvalidObject, "A memory receipt must be explicitly marked test_only.");
        }

        receipts.Add((receipt, registerSequence));
    }
}
