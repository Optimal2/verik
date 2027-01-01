// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

namespace Vdo.Demo;

internal sealed record DemoOptions(
    string Adapter,
    string[] HostArguments,
    string[] ServiceArguments,
    bool PostgreSqlConfigured,
    bool HybridSignature)
{
    private const string PostgreSqlConnectionSetting = "Register:PostgreSql:ConnectionString";

    internal static DemoOptions Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var adapter = "memory";
        var host = new List<string>();
        var service = new List<string>();
        var hybridSignature = false;
        for (var index = 0; index < args.Length; index++)
        {
            var argument = args[index];
            if (argument == "--dev-keys")
            {
                continue;
            }

            if (argument == "--hybrid-signature")
            {
                hybridSignature = true;
                continue;
            }

            if (argument == "--register")
            {
                if (++index >= args.Length)
                {
                    throw new ArgumentException("--register requires memory, postgresql, scootercoin or fabric.", nameof(args));
                }

                adapter = args[index];
                if (!IsSupportedAdapter(adapter))
                {
                    throw new ArgumentException("--register requires memory, postgresql, scootercoin or fabric.", nameof(args));
                }

                continue;
            }

            host.Add(argument);
            if (argument is "--Demo:Url" or "--Demo:WorkingDirectory")
            {
                if (index + 1 < args.Length)
                {
                    host.Add(args[++index]);
                }

                continue;
            }

            service.Add(argument);
        }

        return new DemoOptions(
            adapter,
            [.. host],
            [.. service],
            HasSetting(service, PostgreSqlConnectionSetting),
            hybridSignature);
    }

    internal static bool IsSupportedAdapter(string adapter) =>
        adapter is "memory" or "postgresql" or "scootercoin" or "fabric";

    internal string[] CreateServiceArguments(string keyParent)
    {
        var arguments = new List<string>(ServiceArguments)
        {
            "--environment", "Development",
            "--urls", "http://127.0.0.1:0",
            "--dev-keys",
            "--Development:KeyDirectory", keyParent,
            "--Register:Adapter", Adapter,
        };
        if (HybridSignature)
        {
            AddDefault(arguments, "Security:SignatureProfile", Vdo.Core.VdoConstants.Ed25519MLDsa44V1);
            AddDefault(arguments, "Security:MLDsaProvider", Vdo.Crypto.MLDsaProviders.Auto);
        }

        if (Adapter == "scootercoin")
        {
            AddDefault(arguments, "Register:ScooterCoin:ProduceBlockOnSubmit", "false");
            AddDefault(arguments, "Register:ScooterCoin:RequiredConfirmationDepth", "2");
        }
        else if (Adapter == "fabric")
        {
            arguments.AddRange([
                "--Register:Fabric:Gateway", "simulator",
                "--Register:Fabric:ChannelId", "vdo-demo-synthetic",
                "--Register:Fabric:GenesisHash", "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff",
                "--Register:Fabric:ChaincodeName", "vdo-fabric-chaincode-v1",
                "--Register:Fabric:ChaincodeVersion", "1.0.0",
                "--Register:Fabric:PackageId", "vdo-fabric-chaincode-v1:00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff",
                "--Register:Fabric:MspId", "Org1MSP",
                "--Register:Fabric:AllowedWritingOrganizations", "Org1MSP,Org2MSP",
                "--Register:Fabric:RequiredEndorsingOrganizations", "Org1MSP,Org2MSP",
            ]);
        }

        return [.. arguments];
    }

    private static void AddDefault(List<string> arguments, string key, string value)
    {
        if (!HasSetting(arguments, key))
        {
            arguments.Add("--" + key);
            arguments.Add(value);
        }
    }

    private static bool HasSetting(List<string> arguments, string key)
    {
        var option = "--" + key;
        for (var index = 0; index < arguments.Count; index++)
        {
            if (arguments[index].StartsWith(option + "=", StringComparison.Ordinal) &&
                arguments[index].Length > option.Length + 1)
            {
                return true;
            }

            if (arguments[index] == option && index + 1 < arguments.Count &&
                !string.IsNullOrWhiteSpace(arguments[index + 1]))
            {
                return true;
            }
        }

        return false;
    }
}
