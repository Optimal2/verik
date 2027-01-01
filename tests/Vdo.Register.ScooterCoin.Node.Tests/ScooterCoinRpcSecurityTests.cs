// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Net;
using System.Text;

namespace Vdo.Register.ScooterCoin.Node.Tests;

public sealed class ScooterCoinRpcSecurityTests
{
    [Fact]
    public async Task Response_larger_than_one_mib_is_rejected_before_json_parsing()
    {
        using var handler = new StaticRpcHandler(_ => Response(
            new string(' ', 1_048_576) + "{\"result\":1,\"error\":null,\"id\":1}"));
        using var httpClient = new HttpClient(handler);
        JsonRpcClient client = CreateClient(httpClient);

        await Assert.ThrowsAsync<RpcTransportException>(() =>
            client.Invoke("getblockcount", [], idempotentRead: false, wallet: false, CancellationToken.None));
    }

    [Fact]
    public async Task Response_with_another_request_id_is_rejected()
    {
        using var handler = new StaticRpcHandler(_ => Response("{\"result\":1,\"error\":null,\"id\":2}"));
        using var httpClient = new HttpClient(handler);
        JsonRpcClient client = CreateClient(httpClient);

        await Assert.ThrowsAsync<RpcTransportException>(() =>
            client.Invoke("getblockcount", [], idempotentRead: false, wallet: false, CancellationToken.None));
    }

    [Fact]
    public async Task Redirected_response_is_rejected_even_when_the_final_body_is_valid()
    {
        using var handler = new StaticRpcHandler(_ =>
        {
            HttpResponseMessage response = Response("{\"result\":1,\"error\":null,\"id\":1}");
            response.RequestMessage = new HttpRequestMessage(HttpMethod.Get, "http://127.0.0.1:18444/");
            return response;
        });
        using var httpClient = new HttpClient(handler);
        JsonRpcClient client = CreateClient(httpClient);

        await Assert.ThrowsAsync<RpcTransportException>(() =>
            client.Invoke("getblockcount", [], idempotentRead: false, wallet: false, CancellationToken.None));
    }

    private static JsonRpcClient CreateClient(HttpClient httpClient)
    {
        ScooterCoinRpcOptions options = FakeNodeEnvironment.RpcOptions(new FakeScooterCoinNode());
        return new JsonRpcClient(httpClient, options, options.EffectiveNodes()[0]);
    }

    private static HttpResponseMessage Response(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    private sealed class StaticRpcHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
