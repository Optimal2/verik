// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text.RegularExpressions;

namespace Vdo.Register.Fabric;

public sealed partial class FabricRegisterOptions
{
    public const string Track = "fabric";
    public const string ProtocolVersion = "vdo-fabric-chaincode-v1";

    public required string ChannelId { get; init; }

    public required string GenesisHash { get; init; }

    public string ChaincodeName { get; init; } = "vdo-fabric-chaincode-v1";

    public string ChaincodeVersion { get; init; } = "1.0.0";

    public required string PackageId { get; init; }

    public IReadOnlyList<string> AllowedWritingOrganizations { get; init; } = ["Org1MSP", "Org2MSP"];

    public IReadOnlyList<string> RequiredEndorsingOrganizations { get; init; } = ["Org1MSP", "Org2MSP"];

    public string Network => ChannelId + ":" + GenesisHash;

    public void ValidateConfiguration()
    {
        if (!ChannelPattern().IsMatch(ChannelId) || ChannelId.Length > 249 ||
            GenesisHash.Length != 64 || GenesisHash.Any(character => !Uri.IsHexDigit(character)) ||
            !string.Equals(GenesisHash, GenesisHash.ToLowerInvariant(), StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(ChaincodeName) || string.IsNullOrWhiteSpace(ChaincodeVersion) ||
            string.IsNullOrWhiteSpace(PackageId) || PackageId.Length > 256 ||
            AllowedWritingOrganizations.Count < 2 || RequiredEndorsingOrganizations.Count < 2 ||
            AllowedWritingOrganizations.Any(string.IsNullOrWhiteSpace) || RequiredEndorsingOrganizations.Any(string.IsNullOrWhiteSpace) ||
            AllowedWritingOrganizations.Distinct(StringComparer.Ordinal).Count() != AllowedWritingOrganizations.Count ||
            RequiredEndorsingOrganizations.Distinct(StringComparer.Ordinal).Count() != RequiredEndorsingOrganizations.Count ||
            RequiredEndorsingOrganizations.Any(item => !AllowedWritingOrganizations.Contains(item, StringComparer.Ordinal)))
        {
            throw new ArgumentException("The Fabric channel, package and two-organisation policy configuration is invalid.");
        }
    }

    internal void Validate(IFabricGateway gateway)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ValidateConfiguration();
        if (gateway.ChannelId != ChannelId)
        {
            throw new ArgumentException("The Fabric gateway channel does not match the register configuration.", nameof(gateway));
        }
    }

    [GeneratedRegex("^[a-z0-9.-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex ChannelPattern();
}
