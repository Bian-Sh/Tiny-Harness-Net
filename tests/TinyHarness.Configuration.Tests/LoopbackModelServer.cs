using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace TinyHarness.Configuration.Tests;

internal sealed class LoopbackModelServer(WebApplication app, ConcurrentQueue<LoopbackModelServer.Request> requests) : IAsyncDisposable
{
    internal record Request(string Path, string Authorization, string Body, string ApiKey, string AnthropicVersion);
    public IReadOnlyList<Request> Requests => requests.ToArray();
    public string At(string path) => app.Urls.Single().TrimEnd('/') + path;

    public static async Task<LoopbackModelServer> StartAsync(Func<HttpContext, Task>? chat = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        var requests = new ConcurrentQueue<Request>();
        app.Run(async context =>
        {
            var path = context.Request.Path.Value ?? "";
            var key = context.Request.Headers.Authorization.ToString();
            using var reader = new StreamReader(context.Request.Body);
            var body = await reader.ReadToEndAsync(context.RequestAborted);
            requests.Enqueue(new(path, key, body, context.Request.Headers["x-api-key"].ToString(), context.Request.Headers["anthropic-version"].ToString()));
            if (path.StartsWith("/bad", StringComparison.Ordinal))
            {
                context.Response.StatusCode = 401;
                await context.Response.WriteAsJsonAsync(new { error = new { message = key } });
            }
            else if (path.EndsWith("/models", StringComparison.Ordinal))
            {
                await context.Response.WriteAsJsonAsync(new { data = new[] { new { id = "model" }, new { id = "alternative" }, new { id = "model" } } });
            }
            else if (chat is not null)
            {
                await chat(context);
            }
            else
            {
                await context.Response.WriteAsJsonAsync(new { choices = new[] { new { index = 0, message = new { role = "assistant", content = "OK" }, finish_reason = "stop" } } });
            }
        });
        await app.StartAsync();
        return new(app, requests);
    }

    public static Task Frame(HttpContext context, string data) => context.Response.WriteAsync("data: " + data + "\n\n", context.RequestAborted);

    public ValueTask DisposeAsync() => app.DisposeAsync();
}
