// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text.Json;
using Vdo.Core;
using Vdo.Register.Fabric;

namespace Vdo.Cli;

/// <summary>Dispatches Fabric receipts to P08's offline verifier with an explicit MSP trust archive.</summary>
internal static class FabricReceiptProfile
{
    internal const string Track = FabricRegisterOptions.Track;

    internal static bool RequiresMspArchive(VdoProof proof)
    {
        ArgumentNullException.ThrowIfNull(proof);
        return proof.Object.Register.Track == Track || proof.Receipts.Any(receipt => receipt.Track == Track);
    }

    internal static FabricMspTrustArchive ReadMspArchive(string path)
    {
        var bytes = InputFileReader.ReadJson(path, VdoCliApplication.MaxMspArchiveBytes);
        try
        {
            return FabricMspTrustArchive.FromJson(bytes);
        }
        catch (VdoFormatException)
        {
            throw;
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidDataException or
            InvalidOperationException or FormatException)
        {
            throw new CliFailureException(VdoErrorCodes.InvalidObject);
        }
    }

    internal static void Verify(VdoProof proof, FabricMspTrustArchive trustArchive)
    {
        ArgumentNullException.ThrowIfNull(proof);
        ArgumentNullException.ThrowIfNull(trustArchive);
        foreach (var receipt in proof.Receipts.Where(receipt => receipt.Track == Track))
        {
            if (receipt.ProtocolVersion != FabricRegisterOptions.ProtocolVersion)
            {
                throw new VdoFormatException(
                    VdoErrorCodes.UnsupportedVersion,
                    "The Fabric receipt protocol version is not supported by this offline verifier.");
            }

            if (proof.Object.Register.Network != trustArchive.Network || receipt.Network != trustArchive.Network)
            {
                throw new CliFailureException(VdoErrorCodes.InvalidSignature);
            }

            if (DeclaredPolicyFailed(receipt, trustArchive))
            {
                throw new CliFailureException(CliErrorCodes.PolicyDenied);
            }

            if (!FabricReceiptVerifier.Verify(receipt, trustArchive))
            {
                throw new CliFailureException(VdoErrorCodes.InvalidObject);
            }
        }
    }

    private static bool DeclaredPolicyFailed(VdoReceipt receipt, FabricMspTrustArchive trustArchive)
    {
        if (!TryReadOrganizations(receipt.Details, "endorsing_organizations", out var endorsers) ||
            !TryReadOrganizations(receipt.Details, "committing_organizations", out var committers))
        {
            return false;
        }

        return trustArchive.RequiredEndorsingOrganizations.Any(required => !endorsers.Contains(required, StringComparer.Ordinal)) ||
            trustArchive.RequiredCommittingOrganizations.Any(required => !committers.Contains(required, StringComparer.Ordinal));
    }

    private static bool TryReadOrganizations(JsonElement details, string name, out string[] organizations)
    {
        organizations = [];
        if (details.ValueKind != JsonValueKind.Object || !details.TryGetProperty(name, out var value) ||
            value.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var result = new string[value.GetArrayLength()];
        for (var index = 0; index < result.Length; index++)
        {
            if (value[index].ValueKind != JsonValueKind.String || value[index].GetString() is not { } organization)
            {
                return false;
            }

            result[index] = organization;
        }

        organizations = result;
        return true;
    }
}
