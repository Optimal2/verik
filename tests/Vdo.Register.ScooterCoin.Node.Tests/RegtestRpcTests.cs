// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Org.BouncyCastle.Crypto.Parameters;
using Vdo.Core;
using Vdo.Crypto;
using Vdo.Register.Abstractions;

namespace Vdo.Register.ScooterCoin.Node.Tests;

public sealed class RegtestRpcTests
{
    [RegtestFact]
    [Trait("KraverRegtestRpc", "true")]
    public async Task Regtest_batch_anchor_exports_proof_verifies_offline_and_checks_reorg()
    {
        RegtestSimulatorServer? simulator = null;
        if (Environment.GetEnvironmentVariable("VERIK_REGTEST_SIMULATOR") == "1")
        {
            simulator = new RegtestSimulatorServer(new Uri(Environment.GetEnvironmentVariable("VERIK_REGTEST_RPC_URL")!));
        }

        await using (simulator)
        {
            RegtestConfiguration configuration = RegtestConfiguration.FromEnvironment(simulator?.Fake.GenesisHash);
            using var observer = new RegtestRpcObserver();
            using var client = new HttpClient(observer) { Timeout = RegtestConfiguration.RequestTimeout + TimeSpan.FromSeconds(5) };
            var report = new RegtestReport(configuration.ReportPath);
            await ExecuteFullFlow(configuration, client, observer, report);
        }
    }

    [Theory]
    [InlineData("main", false)]
    [InlineData("regtest", true)]
    public async Task Preflight_refuses_wrong_chain_or_genesis_before_wallet_or_write_calls(string chainName, bool wrongGenesis)
    {
        var fake = new FakeScooterCoinNode { ChainName = chainName };
        if (wrongGenesis)
        {
            fake.ReportedGenesisHash = new string('0', 64);
        }

        using var observer = new RegtestRpcObserver(fake);
        using var client = new HttpClient(observer);
        var configuration = new RegtestConfiguration(
            new Uri("http://127.0.0.1:18443/"),
            "synthetic-user",
            "synthetic-password",
            fake.GenesisHash,
            "synthetic-wallet",
            null,
            Path.Combine(Path.GetTempPath(), "unused-regtest-artifacts"),
            "python");
        var report = new RegtestReport(null);

        await Assert.ThrowsAsync<InvalidOperationException>(() => Preflight(configuration, client, observer, report));

        Assert.Equal("FAIL", report.Overall);
        Assert.DoesNotContain(observer.Calls, method => method is
            "getwalletinfo" or "listunspent" or "createrawtransaction" or "sendrawtransaction" or "generatetoaddress");
        Assert.Equal(wrongGenesis ? "getblockhash" : "getblockchaininfo", observer.LastCall);
    }

