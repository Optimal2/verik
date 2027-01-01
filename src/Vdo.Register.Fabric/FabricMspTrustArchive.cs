// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Vdo.Core;

namespace Vdo.Register.Fabric;

public sealed class FabricMspTrustArchive
{
    public const string CurrentFormat = "vdo-fabric-msp-trust-v1";

    public FabricMspTrustArchive(
        string channelId,
        string genesisHash,
        string chaincodeName,
        string chaincodeVersion,
        string packageId,
        IReadOnlyList<string> requiredEndorsingOrganizations,
        IReadOnlyList<string> requiredCommittingOrganizations,
        IReadOnlyList<FabricMspTrustAnchor> anchors)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channelId);
        ArgumentException.ThrowIfNullOrWhiteSpace(genesisHash);
        ArgumentException.ThrowIfNullOrWhiteSpace(chaincodeName);
        ArgumentException.ThrowIfNullOrWhiteSpace(chaincodeVersion);
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);
        ArgumentNullException.ThrowIfNull(requiredEndorsingOrganizations);
        ArgumentNullException.ThrowIfNull(requiredCommittingOrganizations);
        ArgumentNullException.ThrowIfNull(anchors);
        if (requiredEndorsingOrganizations.Count == 0 || requiredCommittingOrganizations.Count == 0 || anchors.Count == 0)
        {
            throw new ArgumentException("The Fabric trust archive must contain an explicit policy and MSP anchors.");
        }
        ChannelId = channelId;
        GenesisHash = genesisHash;
        ChaincodeName = chaincodeName;
        ChaincodeVersion = chaincodeVersion;
        PackageId = packageId;
        RequiredEndorsingOrganizations = requiredEndorsingOrganizations;
        RequiredCommittingOrganizations = requiredCommittingOrganizations;
        Anchors = anchors;
    }

    public string ChannelId { get; }
    public string GenesisHash { get; }
    public string ChaincodeName { get; }
    public string ChaincodeVersion { get; }
    public string PackageId { get; }
    public string Network => ChannelId + ":" + GenesisHash;
    public IReadOnlyList<string> RequiredEndorsingOrganizations { get; }
    public IReadOnlyList<string> RequiredCommittingOrganizations { get; }
    public IReadOnlyList<FabricMspTrustAnchor> Anchors { get; }

    public static FabricMspTrustArchive FromJson(ReadOnlySpan<byte> utf8Json)
    {
        using JsonDocument document = JsonDocument.Parse(utf8Json.ToArray());
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || Required(root, "format").GetString() != CurrentFormat)
        {
            throw new VdoFormatException(VdoErrorCodes.UnsupportedVersion, "Unsupported Fabric MSP trust archive.");
        }
        string[] endorsers = Required(root, "required_endorsing_organizations").EnumerateArray().Select(item => item.GetString()!).ToArray();
        string[] committers = Required(root, "required_committing_organizations").EnumerateArray().Select(item => item.GetString()!).ToArray();
        FabricMspTrustAnchor[] anchors = Required(root, "anchors").EnumerateArray().Select(item => new FabricMspTrustAnchor(
            Required(item, "msp_id").GetString()!,
            Required(item, "certificate_pem").GetString()!,
            VdoTime.Parse(Required(item, "not_before").GetString()!),
            VdoTime.Parse(Required(item, "not_after").GetString()!))).ToArray();
        return new FabricMspTrustArchive(
            Required(root, "channel_id").GetString()!, Required(root, "genesis_hash").GetString()!,
            Required(root, "chaincode_name").GetString()!, Required(root, "chaincode_version").GetString()!,
            Required(root, "package_id").GetString()!, endorsers, committers, anchors);
    }

    internal X509Certificate2 OpenCertificate(string mspId, DateTimeOffset observedAt, string certificatePem)
    {
        FabricMspTrustAnchor anchor = Anchors.SingleOrDefault(item => item.MspId == mspId && item.CertificatePem == certificatePem)
            ?? throw new InvalidDataException("The MSP identity is not an exact trusted certificate.");
        if (observedAt < anchor.NotBefore || observedAt > anchor.NotAfter)
        {
            throw new InvalidDataException("The MSP anchor is not valid at the receipt observation time.");
        }
        return X509Certificate2.CreateFromPem(certificatePem);
    }

    private static JsonElement Required(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out JsonElement field)
            ? field
            : throw new InvalidDataException("A required Fabric trust archive field is missing.");
}

public sealed record FabricMspTrustAnchor(
    string MspId,
    string CertificatePem,
    DateTimeOffset NotBefore,
    DateTimeOffset NotAfter);
