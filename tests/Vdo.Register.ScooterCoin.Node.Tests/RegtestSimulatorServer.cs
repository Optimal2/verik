// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Net;

namespace Vdo.Register.ScooterCoin.Node.Tests;

/// <summary>Hosts the deterministic fake over loopback HTTP so the opt-in test uses its normal HTTP path.</summary>
internal sealed class RegtestSimulatorServer : IAsyncDisposable
{
    private readonly HttpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _serveTask;

    internal RegtestSimulatorServer(Uri url, string chainName = "regtest")
    {
        if (!url.IsLoopback || url.Scheme != Uri.UriSchemeHttp)
        {
            throw new ArgumentException("The simulator RPC endpoint must be an HTTP loopback URL.", nameof(url));
        }

        Fake = new FakeScooterCoinNode(produceBlockOnSend: false) { ChainName = chainName, UseWireTransactions = true };
        _listener = new HttpListener();
        var prefix = new UriBuilder(url) { Query = string.Empty, Fragment = string.Empty };
        if (!prefix.Path.EndsWith('/'))
        {
            prefix.Path += "/";
        }

        _listener.Prefixes.Add(prefix.Uri.AbsoluteUri);
        _listener.Start();
        _serveTask = Serve();
    }

    internal FakeScooterCoinNode Fake { get; }

    private async Task Serve()
    {
        while (!_stop.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync().WaitAsync(_stop.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (HttpListenerException) when (_stop.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException) when (_stop.IsCancellationRequested)
            {
                break;
            }

            try
            {
                if (context.Request.HttpMethod != "POST")
                {
                    context.Response.StatusCode = 405;
                    context.Response.Close();
                    continue;
                }

                using var body = new MemoryStream();
                await context.Request.InputStream.CopyToAsync(body, _stop.Token);
                using var request = new HttpRequestMessage(HttpMethod.Post, context.Request.Url);
                request.Content = new ByteArrayContent(body.ToArray());
                using HttpResponseMessage response = await Fake.HandleRequest(request, _stop.Token);
                context.Response.StatusCode = (int)response.StatusCode;
                context.Response.ContentType = "application/json";
                byte[] responseBody = await response.Content.ReadAsByteArrayAsync(_stop.Token);
                context.Response.ContentLength64 = responseBody.Length;
                await context.Response.OutputStream.WriteAsync(responseBody, _stop.Token);
                context.Response.Close();
            }
            catch (Exception) when (_stop.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                try
                {
                    context.Response.StatusCode = 500;
                    context.Response.Close();
                }
                catch
                {
                    // The test will fail through its bounded RPC timeout if a synthetic client disconnects.
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        _listener.Close();
        try
        {
            await _serveTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
            throw new InvalidOperationException("The simulator RPC server did not stop within five seconds.");
        }
        finally
        {
            _stop.Dispose();
        }
    }
}
