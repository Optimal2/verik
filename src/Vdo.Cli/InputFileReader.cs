// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using Vdo.Core;

namespace Vdo.Cli;

internal static class InputFileReader
{
    internal static byte[] ReadJson(string path, int maximumBytes)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                throw new CliFailureException(CliErrorCodes.InputUnavailable);
            }

            if (info.Length > maximumBytes)
            {
                throw new CliFailureException(CliErrorCodes.InputTooLarge);
            }

            var bytes = File.ReadAllBytes(info.FullName);
            if (bytes.Length > maximumBytes)
            {
                throw new CliFailureException(CliErrorCodes.InputTooLarge);
            }

            return bytes;
        }
        catch (CliFailureException)
        {
            throw;
        }
        catch (Exception exception) when (IsFileException(exception))
        {
            throw new CliFailureException(CliErrorCodes.InputUnavailable);
        }
    }

    internal static void VerifyPayload(string path, PayloadReference expected)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                throw new CliFailureException(CliErrorCodes.InputUnavailable);
            }

            if (info.Length != expected.SizeBytes)
            {
                throw new CliFailureException(CliErrorCodes.PayloadMismatch);
            }

            using var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan);
            var actualHash = System.Security.Cryptography.SHA256.HashData(stream);
            var expectedHash = Base64Url.DecodeHash(expected.Digest.Value);
            if (!System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(actualHash, expectedHash))
            {
                throw new CliFailureException(CliErrorCodes.PayloadMismatch);
            }
        }
        catch (CliFailureException)
        {
            throw;
        }
        catch (VdoFormatException)
        {
            throw new CliFailureException(VdoErrorCodes.InvalidObject);
        }
        catch (Exception exception) when (IsFileException(exception))
        {
            throw new CliFailureException(CliErrorCodes.InputUnavailable);
        }
    }

    private static bool IsFileException(Exception exception) => exception is
        IOException or
        UnauthorizedAccessException or
        ArgumentException or
        NotSupportedException or
        System.Security.SecurityException;
}
