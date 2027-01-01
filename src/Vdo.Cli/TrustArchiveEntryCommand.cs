// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text;
using System.Text.Json;
using Vdo.Core;
using Vdo.Crypto;

namespace Vdo.Cli;

/// <summary>Builds a v1-compatible trust entry from public material only.</summary>
internal static class TrustArchiveEntryCommand
{
    internal static string Create(string[] args)
    {
        string? publicKey = null;
        string? suite = null;
        string? role = null;
        string? network = null;
        string? validFrom = null;
        string? validTo = null;
        var languageSeen = false;
        for (var index = 1; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--public-key" when publicKey is null && index + 1 < args.Length:
                    publicKey = args[++index];
                    break;
                case "--suite" when suite is null && index + 1 < args.Length:
                    suite = args[++index];
                    break;
                case "--role" when role is null && index + 1 < args.Length:
                    role = args[++index];
                    break;
                case "--network" when network is null && index + 1 < args.Length:
                    network = args[++index];
                    break;
                case "--valid-from" when validFrom is null && index + 1 < args.Length:
                    validFrom = args[++index];
                    break;
                case "--valid-to" when validTo is null && index + 1 < args.Length:
                    validTo = args[++index];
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

        if (new[] { publicKey, suite, role, network, validFrom, validTo }.Any(string.IsNullOrWhiteSpace))
        {
            throw new CliFailureException(CliErrorCodes.InvalidArguments);
        }

        var key = new VdoTrustedKey(
            string.Empty,
            suite!,
            publicKey!,
            role!,
            network!,
            VdoTime.Parse(validFrom!),
            VdoTime.Parse(validTo!),
            null);
        var publicBytes = Base64Url.Decode(key.PublicKey);
        key = key with { KeyId = VdoKeyIds.FromPublicKey(publicBytes) };
        _ = new VdoTrustArchive(1, [key]);
        return Serialize(key);
    }

    private static string Serialize(VdoTrustedKey key)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString("key_id", key.KeyId);
            writer.WriteString("suite", key.Suite);
            writer.WriteString("public_key", key.PublicKey);
            writer.WriteString("role", key.Role);
            writer.WriteString("network", key.Network);
            writer.WriteString("valid_from", VdoTime.Format(key.ValidFrom));
            writer.WriteString("valid_to", VdoTime.Format(key.ValidTo!.Value));
            writer.WriteNull("successor");
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray()).Replace("\r\n", "\n", StringComparison.Ordinal);
    }
}
