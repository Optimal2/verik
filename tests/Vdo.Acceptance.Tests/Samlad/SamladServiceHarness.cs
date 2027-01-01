// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Vdo.Core;
using Vdo.Crypto;
using Vdo.Register.Abstractions;
using Vdo.Register.Memory;
using Vdo.Register.PostgreSql;
using Vdo.Register.ScooterCoin;
using Vdo.Service;
using Vdo.Service.Tests;

namespace Vdo.Acceptance.Tests.Samlad;

internal sealed class SamladServiceHarness : IAsyncDisposable
{
    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };
    private readonly object _logGate = new();
    private bool _stopped;

    private SamladServiceHarness(
        WebApplication application,
        HttpClient client,
        string rootDirectory,
        string keyDirectory,
        Uri baseAddress)
    {
        Application = application;
        Client = client;
        RootDirectory = rootDirectory;
        KeyDirectory = keyDirectory;
        BaseAddress = baseAddress;
        TrustPath = Path.Combine(keyDirectory, "trust-archive.json");
        Archive = VdoTrustArchiveJson.Deserialize(File.ReadAllBytes(TrustPath));
        Issuer = ReadKey("issuer");
        OwnerA = ReadKey("owner-a");
        OwnerB = ReadKey("owner-b");
        OwnerC = ReadKey("owner-c");
        RegisterKey = ReadKey("register");
        Exporter = ReadKey("exporter");
        OperationLogPath = Path.Combine(rootDirectory, "operations.log");
        EffectiveConfigurationPath = Path.Combine(rootDirectory, "effective-config.json");
        File.WriteAllText(OperationLogPath, "# Synthetic P11 acceptance operations; no credentials are logged.\n", new UTF8Encoding(false));
    }

    internal WebApplication Application { get; }

    internal HttpClient Client { get; }

    internal string RootDirectory { get; }

    internal string KeyDirectory { get; }

    internal Uri BaseAddress { get; }

    internal string TrustPath { get; }

    internal string OperationLogPath { get; }

    internal string EffectiveConfigurationPath { get; }

    internal VdoTrustArchive Archive { get; }

    internal SyntheticKey Issuer { get; }

    internal SyntheticKey OwnerA { get; }

    internal SyntheticKey OwnerB { get; }

    internal SyntheticKey OwnerC { get; }

    internal SyntheticKey RegisterKey { get; }

    internal SyntheticKey Exporter { get; }

    internal string Network { get; private init; } = string.Empty;

    internal static async Task<SamladServiceHarness> StartAsync(
        string adapter,
        string? postgresConnectionString = null,
        string? postgresNetwork = null)
    {
        var scratch = Environment.GetEnvironmentVariable("VERIK_TEST_SCRATCH") ?? Path.GetTempPath();
        var root = Path.Combine(scratch, $"vdo-p11-service-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        WebApplication? application = null;
        HttpClient? client = null;
        try
        {
            var network = adapter switch
            {
                "memory" => "synthetic-p11-memory",
                "postgresql" => postgresNetwork ?? throw new ArgumentNullException(nameof(postgresNetwork)),
                "scootercoin" => ScooterCoinChainOptions.SimnetChainId,
                _ => throw new ArgumentOutOfRangeException(nameof(adapter)),
            };
            var arguments = new List<string>
            {
                "--dev-keys",
                "--environment", "Development",
                "--urls", "http://127.0.0.1:0",
                "--Development:KeyDirectory", root,
                "--Development:Key", "synthetic-p11-auth",
                "--Register:Adapter", adapter,
                "--Logging:LogLevel:Default", "Warning",
            };
            if (adapter == "memory")
            {
                arguments.AddRange(["--Register:Memory:Network", network]);
            }
            else if (adapter == "postgresql")
            {
                arguments.AddRange([
                    "--Register:PostgreSql:Network", network,
                    "--Register:PostgreSql:ConnectionString", postgresConnectionString ?? throw new ArgumentNullException(nameof(postgresConnectionString)),
                ]);
            }

            application = ServiceApplication.Create([.. arguments]);
            await application.StartAsync();
            var addresses = application.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()
                ?? throw new InvalidOperationException("The real Kestrel server did not expose its addresses.");
            var baseAddress = new Uri(Assert.Single(addresses.Addresses));
            Assert.True(baseAddress.IsLoopback, $"The acceptance service must use loopback, not {baseAddress}.");
            client = new HttpClient { BaseAddress = baseAddress };
            client.DefaultRequestHeaders.Add("X-Vdo-Development-Key", "synthetic-p11-auth");
            var generated = Assert.Single(Directory.GetDirectories(root));
            var harness = new SamladServiceHarness(application, client, root, generated, baseAddress)
            {
                Network = network,
            };
            harness.Record($"effective adapter={adapter} track={adapter} network={network} url={baseAddress}");
            var effective = new Dictionary<string, string>
            {
                ["adapter"] = adapter,
                ["network"] = network,
                ["url"] = baseAddress.ToString(),
                ["authentication"] = "synthetic-development-only",
                ["data"] = "synthetic-only",
            };
            await File.WriteAllBytesAsync(
                harness.EffectiveConfigurationPath,
                JsonSerializer.SerializeToUtf8Bytes(effective, IndentedJson));
            return harness;
        }
        catch
        {
            client?.Dispose();
            if (application is not null)
            {
                await application.DisposeAsync();
            }
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
            throw;
        }
    }

    internal IssueCommand Issue(string key) => SyntheticCommands.Issue(Issuer, null, OwnerA, AdapterTrack, Network, Protocol, key);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Keeps command builders on the real service test facade.")]
    internal TransferCommand Transfer(VdoObject value, HeadRecord head, SyntheticKey actor, SyntheticKey recipient, string key) =>
        SyntheticCommands.Transfer(value, head, actor, recipient, key);

    internal RevokeCommand Revoke(VdoObject value, HeadRecord head, string key)
    {
        var template = SyntheticCommands.Revoke(value, head, Issuer, key);
        var unsigned = template.Event with { Reason = new EventReason("demo_revoked", "Synthetic P11 revocation.") };
        var withHash = unsigned with { EventHash = Base64Url.Encode(HashBindings.ComputeEventHash(unsigned)) };
        var signed = withHash with { Signatures = [new VdoSigner().SignEvent(withHash, Issuer.PrivateKey)] };
        return new RevokeCommand(signed, template.ExpectedPreviousHash, key);
    }

    internal Task<HttpResponseMessage> IssueAsync(IssueCommand command) =>
        PostAsync("/v1/objects", SyntheticJson.Issue(command), command.IdempotencyKey);

    internal Task<HttpResponseMessage> TransferAsync(Guid objectId, TransferCommand command) =>
        PostAsync($"/v1/objects/{objectId:D}/transfers", SyntheticJson.Change(command.Event, command.ExpectedPreviousHash), command.IdempotencyKey);

    internal Task<HttpResponseMessage> RevokeAsync(Guid objectId, RevokeCommand command) =>
        PostAsync($"/v1/objects/{objectId:D}/revocations", SyntheticJson.Change(command.Event, command.ExpectedPreviousHash), command.IdempotencyKey);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Keeps HTTP response helpers on the real service test facade.")]
    internal async Task<CommitResult> ReadCommitAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.Content.ReadCommitAsync();
    }

    internal async Task<HeadRecord> HeadAsync(Guid objectId)
    {
        Record($"GET /v1/objects/{objectId:D}/head");
        using var response = await Client.GetAsync($"/v1/objects/{objectId:D}/head");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadJsonAsync<HeadRecord>();
    }

    internal async Task<IReadOnlyList<VdoHistoryEvent>> HistoryAsync(Guid objectId)
    {
        Record($"GET /v1/objects/{objectId:D}/history");
        using var response = await Client.GetAsync($"/v1/objects/{objectId:D}/history?after_sequence=-1&limit=1000");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
        return document.RootElement.GetProperty("events").EnumerateArray()
            .Select(item => VdoJson.DeserializeEvent(item.GetRawText())).ToArray();
    }

    internal async Task<byte[]> ProofBytesAsync(Guid objectId)
    {
        Record($"GET /v1/objects/{objectId:D}/proof");
        using var response = await Client.GetAsync($"/v1/objects/{objectId:D}/proof");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsByteArrayAsync();
    }

    internal async Task<HttpResponseMessage> ProofResponseAsync(Guid objectId)
    {
        Record($"GET /v1/objects/{objectId:D}/proof");
        return await Client.GetAsync($"/v1/objects/{objectId:D}/proof");
    }

    internal async Task<CliProcessResult> VerifyOfflineAsync(byte[] proofBytes, string name)
    {
        var proofPath = Path.Combine(RootDirectory, name + ".vdo-proof.json");
        await File.WriteAllBytesAsync(proofPath, proofBytes);
        Record($"offline-cli verify file={name} trust=local-generated-archive");
        return await OfflineCliProcess.RunAsync(proofPath, TrustPath);
    }

    internal SimulatedChainAccessor ScooterCoinChain()
    {
        var register = Application.Services.GetRequiredService<ScooterCoinRegister>();
        return new SimulatedChainAccessor(register);
    }

    internal async Task StopAsync()
    {
        if (_stopped)
        {
            return;
        }

        Client.Dispose();
        await Application.StopAsync();
        _stopped = true;
        Record("service stopped; subsequent CLI verification is offline");
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        Client.Dispose();
        await Application.DisposeAsync();
        if (Directory.Exists(RootDirectory))
        {
            Directory.Delete(RootDirectory, recursive: true);
        }
    }

    private string AdapterTrack => Network == ScooterCoinChainOptions.SimnetChainId
        ? "scootercoin"
        : Guid.TryParseExact(Network, "D", out _) ? "postgresql" : "memory";

    private string Protocol => AdapterTrack switch
    {
        "memory" => MemoryRegister.ProtocolVersion,
        "postgresql" => PostgreSqlRegister.ProtocolVersion,
        "scootercoin" => ScooterCoinRegister.ProtocolVersion,
        _ => throw new InvalidOperationException(),
    };

    private Task<HttpResponseMessage> PostAsync(string path, byte[] body, string idempotencyKey)
    {
        Record($"POST {path} idempotency={idempotencyKey}");
        var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        request.Content = new ByteArrayContent(body);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return Client.SendAsync(request);
    }

    private SyntheticKey ReadKey(string name)
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(KeyDirectory, name + ".private.json")));
        var root = document.RootElement;
        var reference = new KeyReference(
            root.GetProperty("key_id").GetString()!,
            root.GetProperty("suite").GetString()!,
            root.GetProperty("public_key").GetString()!);
        return new SyntheticKey(Base64Url.Decode(root.GetProperty("private_key").GetString()!), reference);
    }

    private void Record(string operation)
    {
        lock (_logGate)
        {
            File.AppendAllText(OperationLogPath, operation + "\n", new UTF8Encoding(false));
        }
    }
}

