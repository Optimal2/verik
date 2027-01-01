// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vdo.Core;
using Vdo.Crypto;
using Vdo.Register.Abstractions;
using Vdo.Register.Fabric;
using Vdo.Register.Memory;
using Vdo.Register.PostgreSql;
using Vdo.Register.ScooterCoin;

namespace Vdo.Service.Tests;

public enum TestRegisterMode
{
    Normal,
    Counting,
    Pending,
    Reorged,
}

internal sealed record ServiceRpcNodeSettings(
    Uri Url,
    string User,
    string Password,
    string CredentialsReference,
    string Wallet,
    string Alias);

internal sealed record ServiceRpcFixtureSettings(
    IReadOnlyList<ServiceRpcNodeSettings> Nodes,
    string GenesisHash);

internal sealed class ServiceFixture : IAsyncDisposable
{
    internal const string FabricChannel = "vdo-service-synthetic";
    internal const string FabricGenesis = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";
    internal const string FabricPackage = "vdo-fabric-chaincode-v1:00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";

    private readonly TemporaryTestDirectory _directory = new();
    private bool _hostDisposed;

    internal ServiceFixture(
        TestRegisterMode mode = TestRegisterMode.Normal,
        string adapter = "memory",
        string? connectionString = null,
        Action<IServiceCollection>? configureServices = null,
        IReadOnlyDictionary<string, string?>? additionalConfiguration = null,
        IEnumerable<VdoTrustedKey>? additionalTrustedKeys = null,
        ServiceRpcFixtureSettings? rpc = null,
        HttpMessageHandler? rpcHandler = null,
        int rpcRequiredConfirmationDepth = 1,
        int? rpcRequiredAgreementNodes = null,
        string trustArchiveFormat = VdoTrustArchive.FormatV1)
    {
        Adapter = adapter;
        Track = adapter;
        Protocol = adapter switch
        {
            "memory" => MemoryRegister.ProtocolVersion,
            "postgresql" => PostgreSqlRegister.ProtocolVersion,
            "fabric" => FabricRegister.ProtocolVersion,
            "scootercoin" => ScooterCoinRegister.ProtocolVersion,
            _ => throw new ArgumentOutOfRangeException(nameof(adapter)),
        };
        Network = adapter switch
        {
            "memory" => "synthetic-p07-memory",
            "postgresql" => Guid.NewGuid().ToString("D"),
            "fabric" => FabricChannel + ":" + FabricGenesis,
            "scootercoin" => rpc is not null ? "regtest" : ScooterCoinChainOptions.SimnetChainId,
            _ => throw new ArgumentOutOfRangeException(nameof(adapter)),
        };
        Issuer = SyntheticKey.Create();
        OwnerA = SyntheticKey.Create();
        OwnerB = SyntheticKey.Create();
        OwnerC = SyntheticKey.Create();
        RegisterKey = SyntheticKey.Create();
        Exporter = SyntheticKey.Create();
        var anchoringEnabled = additionalConfiguration is not null &&
            additionalConfiguration.TryGetValue("Register:PostgreSql:Anchoring:Enabled", out var enabled) &&
            string.Equals(enabled, "true", StringComparison.OrdinalIgnoreCase);
        AnchorKey = anchoringEnabled ? SyntheticKey.Create() : null;
        var trustedKeys = new List<VdoTrustedKey>
        {
            Trusted(Issuer.Public, VdoTrustRoles.Issuer, "*"),
            Trusted(OwnerA.Public, VdoTrustRoles.Owner, "*"),
            Trusted(OwnerB.Public, VdoTrustRoles.Owner, "*"),
            Trusted(OwnerC.Public, VdoTrustRoles.Owner, "*"),
            Trusted(RegisterKey.Public, VdoTrustRoles.Register, Network),
            Trusted(Exporter.Public, VdoTrustRoles.Exporter, "*"),
        };
        if (AnchorKey is not null)
        {
            trustedKeys.Add(Trusted(AnchorKey.Public, VdoTrustRoles.Register, ScooterCoinChainOptions.SimnetChainId));
        }
        if (additionalTrustedKeys is not null)
        {
            trustedKeys.AddRange(additionalTrustedKeys);
        }
        Archive = new VdoTrustArchive(1, trustedKeys, format: trustArchiveFormat);
        TrustPath = _directory.File("trust-archive.json");
        File.WriteAllBytes(TrustPath, VdoTrustArchiveJson.Serialize(Archive, indented: true));
        WritePrivateKey("register", RegisterKey);
        WritePrivateKey("exporter", Exporter);
        if (AnchorKey is not null)
        {
            WritePrivateKey("anchor", AnchorKey);
        }
        var configuration = new Dictionary<string, string?>
        {
            ["Register:Adapter"] = adapter,
            ["Security:TrustArchivePath"] = TrustPath,
            ["Security:ExportPrivateKeyPath"] = _directory.File("exporter.private.json"),
            ["Development:Key"] = "synthetic-p07-auth",
        };
        var configurationName = adapter switch
        {
            "memory" => "Memory",
            "postgresql" => "PostgreSql",
            "fabric" => "Fabric",
            "scootercoin" => "ScooterCoin",
            _ => throw new ArgumentOutOfRangeException(nameof(adapter)),
        };
        if (adapter == "fabric")
        {
            configuration["Register:Fabric:Gateway"] = "simulator";
            configuration["Register:Fabric:ChannelId"] = FabricChannel;
            configuration["Register:Fabric:GenesisHash"] = FabricGenesis;
            configuration["Register:Fabric:ChaincodeName"] = FabricRegisterOptions.ProtocolVersion;
            configuration["Register:Fabric:ChaincodeVersion"] = "1.0.0";
            configuration["Register:Fabric:PackageId"] = FabricPackage;
            configuration["Register:Fabric:MspId"] = "Org1MSP";
            configuration["Register:Fabric:AllowedWritingOrganizations"] = "Org1MSP,Org2MSP";
            configuration["Register:Fabric:RequiredEndorsingOrganizations"] = "Org1MSP,Org2MSP";
        }
        else if (adapter == "scootercoin" && rpc is not null)
        {
            configuration["Register:ScooterCoin:Backend"] = "rpc";
            configuration["Register:ScooterCoinRpc:ExpectedChainName"] = "regtest";
            configuration["Register:ScooterCoinRpc:ExpectedGenesisHash"] = rpc.GenesisHash;
            configuration["Register:ScooterCoinRpc:RequiredConfirmationDepth"] = rpcRequiredConfirmationDepth.ToString(System.Globalization.CultureInfo.InvariantCulture);
            configuration["Register:ScooterCoinRpc:MaxAnchorFee"] = "0.001";
            configuration["Register:ScooterCoinRpc:RequestTimeoutMilliseconds"] = rpcHandler is null ? "10000" : "1000";
            configuration["Register:ScooterCoinRpc:RetryDelayMilliseconds"] = "0";
            configuration["Register:ScooterCoinRpc:MaxReadRetries"] = rpcHandler is null ? "1" : "0";
            if (rpcRequiredAgreementNodes.HasValue)
            {
                configuration["Register:ScooterCoinRpc:RequiredAgreementNodes"] = rpcRequiredAgreementNodes.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            for (var index = 0; index < rpc.Nodes.Count; index++)
            {
                ServiceRpcNodeSettings node = rpc.Nodes[index];
                string prefix = $"Register:ScooterCoinRpc:Nodes:{index}:";
                configuration[prefix + "Alias"] = node.Alias;
                configuration[prefix + "RpcUrl"] = node.Url.AbsoluteUri;
                configuration[prefix + "RpcUser"] = node.User;
                configuration[prefix + "Password"] = node.Password;
                configuration[prefix + "CredentialsReference"] = node.CredentialsReference;
                configuration[prefix + "Wallet"] = node.Wallet;
            }
        }
        else
        {
            configuration[$"Register:{configurationName}:Network"] = Network;
        }
        configuration[$"Register:{configurationName}:PrivateKeyPath"] = _directory.File("register.private.json");
        if (connectionString is not null)
        {
            configuration["Register:PostgreSql:ConnectionString"] = connectionString;
        }
        if (additionalConfiguration is not null)
        {
            foreach (var pair in additionalConfiguration)
            {
                configuration[pair.Key] = pair.Value;
            }
        }

        if (AnchorKey is not null && !configuration.ContainsKey("Register:PostgreSql:Anchoring:PrivateKeyPath"))
        {
            configuration["Register:PostgreSql:Anchoring:PrivateKeyPath"] = _directory.File("anchor.private.json");
        }
        if (rpcHandler is not null)
        {
            Action<IServiceCollection>? originalConfiguration = configureServices;
            configureServices = services =>
            {
                services.RemoveAll<HttpClient>();
                services.AddSingleton(new HttpClient(rpcHandler));
                originalConfiguration?.Invoke(services);
            };
        }

        Factory = new ServiceFactory(configuration, mode, configureServices);
        Client = Factory.CreateClient();
        Client.DefaultRequestHeaders.Add("X-Vdo-Development-Key", "synthetic-p07-auth");
    }

    internal string Adapter { get; }

    internal string Track { get; }

    internal string Protocol { get; }

    internal string Network { get; }

    internal SyntheticKey Issuer { get; }

    internal SyntheticKey OwnerA { get; }

    internal SyntheticKey OwnerB { get; }

    internal SyntheticKey OwnerC { get; }

    internal SyntheticKey RegisterKey { get; }

    internal SyntheticKey? AnchorKey { get; }

    internal SyntheticKey Exporter { get; }

    internal VdoTrustArchive Archive { get; }

    internal string TrustPath { get; }

    internal ServiceFactory Factory { get; }

    internal HttpClient Client { get; }

    internal CountingRegister? Counting => Factory.Services.GetRequiredService<IRegister>() as CountingRegister;

    internal IssueCommand Issue(string key, SyntheticKey? issuer = null, SyntheticKey? owner = null, string? network = null) =>
        SyntheticCommands.Issue(Issuer, issuer, owner ?? OwnerA, Track, network ?? Network, Protocol, key);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Keeps all fixture command builders on one test facade.")]
    internal TransferCommand Transfer(VdoObject value, HeadRecord head, SyntheticKey actor, SyntheticKey recipient, string key) =>
        SyntheticCommands.Transfer(value, head, actor, recipient, key);

    internal RevokeCommand Revoke(VdoObject value, HeadRecord head, string key) =>
        SyntheticCommands.Revoke(value, head, Issuer, key);

    internal Task<HttpResponseMessage> IssueAsync(IssueCommand command) =>
        PostAsync("/v1/objects", SyntheticJson.Issue(command), command.IdempotencyKey);

    internal Task<HttpResponseMessage> TransferAsync(Guid objectId, TransferCommand command) =>
        PostAsync($"/v1/objects/{objectId:D}/transfers", SyntheticJson.Change(command.Event, command.ExpectedPreviousHash), command.IdempotencyKey);

    internal Task<HttpResponseMessage> RevokeAsync(Guid objectId, RevokeCommand command) =>
        PostAsync($"/v1/objects/{objectId:D}/revocations", SyntheticJson.Change(command.Event, command.ExpectedPreviousHash), command.IdempotencyKey);

    internal async Task<HeadRecord> HeadAsync(Guid objectId)
    {
        using var response = await Client.GetAsync($"/v1/objects/{objectId:D}/head");
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadJsonAsync<HeadRecord>();
    }

    internal async Task<ObjectRecord> ObjectAsync(Guid objectId)
    {
        using var response = await Client.GetAsync($"/v1/objects/{objectId:D}");
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
        return new ObjectRecord(
            VdoJson.DeserializeObject(document.RootElement.GetProperty("object").GetRawText()),
            document.RootElement.GetProperty("object_hash").GetString()!);
    }

    internal async Task<IReadOnlyList<VdoHistoryEvent>> HistoryAsync(Guid objectId)
    {
        using var response = await Client.GetAsync($"/v1/objects/{objectId:D}/history?after_sequence=-1&limit=1000");
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
        return document.RootElement.GetProperty("events").EnumerateArray()
            .Select(item => VdoJson.DeserializeEvent(item.GetRawText())).ToArray();
    }

    internal async Task StopHostAsync()
    {
        if (_hostDisposed)
        {
            return;
        }

        Client.Dispose();
        await Factory.DisposeAsync();
        _hostDisposed = true;
    }

    public async ValueTask DisposeAsync()
    {
        await StopHostAsync();
        _directory.Dispose();
    }

    private Task<HttpResponseMessage> PostAsync(string path, byte[] body, string idempotencyKey)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        request.Content = new ByteArrayContent(body);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return Client.SendAsync(request);
    }

