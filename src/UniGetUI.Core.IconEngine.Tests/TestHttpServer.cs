using System.Net;
using System.Net.Sockets;

namespace UniGetUI.Core.IconEngine.Tests;

internal readonly record struct TestHttpResponse(int StatusCode, byte[] Body, string ContentType);

internal sealed class TestHttpServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly Func<HttpListenerRequest, TestHttpResponse> _handler;
    private readonly Task _backgroundTask;

    public TestHttpServer(Func<HttpListenerRequest, TestHttpResponse> handler)
    {
        _handler = handler;

        for (int attempt = 1; ; attempt++)
        {
            int port = GetAvailablePort();
            BaseUri = new Uri($"http://127.0.0.1:{port}/");

            try
            {
                _listener.Prefixes.Clear();
                _listener.Prefixes.Add(BaseUri.AbsoluteUri);
                _listener.Start();
                break;
            }
            catch (HttpListenerException) when (attempt < 5)
            {
            }
        }

        _backgroundTask = Task.Run(ListenAsync);
    }

    public Uri BaseUri { get; }

    public Uri GetUri(string relativePath) => new(BaseUri, relativePath);

    public void Dispose()
    {
        if (_listener.IsListening)
        {
            _listener.Stop();
        }

        _listener.Close();
        _backgroundTask.GetAwaiter().GetResult();
    }

    private async Task ListenAsync()
    {
        while (true)
        {
            try
            {
                HttpListenerContext context = await _listener.GetContextAsync();
                await RespondAsync(context);
            }
            catch (HttpListenerException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (InvalidOperationException)
            {
                break;
            }
        }
    }

    private async Task RespondAsync(HttpListenerContext context)
    {
        try
        {
            TestHttpResponse response = _handler(context.Request);
            context.Response.StatusCode = response.StatusCode;
            context.Response.ContentType = response.ContentType;
            context.Response.ContentLength64 = response.Body.Length;
            if (!string.Equals(context.Request.HttpMethod, "HEAD", StringComparison.OrdinalIgnoreCase))
            {
                await context.Response.OutputStream.WriteAsync(response.Body);
            }

            context.Response.Close();
        }
        catch (HttpListenerException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static int GetAvailablePort()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
