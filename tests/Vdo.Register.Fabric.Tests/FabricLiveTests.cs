// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using Vdo.Core;
using Vdo.Register.Abstractions;

namespace Vdo.Register.Fabric.Tests;

public class FabricLiveFactAttribute : FactAttribute
{
    public FabricLiveFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("VDO_FABRIC_LIVE") != "1" || !LiveFabricSettings.IsComplete("VDO_FABRIC_"))
        {
            Skip = "Kräver det isolerade lokala Fabric-nätet och samtliga VDO_FABRIC_-variabler enligt docs/drift/fabric.md.";
        }
    }
}

public sealed class FabricLiveReplayFactAttribute : FabricLiveFactAttribute
{
    public FabricLiveReplayFactAttribute()
    {
        if (Skip is null && (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("VDO_FABRIC_REPLAY_OBJECT_ID")) ||
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("VDO_FABRIC_REPLAY_EXPECTED_HEAD_HASH")) ||
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("VDO_FABRIC_REPLAY_EXPECTED_HISTORY_HASHES"))))
        {
            Skip = "Kräver objekt-ID, förväntat huvud och historikhashar från före operatörens peer-reset.";
        }
    }
}

public sealed class FabricLiveUnauthorizedFactAttribute : FabricLiveFactAttribute
{
    public FabricLiveUnauthorizedFactAttribute()
    {
        if (Skip is null && !LiveFabricSettings.IsComplete("VDO_FABRIC_UNAUTHORIZED_"))
        {
            Skip = "Kräver en separat lokal klientidentitet med VDO_FABRIC_UNAUTHORIZED_-variabler utan skrivpolicy.";
        }
    }
}

[Trait("KraverFabricNat", "true")]
public sealed class FabricLiveTests
{
    [FabricLiveFact]
    public async Task Live_channel_genesis_commit_and_receipt_are_observed()
    {
        using var cryptography = new LiveCryptography();
        using FabricGrpcGateway gateway = LiveFabricSettings.CreateGateway("VDO_FABRIC_");
        var options = LiveFabricSettings.Options();
        var register = new FabricRegister(gateway, cryptography, cryptography, options);
        IssueCommand issue = cryptography.Issue(options.Network);
        CommitResult result = await register.Issue(issue);
        FabricBlock genesis = await gateway.GetBlockAsync(0) ?? throw new InvalidOperationException("Genesis block is missing.");

        Assert.Equal(options.GenesisHash, genesis.Hash);
        Assert.Equal("VALID", result.Receipt.Details.GetProperty("validation_code").GetString());
        Assert.Equal(options.ChannelId, result.Receipt.Details.GetProperty("channel_id").GetString());
        Assert.Equal(options.ChaincodeVersion, result.Receipt.Details.GetProperty("chaincode_version").GetString());
        Assert.Equal(options.PackageId, result.Receipt.Details.GetProperty("package_id").GetString());
        Assert.Equal(2, result.Receipt.Details.GetProperty("endorsing_organizations").GetArrayLength());

        string? capturePath = Environment.GetEnvironmentVariable("VDO_FABRIC_REPLAY_CAPTURE_PATH");
        if (!string.IsNullOrWhiteSpace(capturePath))
        {
            HeadRecord head = await register.GetHead(issue.Object.ObjectId);
            HistoryPage history = await register.GetHistory(issue.Object.ObjectId, -1, 10_000);
            string json = System.Text.Json.JsonSerializer.Serialize(new
            {
                object_id = issue.Object.ObjectId,
                head_event_hash = head.EventHash,
                history_event_hashes = history.Events.Select(item => item.EventHash).ToArray(),
            });
            await File.WriteAllTextAsync(capturePath, json);
        }
    }