    private void WritePrivateKey(string name, SyntheticKey key) =>
        File.WriteAllBytes(_directory.File(name + ".private.json"), SyntheticJson.PrivateKey(key));

    private static VdoTrustedKey Trusted(KeyReference key, string role, string network) => new(
        key.KeyId,
        key.Suite,
        key.PublicKey,
        role,
        network,
        VdoTime.Parse("2020-01-01T00:00:00.000Z"),
        VdoTime.Parse("2035-01-01T00:00:00.000Z"),
        null);
}

internal sealed class ServiceFactory(
    Dictionary<string, string?> configuration,
    TestRegisterMode mode,
    Action<IServiceCollection>? configureServices = null)
    : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        foreach (var pair in configuration)
        {
            builder.UseSetting(pair.Key, pair.Value);
        }
        if (configureServices is not null)
        {
            builder.ConfigureServices(configureServices);
        }
        if (mode == TestRegisterMode.Normal)
        {
            return;
        }

        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IRegister>();
            if (mode == TestRegisterMode.Counting)
            {
                services.AddSingleton<IRegister>(provider => new CountingRegister(provider.GetRequiredService<MemoryRegister>()));
            }
            else
            {
                var status = mode == TestRegisterMode.Pending ? FinalityStatus.Pending : FinalityStatus.Reorged;
                services.AddSingleton<IRegister>(provider => new NonFinalRegister(
                    provider.GetRequiredService<MemoryRegister>(),
                    status,
                    provider.GetRequiredService<IReceiptSigner>()));
            }
        });
    }
}