    private static async Task ExecuteFullFlow(
        RegtestConfiguration configuration,
        HttpClient client,
        RegtestRpcObserver observer,
        RegtestReport report)
    {
        Directory.CreateDirectory(configuration.ArtifactDirectory);
        var context = RegtestProofContext.Create();
        await Preflight(configuration, client, observer, report);

        ScooterCoinRpcChain? chain = null;
        await report.RunStep("wallet_startup", "getwalletinfo", observer, async () =>
        {
            var options = new ScooterCoinRpcOptions
            {
                RpcUrl = configuration.Url,
                RpcUser = configuration.User,
                Password = configuration.Password,
                ExpectedChainName = "regtest",
                ExpectedGenesisHash = configuration.ExpectedGenesisHash,
                RequiredConfirmationDepth = 2,
                WalletName = configuration.WalletName,
                RequestTimeout = RegtestConfiguration.RequestTimeout,
                MaxAnchorFee = 0.001m,
                MaxReadRetries = 1,
            };
            chain = await ScooterCoinRpcChain.CreateAsync(options, client);
            return $"Wallet {configuration.WalletName} is unlocked on the validated regtest node.";
        });

        using (chain!)
        {
            var batch = new ScooterCoinBatchAnchor(chain!, context.AnchorSignatures, new ScooterCoinChainOptions
            {
                InitialFundingOutPoint = new ChainOutPoint(new string('0', 64), 0),
                ExpectedGenesisHash = configuration.ExpectedGenesisHash,
                RequiredConfirmationDepth = 2,
            });
            ChainOutPoint? funding = null;
            await report.RunStep("funding", "listunspent", observer, async () =>
            {
                funding = await chain!.GetWalletFundingOutPoint();
                return $"Selected synthetic regtest funding output {funding.TransactionId}:{funding.OutputIndex}.";
            });

            PreparedScooterCoinAnchor? prepared = null;
            await report.RunStep("anchor_one_batch", "sendrawtransaction", observer, async () =>
            {
                prepared = await batch.PrepareAsync(context.Issue.Event.EventHash, funding!);
                await batch.BroadcastAsync(prepared);
                ChainTransactionObservation? submitted = await batch.ObserveAsync(prepared);
                if (submitted is null)
                {
                    throw new InvalidOperationException("The anchor transaction disappeared immediately after submission.");
                }

                return $"Anchored one synthetic event batch in transaction {prepared.TransactionId}.";
            });

            ChainTransactionObservation? observation = null;
            await report.RunStep("mine_and_wait_for_confirmations", "generatetoaddress", observer, async () =>
            {
                await chain!.MineRegtestBlocks(2);
                for (var attempt = 0; attempt < 20; attempt++)
                {
                    observation = await batch.ObserveAsync(prepared!);
                    if (observation?.ConfirmationDepth >= 2 && observation.Status == ChainTransactionStatus.Confirmed)
                    {
                        return $"Reached confirmation depth {observation.ConfirmationDepth} at block {observation.BlockHash}.";
                    }

                    await Task.Delay(250);
                }

                throw new InvalidOperationException("The anchor did not reach two confirmations within the bounded wait.");
            });

            VdoReceipt? anchorReceipt = null;
            await report.RunStep("export_proof", "gettxoutproof", observer, async () =>
            {
                anchorReceipt = await batch.CreateReceiptAsync(
                    prepared!,
                    context.Issue.Object.ObjectId,
                    context.Issue.Event,
                    new Guid("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"),
                    1,
                    1,
                    1,
                    0,
                    [],
                    observation!,
                    DateTimeOffset.UtcNow);
                byte[] rawHeader = await chain!.GetRawBlockHeader(observation!.BlockHash!);
                string proofPath = Path.Combine(configuration.ArtifactDirectory, "regtest.vdo-proof.json");
                string trustPath = Path.Combine(configuration.ArtifactDirectory, "trust-archive.json");
                string headerPath = Path.Combine(configuration.ArtifactDirectory, "anchor-block-header.bin");
                await File.WriteAllBytesAsync(proofPath, context.CreateProof(anchorReceipt));
                await File.WriteAllBytesAsync(trustPath, VdoTrustArchiveJson.Serialize(context.Archive, indented: true));
                await File.WriteAllBytesAsync(headerPath, rawHeader);
                report.ProofPath = proofPath;
                report.TrustArchivePath = trustPath;
                report.RawHeaderPath = headerPath;
                return "Exported the signed proof, trust archive and separate raw block header.";
            });

            await report.RunStep("offline_csharp_verification", "none", observer, () =>
            {
                VdoProof proof = VdoJson.DeserializeProof(File.ReadAllBytes(report.ProofPath!));
                VdoTrustArchive archive = VdoTrustArchiveJson.Deserialize(File.ReadAllBytes(report.TrustArchivePath!));
                byte[] rawHeader = File.ReadAllBytes(report.RawHeaderPath!);
                VdoVerificationResult verification = VdoProofCrypto.Verify(proof, archive);
                if (!verification.IsValid)
                {
                    throw new InvalidOperationException($"C# proof verification failed: {verification.ErrorCode}.");
                }

                VdoReceipt exportedAnchor = Assert.Single(proof.Receipts, receipt => receipt.Role == "anchor");
                if (!ScooterCoinRpcReceiptVerifier.VerifyAnchor(exportedAnchor, rawHeader))
                {
                    throw new InvalidOperationException("The C# node receipt verifier rejected the exported anchor.");
                }

                return Task.FromResult<string?>("C# verified the complete proof, batch branch, transaction, header and Merkle inclusion offline.");
            });

            await report.RunStep("offline_pyverify_verification", "none", observer, () =>
                VerifyWithPython(configuration, report));

            await report.RunStep("reorg_check", "invalidateblock", observer, async () =>
            {
                string invalidatedHash = observation!.BlockHash!;
                long invalidatedHeight = observation.BlockHeight!.Value;
                try
                {
                    _ = await RegtestRpc.Invoke(client, configuration, "invalidateblock", [invalidatedHash]);
                }
                catch (RegtestRpcException exception) when (exception.Code == -32601)
                {
                    return "PASS without reorg execution: this node does not support invalidateblock.";
                }

                ChainTransactionObservation? after = await batch.ObserveAsync(prepared!);
                if (after?.Status == ChainTransactionStatus.Confirmed && after.ConfirmationDepth > 0)
                {
                    throw new InvalidOperationException("The anchor remained confirmed after its block was invalidated.");
                }

                try
                {
                    JsonElement activeHash = await RegtestRpc.Invoke(
                        client, configuration, "getblockhash", [invalidatedHeight]);
                    if (string.Equals(activeHash.GetString(), invalidatedHash, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException("The invalidated block is still reported at the active height.");
                    }
                }
                catch (RegtestRpcException exception) when (exception.Code == -8)
                {
                    // A real node has no replacement block yet: the active chain now ends below that height.
                }

                return $"invalidateblock displaced the anchor block; the transaction is now {after?.Status.ToString() ?? "unknown"}.";
            });
        }

        report.Complete();
    }

    private static async Task Preflight(
        RegtestConfiguration configuration,
        HttpClient client,
        RegtestRpcObserver observer,
        RegtestReport report)
    {
        await report.RunStep("node_version", "getnetworkinfo", observer, async () =>
        {
            JsonElement info = await RegtestRpc.Invoke(client, configuration, "getnetworkinfo", []);
            string version = info.GetProperty("version").ToString();
            string subversion = info.TryGetProperty("subversion", out JsonElement sub) ? sub.GetString() ?? string.Empty : string.Empty;
            report.SetNode(version + " " + subversion, null, null);
            return report.NodeVersion;
        });
        await report.RunStep("chain_is_regtest", "getblockchaininfo", observer, async () =>
        {
            JsonElement info = await RegtestRpc.Invoke(client, configuration, "getblockchaininfo", []);
            string chain = info.GetProperty("chain").GetString() ?? string.Empty;
            report.SetNode(null, chain, null);
            if (!string.Equals(chain, "regtest", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Refusing chain '{chain}': only regtest is permitted.");
            }

            return "The node reports chain=regtest.";
        });
        await report.RunStep("genesis_binding", "getblockhash", observer, async () =>
        {
            JsonElement hash = await RegtestRpc.Invoke(client, configuration, "getblockhash", [0]);
            string genesis = hash.GetString() ?? string.Empty;
            report.SetNode(null, null, genesis);
            if (!string.Equals(genesis, configuration.ExpectedGenesisHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("The node genesis hash differs from the trusted regtest genesis hash.");
            }

            return $"Genesis hash {genesis} matches the operator-pinned value.";
        });
    }

    private static async Task<string?> VerifyWithPython(RegtestConfiguration configuration, RegtestReport report)
    {
        string repositoryRoot = FindRepositoryRoot();
        var start = new ProcessStartInfo(configuration.PythonExecutable)
        {
            WorkingDirectory = Path.Combine(repositoryRoot, "tools"),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        start.ArgumentList.Add("-m");
        start.ArgumentList.Add("pyverify");
        start.ArgumentList.Add(report.ProofPath!);
        start.ArgumentList.Add("--trust");
        start.ArgumentList.Add(report.TrustArchivePath!);
        start.ArgumentList.Add("--raw-header");
        start.ArgumentList.Add(report.RawHeaderPath!);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Python did not start.");
        Task<string> outputTask = process.StandardOutput.ReadToEndAsync();
        Task<string> errorTask = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }

            throw new TimeoutException("pyverify did not exit within 30 seconds.");
        }

        string output = await outputTask;
        string error = await errorTask;
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"pyverify exited with {process.ExitCode}: {Trim(output + " " + error)}");
        }

        using JsonDocument result = JsonDocument.Parse(output);
        if (result.RootElement.GetProperty("result").GetString() != "VALID_AS_EXPORTED")
        {
            throw new InvalidOperationException("pyverify did not return VALID_AS_EXPORTED.");
        }

        return "tools/pyverify returned VALID_AS_EXPORTED for the exported regtest proof.";
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Vdo.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new DirectoryNotFoundException("Repository root was not found.");
    }

