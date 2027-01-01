// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Net;
using System.Net.Sockets;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Vdo.Cli.Tests;

public sealed class NetworkIsolationTests
{
    [Fact]
    public void Cli_assembly_has_no_network_driver_or_register_adapter_references()
    {
        var assembly = typeof(VdoCliApplication).Assembly;
        Assert.DoesNotContain(assembly.GetReferencedAssemblies(), reference =>
            reference.Name is "System.Net.Http" or "System.Net.Sockets" or "Npgsql" or
                "Grpc.Net.Client" or "Grpc.Core" or "Grpc.Core.Api" or
                "Vdo.Register.PostgreSql" or "Vdo.Register.ScooterCoin" or "ScooterCoinSim");

        using var stream = File.OpenRead(assembly.Location);
        using var peReader = new PEReader(stream);
        var metadata = peReader.GetMetadataReader();
        foreach (var handle in metadata.TypeReferences)
        {
            var reference = metadata.GetTypeReference(handle);
            AssertNoNetwork(metadata.GetString(reference.Namespace), metadata.GetString(reference.Name));
        }

        foreach (var handle in metadata.MemberReferences)
        {
            var reference = metadata.GetMemberReference(handle);
            if (reference.Parent.Kind == HandleKind.TypeReference)
            {
                var parent = metadata.GetTypeReference((TypeReferenceHandle)reference.Parent);
                AssertNoNetwork(metadata.GetString(parent.Namespace), metadata.GetString(parent.Name));
            }
        }
    }

    [Fact]
    public async Task Real_child_process_verifies_without_register_process_or_monitored_socket_connection()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        var acceptTask = listener.AcceptTcpClientAsync();
        try
        {
            var result = await CliRunner.VerifyAsync(
                ExecutionMode.ChildProcess,
                TestPaths.Vector("active.vdo-proof.json"),
                environment: new Dictionary<string, string>
                {
                    ["VDO_REGISTER_ENDPOINT"] = $"http://{endpoint.Address}:{endpoint.Port}",
                });

            Assert.Equal(0, result.ExitCode);
            Assert.Equal("VALID_AS_EXPORTED", result.Json.GetProperty("result").GetString());
            await Task.Delay(100);
            Assert.False(acceptTask.IsCompleted, "The CLI connected to the monitored local socket.");
        }
        finally
        {
            listener.Stop();
            try
            {
                await acceptTask;
            }
            catch (Exception exception) when (exception is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                // Stopping the listener is the expected completion when no connection was made.
            }
        }
    }

    [Fact]
    public async Task Fabric_child_process_verifies_without_any_socket_connection()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        var acceptTask = listener.AcceptTcpClientAsync();
        try
        {
            var result = await CliRunner.VerifyAsync(
                ExecutionMode.ChildProcess,
                TestPaths.FabricVector("fabric.vdo-proof.json"),
                TestPaths.FabricVector("trust-archive.json"),
                mspPath: TestPaths.FabricVector("msp-archive.json"),
                environment: new Dictionary<string, string>
                {
                    ["VDO_FABRIC_ENDPOINT"] = $"http://{endpoint.Address}:{endpoint.Port}",
                });

            Assert.Equal(0, result.ExitCode);
            Assert.Equal("VALID_AS_EXPORTED", result.Json.GetProperty("result").GetString());
            await Task.Delay(100);
            Assert.False(acceptTask.IsCompleted, "The Fabric CLI profile connected to the monitored local socket.");
        }
        finally
        {
            listener.Stop();
            try
            {
                await acceptTask;
            }
            catch (Exception exception) when (exception is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                // Stopping the listener is the expected completion when no connection was made.
            }
        }
    }

    private static void AssertNoNetwork(string namespaceName, string typeName)
    {
        Assert.False(
            namespaceName.StartsWith("System.Net.Http", StringComparison.Ordinal) ||
            namespaceName.StartsWith("System.Net.Sockets", StringComparison.Ordinal) ||
            namespaceName.StartsWith("Npgsql", StringComparison.Ordinal) ||
            namespaceName.StartsWith("Grpc.Net", StringComparison.Ordinal) ||
            namespaceName.StartsWith("Grpc.Core", StringComparison.Ordinal) ||
            namespaceName.StartsWith("Vdo.Register.PostgreSql", StringComparison.Ordinal) ||
            namespaceName.StartsWith("Vdo.Register.ScooterCoin", StringComparison.Ordinal) ||
            namespaceName.StartsWith("ScooterCoinSim", StringComparison.Ordinal),
            $"Vdo.Cli must not reference {namespaceName}.{typeName}.");
    }
}
