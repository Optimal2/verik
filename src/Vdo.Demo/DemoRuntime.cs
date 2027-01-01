// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Vdo.Core;
using Vdo.Crypto;
using Vdo.Service;

namespace Vdo.Demo;

internal sealed partial class DemoRuntime : IHostedService, IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _disposed;
    private DemoOptions _options;
    private readonly string _workingRoot;
    private WebApplication? _service;
    private HttpClient? _client;
    private DemoSigning? _signing;
    private SqlAnchoringDemo? _sqlAnchoring;
    private string? _sessionDirectory;
    private string? _trustPath;
    private RegisterInfo? _register;
    private JsonElement _registerElement;
    private VdoObject? _object;
    private JsonElement? _objectElement;
    private string? _objectHash;
    private HeadInfo? _head;
    private JsonElement? _headElement;
    private JsonElement? _historyElement;
    private byte[]? _originalProof;
    private byte[]? _tamperedProof;
    private DemoProofInfo? _proofInfo;
    private JsonElement? _lastReceipt;
    private bool _serviceRunning;
    private bool _stopCompleted;

    internal DemoRuntime(DemoOptions options, string? configuredWorkingDirectory)
    {
        _options = options;
        _workingRoot = configuredWorkingDirectory ??
            Environment.GetEnvironmentVariable("VERIK_TEST_SCRATCH") ??
            DefaultWorkingRoot();
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await StartServiceCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _ = _gate.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_stopCompleted)
        {
            return;
        }

        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (_service is not null)
            {
                if (_serviceRunning)
                {
                    await _service.StopAsync(cancellationToken).ConfigureAwait(false);
                    _serviceRunning = false;
                }

                await _service.DisposeAsync().ConfigureAwait(false);
                _service = null;
            }

            _client?.Dispose();
            _client = null;
            DeleteSessionDirectory();
            _stopCompleted = true;
        }
        finally
        {
            _ = _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (!_stopCompleted)
        {
            await StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    internal async Task<DemoState> StateAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return BuildState();
        }
        finally
        {
            _ = _gate.Release();
        }
    }

    internal async Task<DemoAction> ResetAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await RestartSessionCoreAsync(cancellationToken).ConfigureAwait(false);
            return new DemoAction(BuildState(), DemoJson.Element(new { reset = true }), []);
        }
        finally
        {
            _ = _gate.Release();
        }
    }

    private async Task RestartSessionCoreAsync(CancellationToken cancellationToken)
    {
        if (_service is not null)
        {
            if (_serviceRunning)
            {
                await _service.StopAsync(cancellationToken).ConfigureAwait(false);
            }

            await _service.DisposeAsync().ConfigureAwait(false);
            _service = null;
        }

        _client?.Dispose();
        _client = null;
        DeleteSessionDirectory();
        ClearSession();
        await StartServiceCoreAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task StartServiceCoreAsync(CancellationToken cancellationToken)
    {
        _sessionDirectory = Path.Combine(_workingRoot, $"vdo-demo-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_sessionDirectory);
        try
        {
            _service = ServiceApplication.Create(_options.CreateServiceArguments(_sessionDirectory));
            await _service.StartAsync(cancellationToken).ConfigureAwait(false);
            var server = _service.Services.GetRequiredService<IServer>();
            var address = server.Features.Get<IServerAddressesFeature>()?.Addresses.SingleOrDefault()
                ?? throw new InvalidOperationException("The in-process service did not publish its loopback address.");
            if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || !IsLoopback(uri))
            {
                throw new InvalidOperationException("The in-process service address is not loopback.");
            }

            _client = new HttpClient { BaseAddress = uri, Timeout = TimeSpan.FromSeconds(40) };
            _client.DefaultRequestHeaders.Add("X-Vdo-Development-Key", "synthetic-local-development");
            _serviceRunning = true;
            LoadIdentities();
            _sqlAnchoring = new SqlAnchoringDemo(_sessionDirectory, RequireSigning());
            await RefreshRegisterAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            _serviceRunning = false;
            if (_service is not null)
            {
                await _service.DisposeAsync().ConfigureAwait(false);
                _service = null;
            }

            throw new DemoRequestException(
                StatusCodes.Status500InternalServerError,
                "register_unavailable",
                $"Den valda adaptern '{_options.Adapter}' kunde inte starta. Kontrollera att dess lokala miljö och obligatoriska konfiguration finns.",
                new Dictionary<string, object?> { ["adapter"] = _options.Adapter, ["reason"] = exception.Message });
        }
    }

    private void LoadIdentities()
    {
        var directory = Directory.EnumerateFiles(_sessionDirectory!, "trust-archive.json", SearchOption.AllDirectories).SingleOrDefault()
            ?? throw new InvalidOperationException("The generated development trust archive was not found.");
        _trustPath = directory;
        var keyDirectory = Path.GetDirectoryName(directory)!;
        _signing = new DemoSigning(new Dictionary<string, DemoIdentity>(StringComparer.Ordinal)
        {
            ["issuer"] = ReadIdentity(keyDirectory, "issuer", "Utfärdare Demo AB", "issuer"),
            ["alice"] = ReadIdentity(keyDirectory, "owner-a", "Alice", "holder"),
            ["bob"] = ReadIdentity(keyDirectory, "owner-b", "Bob", "holder"),
            ["carol"] = ReadIdentity(keyDirectory, "owner-c", "Carol", "holder"),
            ["register"] = ReadIdentity(keyDirectory, "register", "SQL receipt signer", "register"),
            ["exporter"] = ReadIdentity(keyDirectory, "exporter", "Proof exporter", "exporter"),
        });
    }

    private static DemoIdentity ReadIdentity(string directory, string fileName, string label, string role)
    {
        var path = Path.Combine(directory, fileName + ".private.json");
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        var root = document.RootElement;
        var reference = new KeyReference(
            root.GetProperty("key_id").GetString()!,
            root.GetProperty("suite").GetString()!,
            root.GetProperty("public_key").GetString()!);
        var privateKey = Base64Url.Decode(root.GetProperty("private_key").GetString()!, VdoErrorCodes.InvalidObject);
        var mlDsaPath = Path.Combine(directory, fileName + ".mldsa.private.json");
        if (File.Exists(mlDsaPath))
        {
            using var mlDsaDocument = JsonDocument.Parse(File.ReadAllBytes(mlDsaPath));
            var mlDsaRoot = mlDsaDocument.RootElement;
            var mlDsaPublic = Base64Url.Decode(mlDsaRoot.GetProperty("public_key").GetString()!, VdoErrorCodes.InvalidObject);
            var mlDsaPrivate = Base64Url.Decode(mlDsaRoot.GetProperty("private_key").GetString()!, VdoErrorCodes.InvalidObject);
            reference = HybridSignatureProfile.CreateKeyReference(Base64Url.Decode(reference.PublicKey), mlDsaPublic);
            privateKey = HybridSignatureProfile.CombinePrivateKeys(privateKey, mlDsaPrivate);
        }

        return new DemoIdentity(label, role, reference, privateKey);
    }

    private DemoState BuildState()
    {
        var register = _register ?? throw new InvalidOperationException("The demo runtime has not started.");
        return new DemoState(
            _serviceRunning,
            register.Adapter,
            _registerElement,
            _signing!.Identities.Values.Select(identity => identity.Public).ToArray(),
            _object?.ObjectId,
            _objectElement,
            _objectHash,
            _headElement,
            _historyElement,
            _proofInfo,
            _lastReceipt,
            AdapterChoices(),
            BuildReceiptView(),
            RequireSqlAnchoring().State());
    }

    private void ClearSession()
    {
        _signing = null;
        _sqlAnchoring = null;
        _trustPath = null;
        _register = null;
        _registerElement = default;
        _object = null;
        _objectElement = null;
        _objectHash = null;
        _head = null;
        _headElement = null;
        _historyElement = null;
        _originalProof = null;
        _tamperedProof = null;
        _proofInfo = null;
        _lastReceipt = null;
        _serviceRunning = false;
    }

    private void DeleteSessionDirectory()
    {
        if (_sessionDirectory is not null && Directory.Exists(_sessionDirectory))
        {
            Directory.Delete(_sessionDirectory, recursive: true);
        }

        _sessionDirectory = null;
    }

    private static string DefaultWorkingRoot()
    {
        var localApplicationData = Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify);
        var perUserRoot = string.IsNullOrWhiteSpace(localApplicationData)
            ? Path.GetTempPath()
            : localApplicationData;
        return Path.Combine(perUserRoot, "Verik", "demo");
    }

    private WebApplication RequireService() => _service ?? throw Stopped();

    private DemoSigning RequireSigning() => _signing ?? throw new InvalidOperationException("Synthetic demo identities are unavailable.");

    private SqlAnchoringDemo RequireSqlAnchoring() => _sqlAnchoring ?? throw new InvalidOperationException("The SQL anchoring demo is unavailable.");

    private static bool IsLoopback(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttp && (uri.Host == "localhost" || System.Net.IPAddress.TryParse(uri.Host, out var address) && System.Net.IPAddress.IsLoopback(address));

    private static DemoRequestException Stopped() => new(
        StatusCodes.Status409Conflict,
        "register_unavailable",
        "Den verkliga tjänsten är stoppad. Offlineverifiering fungerar, men onlineåtgärder kräver att tjänsten startas igen.");
}
