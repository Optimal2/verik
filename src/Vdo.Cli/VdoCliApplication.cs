// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using Vdo.Core;
using Vdo.Crypto;

namespace Vdo.Cli;

/// <summary>In-process entry point for the dependency-free offline verifier.</summary>
public static class VdoCliApplication
{
    private const int MaxTrustArchiveBytes = 1024 * 1024;
    internal const int MaxMspArchiveBytes = 1024 * 1024;

    public static int Run(string[] args, TextWriter output) =>
        Run(args, output, Environment.GetEnvironmentVariable("VDO_LANG"));

    internal static int Run(string[] args, TextWriter output, string? environmentLanguage)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        VerificationReport report;
        var language = CliLanguageSelection.Resolve(args, environmentLanguage);
        var json = args.Contains("--json", StringComparer.Ordinal);
        try
        {
            if (!language.IsValid)
            {
                throw new CliFailureException(CliErrorCodes.InvalidArguments);
            }

            if (args.Length > 0 && args[0] == "trust-entry")
            {
                output.WriteLine(TrustArchiveEntryCommand.Create(args));
                return 0;
            }

            var options = VerifyOptions.Parse(args);
            json = options.Json;
            report = Verify(options);
        }
        catch (CliFailureException exception)
        {
            report = VerificationReport.Failure(exception.ErrorCode);
        }
        catch (VdoFormatException exception)
        {
            report = VerificationReport.Failure(exception.ErrorCode);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            report = VerificationReport.Failure(CliErrorCodes.Internal);
        }

        report.Write(output, json, language.Language);
        return report.ExitCode;
    }

    private static VerificationReport Verify(VerifyOptions options)
    {
        var proofBytes = InputFileReader.ReadJson(options.ProofPath, VdoConstants.MaxJsonBytes);
        var proof = VdoJson.DeserializeProof(proofBytes);
        var trustBytes = InputFileReader.ReadJson(options.TrustPath, MaxTrustArchiveBytes);
        var archive = VdoTrustArchiveJson.Deserialize(trustBytes);
        var requiresMspArchive = FabricReceiptProfile.RequiresMspArchive(proof);
        if (requiresMspArchive != (options.MspPath is not null))
        {
            throw new CliFailureException(CliErrorCodes.InvalidArguments);
        }

        var mspArchive = options.MspPath is null ? null : FabricReceiptProfile.ReadMspArchive(options.MspPath);
        ScooterCoinReceiptProfile.VerifyEventLinkage(proof);
        var result = VdoProofCrypto.Verify(proof, archive, policy: options.SignaturePolicy);
        if (!result.IsValid)
        {
            return VerificationReport.Failure(result.ErrorCode ?? CliErrorCodes.Internal, result.Message);
        }

        if (mspArchive is not null)
        {
            FabricReceiptProfile.Verify(proof, mspArchive);
        }

        var anchorChecks = ReceiptConsistencyVerifier.Verify(proof);
        var payloadChecked = options.PayloadPath is not null;
        if (payloadChecked)
        {
            if (proof.Object.Payload is null)
            {
                throw new CliFailureException(CliErrorCodes.PayloadMismatch);
            }

            InputFileReader.VerifyPayload(options.PayloadPath!, proof.Object.Payload);
        }

        return VerificationReport.Success(proof, archive.Version, payloadChecked, anchorChecks);
    }

    private sealed record VerifyOptions(
        string ProofPath,
        string TrustPath,
        string? PayloadPath,
        string? MspPath,
        bool Json,
        VdoSignatureVerificationPolicy SignaturePolicy)
    {
        internal static VerifyOptions Parse(string[] args)
        {
            if (args.Length < 4 || args[0] != "verify")
            {
                throw new CliFailureException(CliErrorCodes.InvalidArguments);
            }

            var proofPath = args[1];
            string? trustPath = null;
            string? payloadPath = null;
            string? mspPath = null;
            var json = false;
            var languageSeen = false;
            var signaturePolicy = VdoSignatureVerificationPolicy.Default;
            var signaturePolicySeen = false;
            for (var index = 2; index < args.Length; index++)
            {
                switch (args[index])
                {
                    case "--trust" when trustPath is null && HasPathValue(args, index):
                        trustPath = args[++index];
                        break;
                    case "--payload" when payloadPath is null && HasPathValue(args, index):
                        payloadPath = args[++index];
                        break;
                    case "--msp" when mspPath is null && HasPathValue(args, index):
                        mspPath = args[++index];
                        break;
                    case "--signature-policy" when !signaturePolicySeen && HasPathValue(args, index):
                        signaturePolicy = args[++index] switch
                        {
                            "allow-hybrid" => VdoSignatureVerificationPolicy.Default,
                            "classical-only" => VdoSignatureVerificationPolicy.ClassicalOnly,
                            "require-hybrid" => VdoSignatureVerificationPolicy.HybridRequired,
                            _ => throw new CliFailureException(CliErrorCodes.InvalidArguments),
                        };
                        signaturePolicySeen = true;
                        break;
                    case "--json" when !json:
                        json = true;
                        break;
                    case "--lang" when !languageSeen && index + 1 < args.Length &&
                        CliLanguageSelection.TryParse(args[index + 1], out _):
                        languageSeen = true;
                        index++;
                        break;
                    default:
                        throw new CliFailureException(CliErrorCodes.InvalidArguments);
                }
            }

            if (string.IsNullOrWhiteSpace(proofPath) || IsOptionToken(proofPath) ||
                string.IsNullOrWhiteSpace(trustPath) ||
                payloadPath is not null && string.IsNullOrWhiteSpace(payloadPath) ||
                mspPath is not null && string.IsNullOrWhiteSpace(mspPath))
            {
                throw new CliFailureException(CliErrorCodes.InvalidArguments);
            }

            return new VerifyOptions(proofPath, trustPath, payloadPath, mspPath, json, signaturePolicy);
        }

        private static bool HasPathValue(string[] args, int optionIndex) =>
            optionIndex + 1 < args.Length && !IsOptionToken(args[optionIndex + 1]);

        private static bool IsOptionToken(string value) => value.StartsWith("--", StringComparison.Ordinal);
    }
}
