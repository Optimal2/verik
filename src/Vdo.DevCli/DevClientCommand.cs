// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vdo.Cli;
using Vdo.Core;
using Vdo.Crypto;

namespace Vdo.DevCli;

/// <summary>Runs the explicitly synthetic, loopback-only client used by the executable tutorial.</summary>
internal static class DevClientCommand
{
    private const string PrivateKeyFormat = "vdo-service-private-key-v1";
    private const string SessionFormat = "vdo-tutorial-session-v1";
    private const string DevelopmentKey = "synthetic-local-development";
    private const string MemoryNetwork = "synthetic-tutorial-memory";
    private const string ScooterCoinNetwork = "scootercoin-simnet";
    private static readonly DateTimeOffset ValidFrom = VdoTime.Parse("2020-01-01T00:00:00.000Z");
    private static readonly DateTimeOffset ValidTo = VdoTime.Parse("2035-01-01T00:00:00.000Z");
    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    internal static int Run(string[] args, TextWriter output)
    {
        if (args.Length == 0)
        {
            throw new CliFailureException(CliErrorCodes.InvalidArguments);
        }

        var options = DevOptions.Parse(args);
        if (options.Command == "dev-init")
        {
            return Initialise(options, output);
        }

        using var client = new HttpClient { BaseAddress = options.Service, Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.Add("X-Vdo-Development-Key", DevelopmentKey);
        return options.Command switch
        {
            "dev-issue" => Issue(options, client, output),
            "dev-transfer" => Transfer(options, client, output),
            "dev-compete" => Compete(options, client, output),
            "dev-revoke" => Revoke(options, client, output),
            "dev-export" => Export(options, client, output),
            _ => throw new CliFailureException(CliErrorCodes.InvalidArguments),
        };
    }

    private static int Initialise(DevOptions options, TextWriter output)
    {
        var directory = options.Directory;
        if (File.Exists(directory) || Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory).Any())
        {
            throw new CliFailureException(CliErrorCodes.InvalidArguments);
        }

        Directory.CreateDirectory(directory);
        var keys = new Dictionary<string, PrivateKeyFile>(StringComparer.Ordinal)
        {
            ["issuer"] = GenerateKey(),
            ["owner-a"] = GenerateKey(),
            ["owner-b"] = GenerateKey(),
            ["owner-c"] = GenerateKey(),
            ["register-memory"] = GenerateKey(),
            ["register-scootercoin"] = GenerateKey(),
            ["exporter"] = GenerateKey(),
        };
        foreach (var pair in keys)
        {
            WritePrivateKey(Path.Combine(directory, pair.Key + ".private.json"), pair.Value);
        }

        var trusted = new[]
        {
            Trusted(keys["issuer"], VdoTrustRoles.Issuer, "*"),
            Trusted(keys["owner-a"], VdoTrustRoles.Owner, "*"),
            Trusted(keys["owner-b"], VdoTrustRoles.Owner, "*"),
            Trusted(keys["owner-c"], VdoTrustRoles.Owner, "*"),
            Trusted(keys["register-memory"], VdoTrustRoles.Register, MemoryNetwork),
            Trusted(keys["register-scootercoin"], VdoTrustRoles.Register, ScooterCoinNetwork),
            Trusted(keys["exporter"], VdoTrustRoles.Exporter, "*"),
        };
        var archive = new VdoTrustArchive(1, trusted);
        WriteJsonFile(Path.Combine(directory, "trust-archive.json"), JsonNode.Parse(VdoTrustArchiveJson.Serialize(archive, indented: true))!);
        Write(output, new JsonObject
        {
            ["result"] = "SYNTHETIC_KEYS_CREATED",
            ["directory"] = directory,
            ["trust_archive"] = Path.Combine(directory, "trust-archive.json"),
            ["memory_network"] = MemoryNetwork,
            ["scootercoin_network"] = ScooterCoinNetwork,
        });
        return 0;
    }

