// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Vdo.Register.Abstractions;
using Vdo.Register.Fabric;

namespace Vdo.Service;

internal sealed class FabricAdapterRegistration : IRegisterAdapterRegistration
{
    public string Name => "fabric";

    public RegisterAdapterDescriptor Register(IServiceCollection services, IConfiguration configuration)
    {
        var options = ReadOptions(configuration);
        string mspId = Required(configuration, "Register:Fabric:MspId");
        if (!options.AllowedWritingOrganizations.Contains(mspId, StringComparer.Ordinal))
        {
            throw Invalid("Register:Fabric:MspId must be one of the allowed writing organisations.");
        }

        string gatewayKind = Required(configuration, "Register:Fabric:Gateway");
        _ = services.AddConfiguredSignatures(configuration, "Fabric", options.Network);
        services.AddSingleton(options);
        switch (gatewayKind)
        {
            case "simulator":
                services.AddSingleton<FabricSimulatorOwner>(provider => new FabricSimulatorOwner(
                    options,
                    mspId,
                    provider.GetRequiredService<ISignatureVerifier>()));
                services.AddSingleton<IFabricGateway>(provider => provider.GetRequiredService<FabricSimulatorOwner>().Gateway);
                break;
            case "grpc":
                RegisterGrpc(services, configuration, options, mspId);
                break;
            default:
                throw new ServiceConfigurationException(
                    "VDO_CONFIG_FABRIC_GATEWAY_UNKNOWN",
                    "Register:Fabric:Gateway must be exactly simulator or grpc.");
        }

        services.AddSingleton<FabricRegister>(provider => new FabricRegister(
            provider.GetRequiredService<IFabricGateway>(),
            provider.GetRequiredService<ISignatureVerifier>(),
            provider.GetRequiredService<IReceiptSigner>(),
            provider.GetRequiredService<FabricRegisterOptions>(),
            provider.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IRegister>(provider => provider.GetRequiredService<FabricRegister>());
        bool live = gatewayKind == "grpc";
        return new RegisterAdapterDescriptor(
            Name,
            FabricRegisterOptions.Track,
            options.Network,
            FabricRegister.ProtocolVersion,
            live
                ? "The transaction is in a validated committed block on the configured channel; ordering and validation follow the configured Fabric policy."
                : "The deterministic in-process simulator has committed a validated synthetic block; this is not live Fabric evidence and has no persistence.",
            live);
    }

    internal static string ConfiguredNetwork(IConfiguration configuration)
    {
        string channel = Required(configuration, "Register:Fabric:ChannelId");
        string genesis = Required(configuration, "Register:Fabric:GenesisHash");
        return channel + ":" + genesis;
    }

    private static FabricRegisterOptions ReadOptions(IConfiguration configuration)
    {
        var options = new FabricRegisterOptions
        {
            ChannelId = Required(configuration, "Register:Fabric:ChannelId"),
            GenesisHash = Required(configuration, "Register:Fabric:GenesisHash"),
            ChaincodeName = Required(configuration, "Register:Fabric:ChaincodeName"),
            ChaincodeVersion = Required(configuration, "Register:Fabric:ChaincodeVersion"),
            PackageId = Required(configuration, "Register:Fabric:PackageId"),
            AllowedWritingOrganizations = Organizations(configuration, "Register:Fabric:AllowedWritingOrganizations"),
            RequiredEndorsingOrganizations = Organizations(configuration, "Register:Fabric:RequiredEndorsingOrganizations"),
        };
        try
        {
            options.ValidateConfiguration();
            return options;
        }
        catch (ArgumentException exception)
        {
            throw new ServiceConfigurationException("VDO_CONFIG_FABRIC_SETTING_INVALID", exception.Message);
        }
    }

    private static void RegisterGrpc(
        IServiceCollection services,
        IConfiguration configuration,
        FabricRegisterOptions options,
        string mspId)
    {
        string endpoint = Required(configuration, "Register:Fabric:Endpoint");
        bool useTls = Boolean(configuration, "Register:Fabric:UseTls", true);
        ValidateEndpoint(endpoint, useTls);
        byte[] certificatePem = ServiceKeyMaterial.ReadLimitedFile(
            Required(configuration, "Register:Fabric:CertificatePath"),
            1024 * 1024);
        string privateKeyPem = Encoding.UTF8.GetString(ServiceKeyMaterial.ReadLimitedFile(
            Required(configuration, "Register:Fabric:IdentityPrivateKeyPath"),
            16 * 1024));
        string? tlsRootPath = configuration["Register:Fabric:TlsRootCertificatePath"];
        string? tlsServerName = configuration["Register:Fabric:TlsServerName"];
        byte[]? tlsRoot = null;
        if (useTls)
        {
            if (string.IsNullOrWhiteSpace(tlsRootPath) || string.IsNullOrWhiteSpace(tlsServerName))
            {
                throw RequiredSetting("Register:Fabric:TlsRootCertificatePath and Register:Fabric:TlsServerName are required when TLS is enabled.");
            }

            tlsRoot = ServiceKeyMaterial.ReadLimitedFile(tlsRootPath, 1024 * 1024);
            ValidateCertificate(tlsRoot, "TLS root");
        }

        ValidateCertificate(certificatePem, "client");
        var signer = new PemFabricIdentitySigner(certificatePem, privateKeyPem);
        services.AddSingleton(signer);
        services.AddSingleton<IFabricGateway>(_ => new FabricGrpcGateway(new FabricGrpcGatewayOptions
        {
            Endpoint = endpoint,
            ChannelId = options.ChannelId,
            ChaincodeName = options.ChaincodeName,
            MspId = mspId,
            CertificatePem = certificatePem,
            Signer = signer,
            UseTls = useTls,
            TlsRootCertificatePem = tlsRoot,
            TlsServerName = tlsServerName ?? string.Empty,
            EndorsingOrganizations = options.RequiredEndorsingOrganizations,
        }));
    }

    private static void ValidateEndpoint(string endpoint, bool useTls)
    {
        bool valid = Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
            uri.Host is "localhost" or "127.0.0.1" or "::1" &&
            (useTls ? uri.Scheme == Uri.UriSchemeHttps : uri.Scheme == Uri.UriSchemeHttp);
        if (!valid)
        {
            throw new ServiceConfigurationException(
                "VDO_CONFIG_FABRIC_ENDPOINT_INVALID",
                "Register:Fabric:Endpoint must be an explicit loopback HTTP endpoint matching Register:Fabric:UseTls.");
        }
    }

    private static void ValidateCertificate(byte[] pem, string role)
    {
        try
        {
            using X509Certificate2 certificate = X509Certificate2.CreateFromPem(Encoding.UTF8.GetString(pem));
            if (role == "client")
            {
                using ECDsa? publicKey = certificate.GetECDsaPublicKey();
                if (publicKey is null)
                {
                    throw new CryptographicException("The client certificate does not contain an ECDSA public key.");
                }
            }
        }
        catch (Exception exception) when (exception is CryptographicException or ArgumentException)
        {
            throw new ServiceConfigurationException(
                "VDO_CONFIG_FABRIC_IDENTITY_INVALID",
                $"The configured Fabric {role} certificate could not be parsed as a PEM certificate.");
        }
    }

    private static string[] Organizations(IConfiguration configuration, string key)
    {
        string[] values = Required(configuration, key).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return values.Length == 0 ? throw RequiredSetting($"Configuration value {key} must contain at least two organisation identifiers.") : values;
    }

    private static bool Boolean(IConfiguration configuration, string key, bool defaultValue)
    {
        string? value = configuration[key];
        if (string.IsNullOrWhiteSpace(value))
        {
            return defaultValue;
        }

        return bool.TryParse(value, out bool parsed)
            ? parsed
            : throw new ServiceConfigurationException("VDO_CONFIG_FABRIC_OPTION_INVALID", $"Configuration value {key} must be true or false.");
    }

    private static string Required(IConfiguration configuration, string key)
    {
        string? value = configuration[key];
        return !string.IsNullOrWhiteSpace(value) ? value : throw RequiredSetting($"Configuration value {key} is required for Fabric.");
    }

    private static ServiceConfigurationException RequiredSetting(string message) =>
        new("VDO_CONFIG_FABRIC_SETTING_REQUIRED", message);

    private static ServiceConfigurationException Invalid(string message) =>
        new("VDO_CONFIG_FABRIC_SETTING_INVALID", message);
}

internal sealed class FabricSimulatorOwner : IDisposable
{
    private readonly SimulatedFabricIdentity[] _identities;

    internal FabricSimulatorOwner(FabricRegisterOptions options, string mspId, ISignatureVerifier signatures)
    {
        _identities = options.AllowedWritingOrganizations.Select(organisation => new SimulatedFabricIdentity(organisation)).ToArray();
        var ledger = new FabricLedgerSimulator(options, _identities, signatures);
        Gateway = new SimulatedFabricGateway(ledger, _identities.Single(identity => identity.MspId == mspId));
    }

    internal SimulatedFabricGateway Gateway { get; }

    public void Dispose()
    {
        foreach (SimulatedFabricIdentity identity in _identities)
        {
            identity.Dispose();
        }
    }
}

internal sealed class PemFabricIdentitySigner : IFabricIdentitySigner, IDisposable
{
    private readonly ECDsa _key = ECDsa.Create();

    internal PemFabricIdentitySigner(byte[] certificatePem, string privateKeyPem)
    {
        try
        {
            using X509Certificate2 certificate = X509Certificate2.CreateFromPem(Encoding.UTF8.GetString(certificatePem));
            using ECDsa publicKey = certificate.GetECDsaPublicKey() ?? throw new CryptographicException("An ECDSA identity is required.");
            _key.ImportFromPem(privateKeyPem);
            ECParameters expected = publicKey.ExportParameters(false);
            ECParameters actual = _key.ExportParameters(false);
            if (!expected.Q.X!.AsSpan().SequenceEqual(actual.Q.X!) || !expected.Q.Y!.AsSpan().SequenceEqual(actual.Q.Y!))
            {
                throw new CryptographicException("The Fabric identity private key does not match its certificate.");
            }
        }
        catch (Exception exception) when (exception is CryptographicException or ArgumentException)
        {
            _key.Dispose();
            throw new ServiceConfigurationException(
                "VDO_CONFIG_FABRIC_IDENTITY_INVALID",
                "The Fabric client certificate and private key must be a matching PEM-encoded ECDSA identity.");
        }
    }

    public byte[] Sign(ReadOnlySpan<byte> message) =>
        _key.SignData(message.ToArray(), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);

    public void Dispose() => _key.Dispose();
}
