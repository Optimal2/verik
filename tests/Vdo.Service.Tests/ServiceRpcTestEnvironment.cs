// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using Vdo.Register.ScooterCoin.Node.Tests;

namespace Vdo.Service.Tests;

internal static class ServiceRpcTestEnvironment
{
    internal static ServiceRpcFixtureSettings Settings(params FakeScooterCoinNode[] nodes) => new(
        nodes.Select((node, index) => new ServiceRpcNodeSettings(
            new Uri($"http://127.0.0.1:{18443 + index}"),
            "synthetic-rpc-user",
            "synthetic-rpc-password",
            "synthetic-service-rpc-credentials",
            "synthetic-wallet",
            "node-" + (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture))).ToArray(),
        nodes[0].GenesisHash);

    internal static HttpMessageHandler Handler(params FakeScooterCoinNode[] nodes) =>
        new FakeScooterCoinNodeRouter(nodes);
}
