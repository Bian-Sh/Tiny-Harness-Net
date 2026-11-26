using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace TinyHarness.WeChat.Tests;

internal sealed class LoopbackWechatServer : IAsyncDisposable
{
    private readonly HttpListener listener = new();
    private readonly ConcurrentBag<Task> requests = [];
    private readonly ConcurrentQueue<Exception> errors = [];
    private readonly Task accept;
    private readonly Func<HttpListenerContext, Task> handle;
    private int stopping;

    internal LoopbackWechatServer(Func<HttpListenerContext, Task> handle)
    {
        this.handle = handle;
        using var port = new TcpListener(IPAddress.Loopback, 0);
        port.Start();
        BaseUri = new($"http://127.0.0.1:{((IPEndPoint)port.LocalEndpoint).Port}/");
        port.Stop();
        listener.Prefixes.Add(BaseUri.AbsoluteUri);
        listener.Start();
        accept = AcceptAsync();
    }

    internal Uri BaseUri { get; }

    internal WechatILinkClient CreateClient(HttpClient http) => new(http, BaseUri, BaseUri);

    private async Task AcceptAsync()
    {
        while (listener.IsListening)
        {
            HttpListenerContext context;
            try { context = await listener.GetContextAsync(); }
            catch (Exception error) when (Volatile.Read(ref stopping) == 1 && error is ObjectDisposedException or HttpListenerException)
            { break; }
            requests.Add(HandleAsync(context));
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        try { await handle(context); }
        catch (Exception error)
        {
            errors.Enqueue(error);
            context.Response.Abort();
        }
        finally { context.Response.Close(); }
    }

    internal static async Task<JsonObject> BodyAsync(HttpListenerContext context) =>
        (await JsonNode.ParseAsync(context.Request.InputStream))!.AsObject();

    internal static Task JsonAsync(HttpListenerContext context, string json) =>
        BytesAsync(context, Encoding.UTF8.GetBytes(json), "application/json");

    internal static Task BytesAsync(HttpListenerContext context, byte[] bytes, string type = "application/octet-stream")
    {
        context.Response.ContentType = type;
        context.Response.ContentLength64 = bytes.Length;
        return context.Response.OutputStream.WriteAsync(bytes).AsTask();
    }

    public async ValueTask DisposeAsync()
    {
        // Windows 会先完成挂起的 I/O，再更新 IsListening；先标记确实是本例发起的关闭。
        Volatile.Write(ref stopping, 1);
        listener.Stop();
        await accept;
        await Task.WhenAll(requests);
        listener.Close();
        Assert.Empty(errors);
    }
}

internal sealed class ScriptedHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);

    internal static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };
}