internal static class SyntheticCommands
{
    private static readonly DateTimeOffset CreatedAt = VdoTime.Parse("2026-03-04T10:15:30.123Z");
    private static readonly VdoSigner Signer = new();

    internal static IssueCommand Issue(
        SyntheticKey defaultIssuer,
        SyntheticKey? issuer,
        SyntheticKey owner,
        string track,
        string network,
        string protocol,
        string key)
    {
        issuer ??= defaultIssuer;
        var unsigned = new VdoObject(
            VdoConstants.ObjectFormat,
            Guid.NewGuid(),
            issuer.Public,
            owner.Public,
            CreatedAt,
            JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["course"] = "P07-SYNTHETIC",
                ["synthetic"] = true,
            }),
            null,
            new RegisterReference(track, network, protocol),
            VdoConstants.HashAlgorithm,
            Placeholder(issuer.Public));
        var value = unsigned with { IssuerSignature = Signer.SignObject(unsigned, issuer.PrivateKey) };
        var issueEvent = SignEvent(new VdoHistoryEvent(
            1,
            0,
            "issue",
            value.ObjectId,
            Base64Url.Encode(HashBindings.ComputeObjectHash(value)),
            null,
            issuer.Public,
            owner.Public,
            CreatedAt.AddSeconds(1),
            null,
            Base64Url.Encode(new byte[32]),
            [Placeholder(issuer.Public)]), issuer);
        return new IssueCommand(value, issueEvent, key);
    }

    internal static TransferCommand Transfer(VdoObject value, HeadRecord head, SyntheticKey actor, SyntheticKey recipient, string key)
    {
        var transfer = SignEvent(new VdoHistoryEvent(
            1,
            head.Sequence + 1,
            "transfer",
            value.ObjectId,
            Base64Url.Encode(HashBindings.ComputeObjectHash(value)),
            head.EventHash,
            actor.Public,
            recipient.Public,
            CreatedAt.AddSeconds(head.Sequence + 2),
            null,
            Base64Url.Encode(new byte[32]),
            [Placeholder(actor.Public)]), actor);
        return new TransferCommand(transfer, head.EventHash, key);
    }

    internal static RevokeCommand Revoke(VdoObject value, HeadRecord head, SyntheticKey issuer, string key)
    {
        var revoke = SignEvent(new VdoHistoryEvent(
            1,
            head.Sequence + 1,
            "revoke",
            value.ObjectId,
            Base64Url.Encode(HashBindings.ComputeObjectHash(value)),
            head.EventHash,
            issuer.Public,
            null,
            CreatedAt.AddSeconds(head.Sequence + 2),
            new EventReason("synthetic_revoked", "Synthetic P07 revocation"),
            Base64Url.Encode(new byte[32]),
            [Placeholder(issuer.Public)]), issuer);
        return new RevokeCommand(revoke, head.EventHash, key);
    }

    private static VdoHistoryEvent SignEvent(VdoHistoryEvent value, SyntheticKey actor)
    {
        var withHash = value with { EventHash = Base64Url.Encode(HashBindings.ComputeEventHash(value)) };
        return withHash with { Signatures = [Signer.SignEvent(withHash, actor.PrivateKey)] };
    }

    private static Signature Placeholder(KeyReference key) => new(key.Suite, key.KeyId, Base64Url.Encode(new byte[64]));
}

