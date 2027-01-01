// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Vdo.Core;
using Vdo.Crypto;
using Vdo.Register.Fabric;
using Vdo.Register.ScooterCoin;

namespace Vdo.Service.Tests;

public sealed class ServiceStartupTests
{
    [Fact]
    public void Unknown_adapter_fails_fast_without_fallback()
    {
        const string adapter = "unknown";
        const string expectedCode = "VDO_CONFIG_REGISTER_ADAPTER_UNKNOWN";
        using var factory = new StartupFactory("Development", new Dictionary<string, string?> { ["Register:Adapter"] = adapter });
        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.Equal(expectedCode, FindConfigurationException(exception).Code);
    }

    [Fact]
    public void Development_authentication_is_refused_in_production()
    {
        using var factory = new StartupFactory("Production", []);
        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.Equal("VDO_CONFIG_DEV_AUTH_PRODUCTION", FindConfigurationException(exception).Code);
    }

    [Fact]
    public void Blank_development_authentication_key_is_refused_at_startup()
    {
        using var directory = new TemporaryTestDirectory();

        var exception = Assert.Throws<ServiceConfigurationException>(() => ServiceApplication.Create(
        [
            "--dev-keys", "--environment", "Development", "--Development:KeyDirectory", directory.Path,
            "--Development:Key", string.Empty,
        ]));

        Assert.Equal("VDO_CONFIG_DEV_AUTH_KEY_INVALID", exception.Code);
    }

    [Theory]
    [InlineData("Register:PostgreSql:MaxWriteAttempts", "0")]
    [InlineData("Register:PostgreSql:MaxWriteAttempts", "9")]
    [InlineData("Register:PostgreSql:RetryBaseDelayMilliseconds", "10001")]
    [InlineData("Register:PostgreSql:CommandTimeoutSeconds", "0")]
    [InlineData("Register:PostgreSql:CommandTimeoutSeconds", "301")]
    public void Invalid_postgresql_write_limits_are_refused_before_the_first_request(string setting, string value)
    {
        using var directory = new TemporaryTestDirectory();

        var exception = Assert.Throws<ServiceConfigurationException>(() => ServiceApplication.Create(
        [
            "--dev-keys", "--environment", "Development", "--Development:KeyDirectory", directory.Path,
            "--Register:Adapter", "postgresql",
            "--Register:PostgreSql:ConnectionString", "Host=127.0.0.1;Database=synthetic_no_connection",
            "--" + setting, value,
        ]));

        Assert.Equal("VDO_CONFIG_POSTGRESQL_OPTION_INVALID", exception.Code);
    }

    [Fact]
    public void Zero_scootercoin_confirmation_depth_is_refused_before_the_first_request()
    {
        using var directory = new TemporaryTestDirectory();

        var exception = Assert.Throws<ServiceConfigurationException>(() => ServiceApplication.Create(
        [
            "--dev-keys", "--environment", "Development", "--Development:KeyDirectory", directory.Path,
            "--Register:Adapter", "scootercoin", "--Register:ScooterCoin:RequiredConfirmationDepth", "0",
        ]));

        Assert.Equal("VDO_CONFIG_SCOOTERCOIN_OPTION_INVALID", exception.Code);
    }

    [Theory]
    [InlineData("BatchSize")]
    [InlineData("RequiredConfirmationDepth")]
    public void Zero_postgresql_anchoring_limits_are_refused_before_startup(string setting)
    {
        using var directory = new TemporaryTestDirectory();

        var exception = Assert.Throws<ServiceConfigurationException>(() => ServiceApplication.Create(
        [
            "--dev-keys", "--environment", "Development", "--Development:KeyDirectory", directory.Path,
            "--Register:Adapter", "postgresql",
            "--Register:PostgreSql:ConnectionString", "Host=127.0.0.1;Database=synthetic_no_connection",
            "--Register:PostgreSql:Anchoring:Enabled", "true",
            "--Register:PostgreSql:Anchoring:" + setting, "0",
        ]));

        Assert.Equal("VDO_CONFIG_POSTGRESQL_ANCHORING_OPTION_INVALID", exception.Code);
    }