    private static string Trim(string value) => value.Length <= 1000 ? value : value[..1000];

    private sealed record RegtestKey(byte[] PrivateKey, KeyReference Public);

    private sealed class CryptoSignatures(RegtestKey key) : ISignatureVerifier, IReceiptSigner
    {
        private readonly VdoSigner _signer = new();
        private readonly VdoVerifier _verifier = new();

        public string Suite => key.Public.Suite;

        public string KeyId => key.Public.KeyId;

        public Signature Sign(ReadOnlySpan<byte> preimage) =>
            _signer.SignPreimage(preimage.ToArray(), key.Public, key.PrivateKey);

        public bool Verify(KeyReference reference, Signature signature, ReadOnlySpan<byte> preimage) =>
            _verifier.VerifyPreimage(preimage.ToArray(), reference, signature).IsValid;
    }

    private sealed class RegtestProofContext
    {
        private RegtestKey _exporter = null!;
        private readonly VdoSigner _signer = new();

        internal required RegtestIssue Issue { get; init; }

        internal required VdoTrustArchive Archive { get; init; }

        internal required CryptoSignatures AnchorSignatures { get; init; }

        internal static RegtestProofContext Create()
        {
            string sqlNetwork = "00000000-0000-0000-0000-000000000001";
            RegtestKey issuer = CreateKey("issuer");
            RegtestKey owner = CreateKey("owner");
            RegtestKey sqlRegister = CreateKey("sql-register");
            RegtestKey anchorRegister = CreateKey("anchor-register");
            RegtestKey exporter = CreateKey("exporter");
            var signer = new VdoSigner();
            DateTimeOffset createdAt = VdoTime.Parse("2026-12-08T00:00:00.000Z");
            var unsignedObject = new VdoObject(
                VdoConstants.ObjectFormat,
                new Guid("11111111-1111-4111-8111-111111111111"),
                issuer.Public,
                owner.Public,
                createdAt,
                JsonSerializer.SerializeToElement(new { synthetic = true, purpose = "regtest-batch-check" }),
                null,
                new RegisterReference("postgresql", sqlNetwork, "vdo-sql-register-v1"),
                VdoConstants.HashAlgorithm,
                Placeholder(issuer.Public));
            VdoObject objectValue = unsignedObject with { IssuerSignature = signer.SignObject(unsignedObject, issuer.PrivateKey) };
            var unsignedEvent = new VdoHistoryEvent(
                1,
                0,
                "issue",
                objectValue.ObjectId,
                Base64Url.Encode(HashBindings.ComputeObjectHash(objectValue)),
                null,
                issuer.Public,
                owner.Public,
                createdAt.AddSeconds(1),
                null,
                Base64Url.Encode(new byte[32]),
                [Placeholder(issuer.Public)]);
            VdoHistoryEvent withHash = unsignedEvent with { EventHash = Base64Url.Encode(HashBindings.ComputeEventHash(unsignedEvent)) };
            VdoHistoryEvent eventValue = withHash with { Signatures = [signer.SignEvent(withHash, issuer.PrivateKey)] };
            VdoReceipt sqlReceipt = SignReceipt(new VdoReceipt(
                "postgresql",
                sqlNetwork,
                "vdo-sql-register-v1",
                objectValue.ObjectId,
                eventValue.EventHash,
                0,
                "authoritative",
                FinalityStatus.Final,
                createdAt.AddSeconds(2),
                JsonSerializer.SerializeToElement(new { isolation = "serializable" }),
                Base64Url.Encode(new byte[32]),
                Placeholder(sqlRegister.Public)), sqlRegister, signer);
            var archive = new VdoTrustArchive(1,
            [
                Trusted(issuer.Public, VdoTrustRoles.Issuer, sqlNetwork),
                Trusted(owner.Public, VdoTrustRoles.Owner, sqlNetwork),
                Trusted(sqlRegister.Public, VdoTrustRoles.Register, sqlNetwork),
                Trusted(anchorRegister.Public, VdoTrustRoles.Register, "regtest"),
                Trusted(exporter.Public, VdoTrustRoles.Exporter, sqlNetwork),
            ]);
            return new RegtestProofContext
            {
                Issue = new RegtestIssue(objectValue, eventValue, sqlReceipt),
                Archive = archive,
                AnchorSignatures = new CryptoSignatures(anchorRegister),
                _exporter = exporter,
            };
        }