internal sealed record SyntheticKey(byte[] PrivateKey, KeyReference Public)
{
    internal static SyntheticKey Create()
    {
        using var algorithm = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var parameters = algorithm.ExportParameters(true);
        var publicKey = new byte[65];
        publicKey[0] = 4;
        parameters.Q.X!.CopyTo(publicKey, 1);
        parameters.Q.Y!.CopyTo(publicKey, 33);
        var reference = VdoSignatureSuiteRegistry.Default.Get(VdoConstants.EcdsaSecp256r1Sha256).CreateKeyReference(publicKey);
        return new SyntheticKey(parameters.D!, reference);
    }
}

internal static class SyntheticJson
{
    internal static byte[] Issue(IssueCommand command) => Serialize(new JsonObject
    {
        ["object"] = Node(VdoJson.SerializeObject(command.Object)),
        ["event"] = Node(VdoJson.SerializeEvent(command.Event)),
    });

    internal static byte[] Change(VdoHistoryEvent value, string expectedPreviousHash) => Serialize(new JsonObject
    {
        ["event"] = Node(VdoJson.SerializeEvent(value)),
        ["expected_previous_hash"] = expectedPreviousHash,
    });

    internal static byte[] PrivateKey(SyntheticKey key) => Serialize(new JsonObject
    {
        ["format"] = "vdo-service-private-key-v1",
        ["suite"] = key.Public.Suite,
        ["key_id"] = key.Public.KeyId,
        ["public_key"] = key.Public.PublicKey,
        ["private_key"] = Base64Url.Encode(key.PrivateKey),
    });