    [Fact]
    public async Task Dev_keys_are_generated_only_by_the_explicit_switch_and_the_host_starts()
    {
        using var directory = new TemporaryTestDirectory();
        await using var application = ServiceApplication.Create(
        [
            "--dev-keys",
            "--environment", "Development",
            "--urls", "http://127.0.0.1:0",
            "--Development:KeyDirectory", directory.Path,
        ]);
        await application.StartAsync();
        Assert.Single(Directory.GetDirectories(directory.Path));
        var generated = Directory.GetDirectories(directory.Path)[0];
        Assert.True(File.Exists(Path.Combine(generated, "trust-archive.json")));
        Assert.True(File.Exists(Path.Combine(generated, "exporter.private.json")));
        Assert.False(File.Exists(Path.Combine(generated, "exporter.mldsa.private.json")));
        using var exporterDocument = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(generated, "exporter.private.json")));
        Assert.NotEqual(VdoConstants.Ed25519MLDsa44V1, exporterDocument.RootElement.GetProperty("suite").GetString());
        await application.StopAsync();
    }

    [Fact]
    public async Task Hybrid_profile_generates_separate_test_keys_and_activates_only_on_request()
    {
        using var directory = new TemporaryTestDirectory();
        await using var application = ServiceApplication.Create(
        [
            "--dev-keys",
            "--environment", "Development",
            "--urls", "http://127.0.0.1:0",
            "--Development:KeyDirectory", directory.Path,
            "--Security:SignatureProfile", VdoConstants.Ed25519MLDsa44V1,
        ]);
        await application.StartAsync();
        var generated = Assert.Single(Directory.GetDirectories(directory.Path));
        Assert.True(File.Exists(Path.Combine(generated, "exporter.private.json")));
        Assert.True(File.Exists(Path.Combine(generated, "exporter.mldsa.private.json")));
        var keyMaterial = application.Services.GetRequiredService<ServiceKeyMaterial>();
        Assert.Equal(VdoConstants.Ed25519MLDsa44V1, keyMaterial.Exporter.Reference.Suite);
        Assert.Equal(HybridSignatureProfile.PrivateKeyLength, keyMaterial.Exporter.PrivateKey.Length);
        await application.StopAsync();
    }

    [Fact]
    public async Task Hybrid_activation_without_the_separate_ML_DSA_key_fails_at_startup()
    {
        using var directory = new TemporaryTestDirectory();
        await using var development = ServiceApplication.Create(
        [
            "--dev-keys", "--environment", "Development", "--urls", "http://127.0.0.1:0",
            "--Development:KeyDirectory", directory.Path,
        ]);
        var generated = Assert.Single(Directory.GetDirectories(directory.Path));

        var exception = Assert.Throws<ServiceConfigurationException>(() => ServiceApplication.Create(
        [
            "--environment", "Development",
            "--Security:TrustArchivePath", Path.Combine(generated, "trust-archive.json"),
            "--Security:ExportPrivateKeyPath", Path.Combine(generated, "exporter.private.json"),
            "--Register:Memory:PrivateKeyPath", Path.Combine(generated, "register.private.json"),
            "--Security:SignatureProfile", VdoConstants.Ed25519MLDsa44V1,
        ]));

        Assert.Equal("VDO_CONFIG_MLDSA_KEY_REQUIRED", exception.Code);
    }

    [Fact]
    public async Task Hybrid_key_file_does_not_bypass_explicit_profile_activation()
    {
        using var directory = new TemporaryTestDirectory();
        await using var development = ServiceApplication.Create(
        [
            "--dev-keys", "--environment", "Development", "--urls", "http://127.0.0.1:0",
            "--Development:KeyDirectory", directory.Path,
            "--Security:SignatureProfile", VdoConstants.Ed25519MLDsa44V1,
        ]);
        var generated = Assert.Single(Directory.GetDirectories(directory.Path));
        var exporter = development.Services.GetRequiredService<ServiceKeyMaterial>().Exporter;
        var hybridPath = Path.Combine(generated, "combined-exporter.private.json");
        await File.WriteAllBytesAsync(hybridPath, SyntheticJson.PrivateKey(new SyntheticKey(exporter.PrivateKey, exporter.Reference)));

        var exception = Assert.Throws<ServiceConfigurationException>(() => ServiceApplication.Create(
        [
            "--environment", "Development",
            "--Security:TrustArchivePath", Path.Combine(generated, "trust-archive.json"),
            "--Security:ExportPrivateKeyPath", hybridPath,
            "--Register:Memory:PrivateKeyPath", Path.Combine(generated, "register.private.json"),
        ]));

        Assert.Equal("VDO_CONFIG_HYBRID_ACTIVATION_REQUIRED", exception.Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Hybrid_register_or_anchor_key_requires_explicit_profile_activation(bool anchoring)
    {
        using var directory = new TemporaryTestDirectory();
        await using var development = ServiceApplication.Create(
        [
            "--dev-keys", "--environment", "Development", "--urls", "http://127.0.0.1:0",
            "--Development:KeyDirectory", directory.Path,
        ]);
        var generated = Assert.Single(Directory.GetDirectories(directory.Path));
        var hybrid = CreateHybridKey();
        var hybridPath = Path.Combine(generated, "hybrid-register.private.json");
        await File.WriteAllBytesAsync(hybridPath, SyntheticJson.PrivateKey(hybrid));
        var postgreSqlNetwork = Guid.NewGuid().ToString("D");
        var postgreSqlRegisterPath = directory.File("postgresql-register.private.json");
        var trustedKeys = development.Services.GetRequiredService<ServiceKeyMaterial>().TrustArchive.Keys.ToList();
        trustedKeys.Add(Trusted(
            hybrid.Public,
            anchoring ? ScooterCoinChainOptions.SimnetChainId : "synthetic-memory-local"));
        if (anchoring)
        {
            var postgreSqlRegister = SyntheticKey.Create();
            await File.WriteAllBytesAsync(postgreSqlRegisterPath, SyntheticJson.PrivateKey(postgreSqlRegister));
            trustedKeys.Add(Trusted(postgreSqlRegister.Public, postgreSqlNetwork));
        }
        var trustPath = directory.File("hybrid-register-trust-archive.json");
        await File.WriteAllBytesAsync(trustPath, VdoTrustArchiveJson.Serialize(new VdoTrustArchive(1, trustedKeys)));
        var arguments = new List<string>
        {
            "--environment", "Development",
            "--Security:TrustArchivePath", trustPath,
            "--Security:ExportPrivateKeyPath", Path.Combine(generated, "exporter.private.json"),
        };
        if (anchoring)
        {
            arguments.AddRange(
            [
                "--Register:Adapter", "postgresql",
                "--Register:PostgreSql:ConnectionString", "Host=127.0.0.1;Database=synthetic_no_connection",
                "--Register:PostgreSql:Network", postgreSqlNetwork,
                "--Register:PostgreSql:PrivateKeyPath", postgreSqlRegisterPath,
                "--Register:PostgreSql:Anchoring:Enabled", "true",
                "--Register:PostgreSql:Anchoring:PrivateKeyPath", hybridPath,
            ]);
        }
        else
        {
            arguments.AddRange(["--Register:Memory:PrivateKeyPath", hybridPath]);
        }

        var exception = Assert.Throws<ServiceConfigurationException>(() => ServiceApplication.Create(arguments.ToArray()));

        Assert.Equal("VDO_CONFIG_HYBRID_ACTIVATION_REQUIRED", exception.Code);
    }

    [Fact]
    public async Task Unsupported_selected_ML_DSA_provider_fails_at_startup_without_downgrade()
    {
        using var directory = new TemporaryTestDirectory();
        string[] arguments =
        [
            "--dev-keys", "--environment", "Development", "--urls", "http://127.0.0.1:0",
            "--Development:KeyDirectory", directory.Path,
            "--Security:SignatureProfile", VdoConstants.Ed25519MLDsa44V1,
            "--Security:MLDsaProvider", MLDsaProviders.DotNet,
        ];
        if (new DotNetMLDsaProvider().IsSupported(MLDsaParameterSet.MLDsa44))
        {
            await using var supported = ServiceApplication.Create(arguments);
            return;
        }

        var exception = Assert.Throws<ServiceConfigurationException>(() => ServiceApplication.Create(arguments));
        Assert.Equal("VDO_CONFIG_MLDSA_PROVIDER_UNSUPPORTED", exception.Code);
    }

    [Fact]
    public async Task PostgreSql_anchoring_dev_keys_create_a_separate_trusted_chain_key_without_starting_a_network()
    {
        using var directory = new TemporaryTestDirectory();
        await using var application = ServiceApplication.Create(
        [
            "--dev-keys", "--environment", "Development", "--urls", "http://127.0.0.1:0",
            "--Development:KeyDirectory", directory.Path,
            "--Register:Adapter", "postgresql",
            "--Register:PostgreSql:ConnectionString", "Host=127.0.0.1;Database=synthetic_no_connection",
            "--Register:PostgreSql:Anchoring:Enabled", "true",
        ]);
        var generated = Assert.Single(Directory.GetDirectories(directory.Path));
        Assert.True(File.Exists(Path.Combine(generated, "anchor.private.json")));
        Assert.NotNull(application.Services.GetService<PostgreSqlAnchoringRuntime>());
        await application.StopAsync();
    }

    [Fact]
    public void PostgreSql_anchoring_rejects_an_unknown_backend_without_network_access()
    {
        using var directory = new TemporaryTestDirectory();
        var exception = Assert.Throws<ServiceConfigurationException>(() => ServiceApplication.Create(
        [
            "--dev-keys", "--environment", "Development",
            "--Development:KeyDirectory", directory.Path,
            "--Register:Adapter", "postgresql",
            "--Register:PostgreSql:ConnectionString", "Host=127.0.0.1;Database=synthetic_no_connection",
            "--Register:PostgreSql:Anchoring:Enabled", "true",
            "--Register:PostgreSql:Anchoring:Backend", "automatic-public-fallback",
        ]));
        Assert.Equal("VDO_CONFIG_POSTGRESQL_ANCHORING_BACKEND_UNKNOWN", exception.Code);
    }

    [Theory]
    [InlineData("Register:Fabric:ChannelId", null, "VDO_CONFIG_FABRIC_SETTING_REQUIRED")]
    [InlineData("Register:Fabric:GenesisHash", "ABC", "VDO_CONFIG_FABRIC_SETTING_INVALID")]
    [InlineData("Register:Fabric:PackageId", null, "VDO_CONFIG_FABRIC_SETTING_REQUIRED")]
    [InlineData("Register:Fabric:Gateway", null, "VDO_CONFIG_FABRIC_SETTING_REQUIRED")]
    [InlineData("Register:Fabric:Gateway", "memory", "VDO_CONFIG_FABRIC_GATEWAY_UNKNOWN")]
    [InlineData("Register:Fabric:AllowedWritingOrganizations", "Org1MSP", "VDO_CONFIG_FABRIC_SETTING_INVALID")]
    [InlineData("Register:Fabric:RequiredEndorsingOrganizations", "Org1MSP,Org3MSP", "VDO_CONFIG_FABRIC_SETTING_INVALID")]
    [InlineData("Register:Fabric:MspId", "Org3MSP", "VDO_CONFIG_FABRIC_SETTING_INVALID")]
    [InlineData("Register:Fabric:Endpoint", null, "VDO_CONFIG_FABRIC_SETTING_REQUIRED")]
    [InlineData("Register:Fabric:Endpoint", "https://fabric.example.invalid:7051", "VDO_CONFIG_FABRIC_ENDPOINT_INVALID")]
    public void Missing_or_invalid_fabric_settings_fail_fast_with_stable_codes(
        string setting,
        string? value,
        string expectedCode)
    {
        using var directory = new TemporaryTestDirectory();
        var settings = ValidFabricSettings(directory.Path);
        if (setting == "Register:Fabric:Endpoint")
        {
            settings["--Register:Fabric:Gateway"] = "grpc";
        }
        string argumentSetting = "--" + setting;
        if (value is null)
        {
            settings.Remove(argumentSetting);
        }
        else
        {
            settings[argumentSetting] = value;
        }

        var exception = Assert.Throws<ServiceConfigurationException>(() => ServiceApplication.Create(Arguments(settings)));
        Assert.Equal(expectedCode, exception.Code);
    }

    [Fact]
    public async Task Explicit_loopback_grpc_gateway_is_registered_without_contacting_a_network()
    {
        using var directory = new TemporaryTestDirectory();
        var settings = ValidFabricSettings(directory.Path);
        settings["--Register:Fabric:Gateway"] = "grpc";
        settings["--Register:Fabric:Endpoint"] = "http://127.0.0.1:7051";
        settings["--Register:Fabric:UseTls"] = "false";
        string certificatePath = Path.Combine(directory.Path, "identity-certificate.pem");
        string privateKeyPath = Path.Combine(directory.Path, "identity-private.pem");
        using (var key = ECDsa.Create(ECCurve.NamedCurves.nistP256))
        {
            var request = new CertificateRequest("CN=synthetic-service-fabric", key, HashAlgorithmName.SHA256);
            using X509Certificate2 certificate = request.CreateSelfSigned(
                new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero),
                new DateTimeOffset(2035, 1, 1, 0, 0, 0, TimeSpan.Zero));
            await File.WriteAllTextAsync(certificatePath, certificate.ExportCertificatePem());
            await File.WriteAllTextAsync(privateKeyPath, key.ExportECPrivateKeyPem());
        }
        settings["--Register:Fabric:CertificatePath"] = certificatePath;
        settings["--Register:Fabric:IdentityPrivateKeyPath"] = privateKeyPath;

        await using var application = ServiceApplication.Create(Arguments(settings));
        Assert.IsType<FabricGrpcGateway>(application.Services.GetRequiredService<IFabricGateway>());
        Assert.IsType<FabricRegister>(application.Services.GetRequiredService<FabricRegister>());
    }

    private static SyntheticKey CreateHybridKey()
    {
        var classicalPrivate = RandomNumberGenerator.GetBytes(HybridSignatureProfile.Ed25519PrivateKeyLength);
        var classicalPublic = new Org.BouncyCastle.Crypto.Parameters.Ed25519PrivateKeyParameters(classicalPrivate)
            .GeneratePublicKey().GetEncoded();
        var mlDsa = new BouncyCastleMLDsaProvider().GenerateKey(MLDsaParameterSet.MLDsa44);
        return new SyntheticKey(
            HybridSignatureProfile.CombinePrivateKeys(classicalPrivate, mlDsa.PrivateKey),
            HybridSignatureProfile.CreateKeyReference(classicalPublic, mlDsa.PublicKey));
    }

    private static VdoTrustedKey Trusted(KeyReference reference, string network) => new(
        reference.KeyId,
        reference.Suite,
        reference.PublicKey,
        VdoTrustRoles.Register,
        network,
        VdoTime.Parse("2020-01-01T00:00:00.000Z"),
        VdoTime.Parse("2035-01-01T00:00:00.000Z"),
        null);

    private static Dictionary<string, string?> ValidFabricSettings(string directory) => new()
    {
        ["--dev-keys"] = null,
        ["--environment"] = "Development",
        ["--urls"] = "http://127.0.0.1:0",
        ["--Development:KeyDirectory"] = directory,
        ["--Register:Adapter"] = "fabric",
        ["--Register:Fabric:Gateway"] = "simulator",
        ["--Register:Fabric:ChannelId"] = ServiceFixture.FabricChannel,
        ["--Register:Fabric:GenesisHash"] = ServiceFixture.FabricGenesis,
        ["--Register:Fabric:ChaincodeName"] = "vdo-fabric-chaincode-v1",
        ["--Register:Fabric:ChaincodeVersion"] = "1.0.0",
        ["--Register:Fabric:PackageId"] = ServiceFixture.FabricPackage,
        ["--Register:Fabric:MspId"] = "Org1MSP",
        ["--Register:Fabric:AllowedWritingOrganizations"] = "Org1MSP,Org2MSP",
        ["--Register:Fabric:RequiredEndorsingOrganizations"] = "Org1MSP,Org2MSP",
    };

    private static string[] Arguments(Dictionary<string, string?> settings) => settings
        .SelectMany(pair => pair.Value is null && pair.Key == "--dev-keys" ? [pair.Key] : new[] { pair.Key, pair.Value! })
        .ToArray();

    private static ServiceConfigurationException FindConfigurationException(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is ServiceConfigurationException configuration)
            {
                return configuration;
            }
        }

        throw new Xunit.Sdk.XunitException($"No configuration exception was found in {exception.GetType().Name}.");
    }

    private sealed class StartupFactory(string environment, Dictionary<string, string?> configuration) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(environment);
            foreach (var pair in configuration)
            {
                builder.UseSetting(pair.Key, pair.Value);
            }
        }
    }
}