    private static int Issue(DevOptions options, HttpClient client, TextWriter output)
    {
        var register = Send(client, HttpMethod.Get, "/v1/register").RequireSuccess();
        var track = String(register.Body, "track");
        var network = String(register.Body, "network");
        var protocol = String(register.Body, "protocol_version");
        var issuer = ReadPrivateKey(KeyPath(options.Directory, "issuer"));
        var owner = ReadPrivateKey(KeyPath(options.Directory, "owner-a"));
        var signer = new VdoSigner();
        var createdAt = Now();
        var placeholder = new VdoObject(
            VdoConstants.ObjectFormat,
            Guid.NewGuid(),
            issuer.Reference,
            owner.Reference,
            createdAt,
            JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["course"] = "TUTORIAL-1",
                ["synthetic"] = true,
            }),
            null,
            new RegisterReference(track, network, protocol),
            VdoConstants.HashAlgorithm,
            Placeholder(issuer.Reference));
        var value = placeholder with { IssuerSignature = signer.SignObject(placeholder, issuer.PrivateKey) };
        var issue = SignEvent(new VdoHistoryEvent(
            VdoConstants.EventVersion,
            0,
            "issue",
            value.ObjectId,
            Base64Url.Encode(HashBindings.ComputeObjectHash(value)),
            null,
            issuer.Reference,
            owner.Reference,
            createdAt.AddMilliseconds(1),
            null,
            Base64Url.Encode(new byte[32]),
            [Placeholder(issuer.Reference)]), issuer, signer);
        var request = new JsonObject
        {
            ["object"] = Node(VdoJson.SerializeObject(value)),
            ["event"] = Node(VdoJson.SerializeEvent(issue)),
        };
        SaveSession(options.Directory, value);
        WriteOptional(options.RequestOut, request);
        if (options.PrepareOnly)
        {
            Write(output, Prepared("issue", value.ObjectId, "/v1/objects", options.RequestOut!, "tutorial-issue-001"));
            return 0;
        }

        var response = Send(client, HttpMethod.Post, "/v1/objects", request, "tutorial-issue-001").RequireSuccess();
        Write(output, Completed("ISSUE_ACCEPTED", value.ObjectId, response, request));
        return 0;
    }

    private static int Transfer(DevOptions options, HttpClient client, TextWriter output)
    {
        var value = ReadSession(options.Directory);
        var head = ReadHead(client, value.ObjectId);
        var actor = ReadPrivateKey(KeyPath(options.Directory, options.Actor!));
        var recipient = ReadPrivateKey(KeyPath(options.Directory, options.Recipient!));
        var request = Change(value, head, actor, recipient, "transfer", null);
        var path = $"/v1/objects/{value.ObjectId:D}/transfers";
        WriteOptional(options.RequestOut, request);
        if (options.PrepareOnly)
        {
            Write(output, Prepared("transfer", value.ObjectId, path, options.RequestOut!, "tutorial-transfer-001"));
            return 0;
        }

        var response = Send(client, HttpMethod.Post, path, request, "tutorial-transfer-001").RequireSuccess();
        Write(output, Completed("TRANSFER_ACCEPTED", value.ObjectId, response, request));
        return 0;
    }

    private static int Compete(DevOptions options, HttpClient client, TextWriter output)
    {
        var value = ReadSession(options.Directory);
        var head = ReadHead(client, value.ObjectId);
        var actor = ReadPrivateKey(KeyPath(options.Directory, options.Actor!));
        var firstRecipient = ReadPrivateKey(KeyPath(options.Directory, options.FirstRecipient!));
        var secondRecipient = ReadPrivateKey(KeyPath(options.Directory, options.SecondRecipient!));
        var first = Change(value, head, actor, firstRecipient, "transfer", null);
        var second = Change(value, head, actor, secondRecipient, "transfer", null);
        var path = $"/v1/objects/{value.ObjectId:D}/transfers";
        if (options.PrepareOnly)
        {
            var firstPath = options.RequestOutPrefix + "-a.json";
            var secondPath = options.RequestOutPrefix + "-b.json";
            WriteJsonFile(firstPath, first);
            WriteJsonFile(secondPath, second);
            Write(output, new JsonObject
            {
                ["result"] = "REQUEST_PREPARED",
                ["operation"] = "competing_transfers",
                ["object_id"] = value.ObjectId.ToString("D"),
                ["request_path"] = path,
                ["first_request_file"] = firstPath,
                ["second_request_file"] = secondPath,
                ["first_idempotency_key"] = "tutorial-compete-a",
                ["second_idempotency_key"] = "tutorial-compete-b",
            });
            return 0;
        }

        var accepted = Send(client, HttpMethod.Post, path, first, "tutorial-compete-a").RequireSuccess();
        var refused = Send(client, HttpMethod.Post, path, second, "tutorial-compete-b");
        if (refused.Status != 409 || ErrorCode(refused) != "conflicting_transfer")
        {
            throw new CliFailureException(CliErrorCodes.Internal);
        }

        Write(output, new JsonObject
        {
            ["result"] = "COMPETING_TRANSFER_REFUSED",
            ["object_id"] = value.ObjectId.ToString("D"),
            ["first"] = Attempt(accepted, first),
            ["second"] = Attempt(refused, second),
        });
        return 0;
    }

    private static int Revoke(DevOptions options, HttpClient client, TextWriter output)
    {
        var value = ReadSession(options.Directory);
        var head = ReadHead(client, value.ObjectId);
        var issuer = ReadPrivateKey(KeyPath(options.Directory, "issuer"));
        var request = Change(
            value,
            head,
            issuer,
            null,
            "revoke",
            new EventReason("tutorial_revoked", "Synthetic tutorial revocation"));
        var path = $"/v1/objects/{value.ObjectId:D}/revocations";
        WriteOptional(options.RequestOut, request);
        if (options.PrepareOnly)
        {
            Write(output, Prepared("revoke", value.ObjectId, path, options.RequestOut!, "tutorial-revoke-001"));
            return 0;
        }

        var response = Send(client, HttpMethod.Post, path, request, "tutorial-revoke-001").RequireSuccess();
        Write(output, Completed("REVOCATION_ACCEPTED", value.ObjectId, response, request));
        return 0;
    }

    private static int Export(DevOptions options, HttpClient client, TextWriter output)
    {
        var value = ReadSession(options.Directory);
        var path = $"/v1/objects/{value.ObjectId:D}/proof";
        var response = Send(client, HttpMethod.Get, path).RequireSuccess();
        File.WriteAllBytes(options.Output!, response.Bytes);
        Write(output, new JsonObject
        {
            ["result"] = "PROOF_EXPORTED",
            ["object_id"] = value.ObjectId.ToString("D"),
            ["status"] = response.Status,
            ["output"] = options.Output,
            ["head_sequence"] = response.Body.GetProperty("head").GetProperty("sequence").GetInt64(),
            ["state"] = response.Body.GetProperty("head").GetProperty("state").GetString(),
        });
        return 0;
    }

    private static JsonObject Change(
        VdoObject value,
        DevHead head,
        PrivateKeyFile actor,
        PrivateKeyFile? recipient,
        string operation,
        EventReason? reason)
    {
        var signer = new VdoSigner();
        var change = SignEvent(new VdoHistoryEvent(
            VdoConstants.EventVersion,
            head.Sequence + 1,
            operation,
            value.ObjectId,
            Base64Url.Encode(HashBindings.ComputeObjectHash(value)),
            head.EventHash,
            actor.Reference,
            recipient?.Reference,
            Now(),
            reason,
            Base64Url.Encode(new byte[32]),
            [Placeholder(actor.Reference)]), actor, signer);
        return new JsonObject
        {
            ["event"] = Node(VdoJson.SerializeEvent(change)),
            ["expected_previous_hash"] = head.EventHash,
        };
    }

    private static DevHead ReadHead(HttpClient client, Guid objectId)
    {
        var response = Send(client, HttpMethod.Get, $"/v1/objects/{objectId:D}/head").RequireSuccess();
        return new DevHead(
            response.Body.GetProperty("sequence").GetInt64(),
            String(response.Body, "event_hash"));
    }

    private static DevResponse Send(
        HttpClient client,
        HttpMethod method,
        string path,
        JsonObject? body = null,
        string? idempotencyKey = null)
    {
        try
        {
            using var request = new HttpRequestMessage(method, path);
            if (idempotencyKey is not null)
            {
                request.Headers.Add("Idempotency-Key", idempotencyKey);
            }

            if (body is not null)
            {
                request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body));
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            }

            using var response = client.Send(request, HttpCompletionOption.ResponseHeadersRead);
            using var buffer = new MemoryStream();
            response.Content.ReadAsStream().CopyTo(buffer);
            if (buffer.Length > VdoConstants.MaxJsonBytes)
            {
                throw new CliFailureException(CliErrorCodes.InputTooLarge);
            }

            var bytes = buffer.ToArray();
            using var document = JsonDocument.Parse(bytes);
            return new DevResponse((int)response.StatusCode, bytes, document.RootElement.Clone());
        }
        catch (CliFailureException)
        {
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException)
        {
            throw new CliFailureException("register_unavailable");
        }
    }

    private static PrivateKeyFile ReadPrivateKey(string path)
    {
        try
        {
            using var document = JsonDocument.Parse(InputFileReader.ReadJson(path, 16 * 1024));
            var root = document.RootElement;
            var fields = new[] { "format", "suite", "key_id", "public_key", "private_key" };
            if (root.ValueKind != JsonValueKind.Object ||
                !root.EnumerateObject().Select(property => property.Name).Order().SequenceEqual(fields.Order()) ||
                String(root, "format") != PrivateKeyFormat)
            {
                throw new CliFailureException(VdoErrorCodes.InvalidObject);
            }

            var reference = new KeyReference(String(root, "key_id"), String(root, "suite"), String(root, "public_key"));
            var privateKey = Base64Url.Decode(String(root, "private_key"));
            var publicKey = Base64Url.Decode(reference.PublicKey);
            var suite = VdoSignatureSuiteRegistry.Default.Get(reference.Suite);
            if (privateKey.Length == 0 || publicKey.Length != suite.PublicKeyLength ||
                reference.KeyId != VdoKeyIds.FromPublicKey(publicKey))
            {
                throw new CliFailureException(VdoErrorCodes.InvalidObject);
            }

            return new PrivateKeyFile(reference, privateKey);
        }
        catch (CliFailureException)
        {
            throw;
        }
        catch (Exception exception) when (exception is JsonException or VdoFormatException or FormatException or ArgumentException)
        {
            throw new CliFailureException(VdoErrorCodes.InvalidObject);
        }
    }

    private static VdoObject ReadSession(string directory)
    {
        using var document = JsonDocument.Parse(InputFileReader.ReadJson(Path.Combine(directory, "session.json"), VdoConstants.MaxJsonBytes));
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || String(root, "format") != SessionFormat)
        {
            throw new CliFailureException(VdoErrorCodes.InvalidObject);
        }

        return VdoJson.DeserializeObject(root.GetProperty("object").GetRawText());
    }

    private static void SaveSession(string directory, VdoObject value) => WriteJsonFile(
        Path.Combine(directory, "session.json"),
        new JsonObject
        {
            ["format"] = SessionFormat,
            ["object"] = Node(VdoJson.SerializeObject(value)),
        });

    private static PrivateKeyFile GenerateKey()
    {
        using var algorithm = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var parameters = algorithm.ExportParameters(includePrivateParameters: true);
        var publicKey = new byte[65];
        publicKey[0] = 4;
        parameters.Q.X!.CopyTo(publicKey, 1);
        parameters.Q.Y!.CopyTo(publicKey, 33);
        var reference = VdoSignatureSuiteRegistry.Default.Get(VdoConstants.EcdsaSecp256r1Sha256).CreateKeyReference(publicKey);
        return new PrivateKeyFile(reference, parameters.D!);
    }

    private static void WritePrivateKey(string path, PrivateKeyFile key)
    {
        var body = new JsonObject
        {
            ["format"] = PrivateKeyFormat,
            ["suite"] = key.Reference.Suite,
            ["key_id"] = key.Reference.KeyId,
            ["public_key"] = key.Reference.PublicKey,
            ["private_key"] = Base64Url.Encode(key.PrivateKey),
        };
        WriteJsonFile(path, body);
    }

    private static VdoTrustedKey Trusted(PrivateKeyFile key, string role, string network) => new(
        key.Reference.KeyId,
        key.Reference.Suite,
        key.Reference.PublicKey,
        role,
        network,
        ValidFrom,
        ValidTo,
        null);

    private static VdoHistoryEvent SignEvent(VdoHistoryEvent value, PrivateKeyFile actor, VdoSigner signer)
    {
        var withHash = value with { EventHash = Base64Url.Encode(HashBindings.ComputeEventHash(value)) };
        return withHash with { Signatures = [signer.SignEvent(withHash, actor.PrivateKey)] };
    }

    private static DateTimeOffset Now()
    {
        var now = DateTimeOffset.UtcNow;
        return new DateTimeOffset(now.Ticks - now.Ticks % TimeSpan.TicksPerMillisecond, TimeSpan.Zero);
    }

    private static Signature Placeholder(KeyReference key) => new(key.Suite, key.KeyId, Base64Url.Encode(new byte[64]));

    private static string KeyPath(string directory, string name) => Path.Combine(directory, name + ".private.json");

    private static JsonNode Node(byte[] json) => JsonNode.Parse(json)!;

    private static string String(JsonElement value, string name) =>
        value.GetProperty(name).GetString() ?? throw new CliFailureException(VdoErrorCodes.InvalidObject);

    private static void WriteOptional(string? path, JsonObject body)
    {
        if (path is not null)
        {
            WriteJsonFile(path, body);
        }
    }

    private static void WriteJsonFile(string path, JsonNode body) =>
        File.WriteAllText(path, body.ToJsonString(IndentedJson).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n", new UTF8Encoding(false));

    private static JsonObject Prepared(string operation, Guid objectId, string path, string file, string key) => new()
    {
        ["result"] = "REQUEST_PREPARED",
        ["operation"] = operation,
        ["object_id"] = objectId.ToString("D"),
        ["request_path"] = path,
        ["request_file"] = file,
        ["idempotency_key"] = key,
    };

    private static JsonObject Completed(string result, Guid objectId, DevResponse response, JsonObject request) => new()
    {
        ["result"] = result,
        ["object_id"] = objectId.ToString("D"),
        ["status"] = response.Status,
        ["request"] = request.DeepClone(),
        ["response"] = JsonNode.Parse(response.Body.GetRawText()),
    };

    private static JsonObject Attempt(DevResponse response, JsonObject request) => new()
    {
        ["status"] = response.Status,
        ["request"] = request.DeepClone(),
        ["response"] = JsonNode.Parse(response.Body.GetRawText()),
    };

    private static string ErrorCode(DevResponse response) =>
        response.Body.TryGetProperty("code", out var code) ? code.GetString() ?? string.Empty : string.Empty;

    private static void Write(TextWriter output, JsonObject body) =>
        output.WriteLine(body.ToJsonString(IndentedJson).Replace("\r\n", "\n", StringComparison.Ordinal));

    private sealed record PrivateKeyFile(KeyReference Reference, byte[] PrivateKey);

    private sealed record DevHead(long Sequence, string EventHash);

    private sealed record DevResponse(int Status, byte[] Bytes, JsonElement Body)
    {
        internal DevResponse RequireSuccess()
        {
            if (Status is >= 200 and < 300)
            {
                return this;
            }

            var code = ErrorCode(this);
            throw new CliFailureException(code.Length == 0 ? CliErrorCodes.Internal : code);
        }
    }

    private sealed record DevOptions(
        string Command,
        string Directory,
        Uri? Service,
        string? Actor,
        string? Recipient,
        string? FirstRecipient,
        string? SecondRecipient,
        string? RequestOut,
        string? RequestOutPrefix,
        string? Output,
        bool PrepareOnly)
    {
        internal static DevOptions Parse(string[] args)
        {
            var command = args[0];
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            var prepareOnly = false;
            for (var index = 1; index < args.Length; index++)
            {
                if (args[index] == "--prepare-only" && !prepareOnly)
                {
                    prepareOnly = true;
                    continue;
                }

                if (!args[index].StartsWith("--", StringComparison.Ordinal) || index + 1 >= args.Length ||
                    !values.TryAdd(args[index], args[++index]))
                {
                    throw new CliFailureException(CliErrorCodes.InvalidArguments);
                }
            }

            var directory = Required(values, "--directory");
            var actor = Optional(values, "--actor");
            var recipient = Optional(values, "--recipient");
            var first = Optional(values, "--first-recipient");
            var second = Optional(values, "--second-recipient");
            var requestOut = Optional(values, "--request-out");
            var requestPrefix = Optional(values, "--request-out-prefix");
            var output = Optional(values, "--output");
            var serviceText = Optional(values, "--service");
            var allowed = command switch
            {
                "dev-init" => new[] { "--directory" },
                "dev-issue" => new[] { "--directory", "--service", "--request-out" },
                "dev-transfer" => new[] { "--directory", "--service", "--actor", "--recipient", "--request-out" },
                "dev-compete" => new[] { "--directory", "--service", "--actor", "--first-recipient", "--second-recipient", "--request-out-prefix" },
                "dev-revoke" => new[] { "--directory", "--service", "--request-out" },
                "dev-export" => new[] { "--directory", "--service", "--output" },
                _ => throw new CliFailureException(CliErrorCodes.InvalidArguments),
            };
            if (values.Keys.Any(key => !allowed.Contains(key, StringComparer.Ordinal)) ||
                command == "dev-init" && (serviceText is not null || prepareOnly) ||
                command != "dev-init" && serviceText is null ||
                command == "dev-transfer" && (actor is null || recipient is null) ||
                command == "dev-compete" && (actor is null || first is null || second is null) ||
                command == "dev-export" && output is null ||
                prepareOnly && requestOut is null && requestPrefix is null ||
                !prepareOnly && requestPrefix is not null ||
                requestOut is not null && requestPrefix is not null)
            {
                throw new CliFailureException(CliErrorCodes.InvalidArguments);
            }

            Uri? service = null;
            if (serviceText is not null)
            {
                if (!Uri.TryCreate(serviceText, UriKind.Absolute, out service) || service.Scheme != Uri.UriSchemeHttp ||
                    !service.IsLoopback || !string.IsNullOrEmpty(service.UserInfo) || service.AbsolutePath != "/" ||
                    !string.IsNullOrEmpty(service.Query) || !string.IsNullOrEmpty(service.Fragment))
                {
                    throw new CliFailureException(CliErrorCodes.InvalidArguments);
                }
            }

            return new DevOptions(
                command,
                directory,
                service,
                actor,
                recipient,
                first,
                second,
                requestOut,
                requestPrefix,
                output,
                prepareOnly);
        }

        private static string Required(Dictionary<string, string> values, string name) =>
            Optional(values, name) ?? throw new CliFailureException(CliErrorCodes.InvalidArguments);

        private static string? Optional(Dictionary<string, string> values, string name)
        {
            _ = values.TryGetValue(name, out var value);
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
    }
}