    private static JsonNode Node(byte[] json) => JsonNode.Parse(json)!;

    private static byte[] Serialize(JsonObject value) => JsonSerializer.SerializeToUtf8Bytes(value);
}

internal static class HttpTestExtensions
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    internal static async Task<T> ReadJsonAsync<T>(this HttpContent content)
    {
        var value = JsonSerializer.Deserialize<T>(await content.ReadAsByteArrayAsync(), JsonOptions);
        return value ?? throw new JsonException("The test response was null.");
    }

    internal static async Task<CommitResult> ReadCommitAsync(this HttpContent content)
    {
        using var document = JsonDocument.Parse(await content.ReadAsByteArrayAsync());
        var root = document.RootElement;
        return new CommitResult(
            root.GetProperty("status").GetString()!,
            root.GetProperty("event_hash").GetString()!,
            root.GetProperty("sequence").GetInt64(),
            VdoJson.DeserializeReceipt(root.GetProperty("receipt").GetRawText()));
    }

    internal static async Task<JsonElement> ReadProblemAsync(this HttpContent content)
    {
        Assert.Equal("application/problem+json", content.Headers.ContentType?.MediaType);
        using var document = JsonDocument.Parse(await content.ReadAsByteArrayAsync());
        var root = document.RootElement;
        Assert.Equal("about:blank", root.GetProperty("type").GetString());
        Assert.True(root.GetProperty("title").GetString()?.Length > 0);
        Assert.Equal(root.GetProperty("status").GetInt32(), root.GetProperty("status").GetInt32());
        Assert.True(root.GetProperty("code").GetString()?.Length > 0);
        Assert.False(root.TryGetProperty("exception", out _));
        Assert.False(root.TryGetProperty("stackTrace", out _));
        return root.Clone();
    }
}