internal sealed record IssuedAndTransferred(
    IssueCommand Issue,
    CommitResult IssueResult,
    TransferCommand Transfer,
    CommitResult TransferResult,
    HeadRecord InitialHead,
    HeadRecord FinalHead);

internal static class SamladServiceFlow
{
    internal static async Task<IssuedAndTransferred> IssueAndTransferAsync(SamladServiceHarness service, string keyPrefix)
    {
        var issue = service.Issue(keyPrefix + "-issue");
        CommitResult issueResult;
        using (var response = await service.IssueAsync(issue))
        {
            issueResult = await service.ReadCommitAsync(response);
        }

        var initialHead = await service.HeadAsync(issue.Object.ObjectId);
        var transfer = service.Transfer(issue.Object, initialHead, service.OwnerA, service.OwnerB, keyPrefix + "-transfer");
        CommitResult transferResult;
        using (var response = await service.TransferAsync(issue.Object.ObjectId, transfer))
        {
            transferResult = await service.ReadCommitAsync(response);
        }

        var finalHead = await service.HeadAsync(issue.Object.ObjectId);
        return new IssuedAndTransferred(issue, issueResult, transfer, transferResult, initialHead, finalHead);
    }

    internal static async Task<IssueCommand> IssueOnlyAsync(SamladServiceHarness service, string keyPrefix)
    {
        var issue = service.Issue(keyPrefix + "-issue");
        using var response = await service.IssueAsync(issue);
        _ = await service.ReadCommitAsync(response);
        return issue;
    }
}
