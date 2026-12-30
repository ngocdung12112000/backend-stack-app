using System.Collections.Concurrent;
using System.IO.Compression;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Search.Tests;

/// <summary>
/// An HTTP stub standing in for Elasticsearch: it records requests and answers what the test says. It checks what the adapter
/// sends and how it reads answers; the behaviour of Elasticsearch itself is covered by Search.IntegrationTests.
/// </summary>
internal sealed class FakeElasticsearch : IAsyncDisposable
{
    private readonly WebApplication _app;

    private FakeElasticsearch(WebApplication app) => _app = app;

    public Uri Url => new(_app.Urls.First());

    public ConcurrentQueue<(string Method, string PathAndQuery, string Body)> Requests { get; } = new();

    public Func<string, string, (int Status, string Body)> Answer { get; set; } = (_, _) => (200, "{}");

    public static async Task<FakeElasticsearch> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        var fake = new FakeElasticsearch(app);
        app.Run(async context =>
        {
            var request = context.Request;
            // Every write first asks whether a reindex is running. In these tests none is, and the question is not recorded.
            if (HttpMethods.IsGet(request.Method) && request.Path == "/_alias/products-rebuild")
            {
                context.Response.StatusCode = 404;
                context.Response.Headers["X-Elastic-Product"] = "Elasticsearch";
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync("{}");
                return;
            }

            // The client gzips request bodies by default.
            var stream = request.Headers.ContentEncoding.Contains("gzip")
                ? new GZipStream(request.Body, CompressionMode.Decompress)
                : request.Body;
            using var reader = new StreamReader(stream);
            var body = await reader.ReadToEndAsync();
            fake.Requests.Enqueue((request.Method, request.Path + request.QueryString.ToString(), body));
            var (status, answer) = fake.Answer(request.Method, request.Path);
            context.Response.StatusCode = status;
            context.Response.Headers["X-Elastic-Product"] = "Elasticsearch";
            context.Response.ContentType = "application/json";
            if (!HttpMethods.IsHead(request.Method)) await context.Response.WriteAsync(answer);
        });
        await app.StartAsync();
        return fake;
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();
}
