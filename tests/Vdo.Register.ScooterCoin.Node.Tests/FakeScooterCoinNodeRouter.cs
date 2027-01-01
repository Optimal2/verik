// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

namespace Vdo.Register.ScooterCoin.Node.Tests;

internal sealed class FakeScooterCoinNodeRouter : HttpMessageHandler
{
    private readonly Dictionary<int, FakeScooterCoinNode> _nodesByPort;

    internal FakeScooterCoinNodeRouter(params FakeScooterCoinNode[] nodes)
    {
        _nodesByPort = nodes.Select((node, index) => (node, port: 18443 + index))
            .ToDictionary(item => item.port, item => item.node);
    }

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken) =>
        _nodesByPort[request.RequestUri!.Port].HandleRequest(request, cancellationToken);
}