internal sealed class CountingRegister(IRegister inner) : RegisterDecorator(inner)
{
    internal int Issues;
    internal int Transfers;
    internal int Revocations;

    public override Task<CommitResult> Issue(IssueCommand command, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref Issues);
        return base.Issue(command, cancellationToken);
    }

    public override Task<CommitResult> Transfer(TransferCommand command, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref Transfers);
        return base.Transfer(command, cancellationToken);
    }

    public override Task<CommitResult> Revoke(RevokeCommand command, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref Revocations);
        return base.Revoke(command, cancellationToken);
    }
}

internal sealed class NonFinalRegister(IRegister inner, string status, IReceiptSigner signer) : RegisterDecorator(inner)
{
    public override async Task<CommitResult> Issue(IssueCommand command, CancellationToken cancellationToken = default)
    {
        var result = await base.Issue(command, cancellationToken);
        return result with { Status = status, Receipt = ChangeStatus(result.Receipt) };
    }

    public override async Task<HeadRecord> GetHead(Guid objectId, CancellationToken cancellationToken = default)
    {
        var result = await base.GetHead(objectId, cancellationToken);
        return result with { ReceiptStatus = status };
    }

    public override async Task<VdoReceipt> GetReceipt(Guid objectId, string eventHash, CancellationToken cancellationToken = default)
    {
        var result = await base.GetReceipt(objectId, eventHash, cancellationToken);
        return ChangeStatus(result);
    }

    private VdoReceipt ChangeStatus(VdoReceipt receipt)
    {
        var changed = receipt with { Status = status };
        var withHash = changed with { ReceiptHash = Base64Url.Encode(HashBindings.ComputeReceiptHash(changed)) };
        return withHash with
        {
            ReceiptSignature = signer.Sign(HashBindings.ReceiptSignaturePreimage(Base64Url.DecodeHash(withHash.ReceiptHash))),
        };
    }
}

internal abstract class RegisterDecorator(IRegister inner) : IRegister
{
    public virtual Task<CommitResult> Issue(IssueCommand command, CancellationToken cancellationToken = default) => inner.Issue(command, cancellationToken);

    public virtual Task<CommitResult> Transfer(TransferCommand command, CancellationToken cancellationToken = default) => inner.Transfer(command, cancellationToken);

    public virtual Task<CommitResult> Revoke(RevokeCommand command, CancellationToken cancellationToken = default) => inner.Revoke(command, cancellationToken);

    public virtual Task<ObjectRecord> GetObject(Guid objectId, CancellationToken cancellationToken = default) => inner.GetObject(objectId, cancellationToken);

    public virtual Task<HistoryPage> GetHistory(Guid objectId, long afterSequence, int limit, CancellationToken cancellationToken = default) =>
        inner.GetHistory(objectId, afterSequence, limit, cancellationToken);

    public virtual Task<HeadRecord> GetHead(Guid objectId, CancellationToken cancellationToken = default) => inner.GetHead(objectId, cancellationToken);

    public virtual Task<VdoReceipt> GetReceipt(Guid objectId, string eventHash, CancellationToken cancellationToken = default) =>
        inner.GetReceipt(objectId, eventHash, cancellationToken);

    public virtual Task<ReplayPage> Replay(string? afterCursor, int limit, CancellationToken cancellationToken = default) =>
        inner.Replay(afterCursor, limit, cancellationToken);
}

internal sealed class TemporaryTestDirectory : IDisposable
{
    internal TemporaryTestDirectory()
    {
        var scratch = Environment.GetEnvironmentVariable("VERIK_TEST_SCRATCH");
        var parent = string.IsNullOrWhiteSpace(scratch)
            ? System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vdo-service-tests")
            : System.IO.Path.Combine(scratch, "vdo-service-tests");
        Path = System.IO.Path.Combine(parent, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    internal string Path { get; }

    internal string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        if (Directory.Exists(Path))
        {
            Directory.Delete(Path, recursive: true);
        }
    }
}
