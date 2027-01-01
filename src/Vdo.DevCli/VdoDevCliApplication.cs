// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using Vdo.Cli;
using Vdo.Core;

namespace Vdo.DevCli;

/// <summary>Entry point for the synthetic tutorial client; the offline verifier remains a separate executable.</summary>
public static class VdoDevCliApplication
{
    public static int Run(string[] args, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        VerificationReport report;
        try
        {
            return DevClientCommand.Run(args, output);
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

        report.Write(output, json: true);
        return report.ExitCode;
    }
}