    [FabricLiveReplayFact]
    public async Task Live_operator_reset_peer_replays_expected_head_and_history()
    {
        string? objectText = Environment.GetEnvironmentVariable("VDO_FABRIC_REPLAY_OBJECT_ID");
        string? expectedHead = Environment.GetEnvironmentVariable("VDO_FABRIC_REPLAY_EXPECTED_HEAD_HASH");
        string? expectedHistory = Environment.GetEnvironmentVariable("VDO_FABRIC_REPLAY_EXPECTED_HISTORY_HASHES");
        using var cryptography = new LiveCryptography();
        using FabricGrpcGateway gateway = LiveFabricSettings.CreateGateway("VDO_FABRIC_");
        var register = new FabricRegister(gateway, cryptography, cryptography, LiveFabricSettings.Options());
        Guid objectId = Guid.ParseExact(objectText!, "D");
        HeadRecord head = await register.GetHead(objectId);
        HistoryPage history = await register.GetHistory(objectId, -1, 10_000);
        Assert.Equal(expectedHead!, head.EventHash);
        Assert.Equal(expectedHistory!.Split(','), history.Events.Select(item => item.EventHash).ToArray());
    }

    [FabricLiveUnauthorizedFact]
    public async Task Live_unauthorized_client_is_policy_denied()
    {
        using var cryptography = new LiveCryptography();
        using FabricGrpcGateway gateway = LiveFabricSettings.CreateGateway("VDO_FABRIC_UNAUTHORIZED_");
        var register = new FabricRegister(gateway, cryptography, cryptography, LiveFabricSettings.Options());
        IssueCommand issue = cryptography.Issue(LiveFabricSettings.Options().Network);
        var error = await Assert.ThrowsAsync<RegisterException>(() => register.Issue(issue));
        Assert.Equal(RegisterErrorCodes.PolicyDenied, error.ErrorCode);
    }
}

internal static class LiveFabricSettings
{
    private static readonly string[] Required = ["ENDPOINT", "MSP_ID", "CERTIFICATE_PATH", "PRIVATE_KEY_PATH", "TLS_ROOT_CA_PATH"];

    internal static bool IsComplete(string prefix) => Required.All(name =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(prefix + name)));

    internal static FabricRegisterOptions Options() => new()
    {
        ChannelId = Environment.GetEnvironmentVariable("VDO_FABRIC_CHANNEL_ID") ?? "vdo-synthetic-channel",
        GenesisHash = Environment.GetEnvironmentVariable("VDO_FABRIC_GENESIS_HASH") ?? FabricTestEnvironment.Genesis,
        PackageId = Environment.GetEnvironmentVariable("VDO_FABRIC_PACKAGE_ID") ?? FabricTestEnvironment.PackageId,
        ChaincodeVersion = Environment.GetEnvironmentVariable("VDO_FABRIC_CHAINCODE_VERSION") ?? "1.0.0",
    };

    internal static FabricGrpcGateway CreateGateway(string prefix)
    {
        var endpoint = Environment.GetEnvironmentVariable(prefix + "ENDPOINT")!;
        var signer = new PemFabricSigner(Environment.GetEnvironmentVariable(prefix + "PRIVATE_KEY_PATH")!);
        try
        {
            return new FabricGrpcGateway(new FabricGrpcGatewayOptions
            {
                Endpoint = endpoint,
                ChannelId = Options().ChannelId,
                ChaincodeName = "vdo-fabric-chaincode-v1",
                MspId = Environment.GetEnvironmentVariable(prefix + "MSP_ID")!,
                CertificatePem = System.Text.Encoding.UTF8.GetBytes(File.ReadAllText(Environment.GetEnvironmentVariable(prefix + "CERTIFICATE_PATH")!)),
                Signer = signer,
                UseTls = endpoint.StartsWith("https://", StringComparison.Ordinal),
                TlsRootCertificatePem = File.ReadAllBytes(Environment.GetEnvironmentVariable(prefix + "TLS_ROOT_CA_PATH")!),
                TlsServerName = Environment.GetEnvironmentVariable(prefix + "TLS_SERVER_NAME") ?? "peer0.org1.synthetic.test",
            });
        }
        catch
        {
            signer.Dispose();
            throw;
        }
    }
}