        internal byte[] CreateProof(VdoReceipt anchorReceipt)
        {
            VdoHead head = VdoHistory.Replay(Issue.Object, [Issue.Event]);
            var unsigned = new VdoProof(
                VdoConstants.ProofFormat,
                Guid.NewGuid(),
                VdoTime.Parse("2026-12-08T00:00:03.000Z"),
                Issue.Object,
                [Issue.Event],
                head,
                [Issue.SqlReceipt, anchorReceipt],
                _exporter.Public,
                Base64Url.Encode(new byte[32]),
                Placeholder(_exporter.Public));
            VdoProof withHash = unsigned with { ProofHash = Base64Url.Encode(HashBindings.ComputeProofHash(unsigned)) };
            VdoProof proof = withHash with { ProofSignature = _signer.SignProof(withHash, _exporter.PrivateKey) };
            VdoVerificationResult result = VdoProofCrypto.Verify(proof, Archive);
            Assert.True(result.IsValid, result.Message);
            return VdoJson.SerializeProof(proof, indented: true);
        }

        private static RegtestKey CreateKey(string label)
        {
            byte[] seed = SHA256.HashData(Encoding.ASCII.GetBytes("SYNTHETIC-REGTEST-ONLY:" + label));
            var privateParameters = new Ed25519PrivateKeyParameters(seed);
            byte[] publicKey = privateParameters.GeneratePublicKey().GetEncoded();
            KeyReference reference = VdoSignatureSuiteRegistry.Default.Get(VdoConstants.Ed25519).CreateKeyReference(publicKey);
            return new RegtestKey(seed, reference);
        }

        private static VdoTrustedKey Trusted(KeyReference key, string role, string network) => new(
            key.KeyId,
            key.Suite,
            key.PublicKey,
            role,
            network,
            VdoTime.Parse("2020-01-01T00:00:00.000Z"),
            VdoTime.Parse("2030-01-01T00:00:00.000Z"),
            null);

        private static VdoReceipt SignReceipt(VdoReceipt unsigned, RegtestKey key, VdoSigner signer)
        {
            VdoReceipt withHash = unsigned with { ReceiptHash = Base64Url.Encode(HashBindings.ComputeReceiptHash(unsigned)) };
            return withHash with { ReceiptSignature = signer.SignReceipt(withHash, key.Public, key.PrivateKey) };
        }

        private static Signature Placeholder(KeyReference key) => new(key.Suite, key.KeyId, Base64Url.Encode(new byte[64]));
    }

    private sealed record RegtestIssue(VdoObject Object, VdoHistoryEvent Event, VdoReceipt SqlReceipt);
}
