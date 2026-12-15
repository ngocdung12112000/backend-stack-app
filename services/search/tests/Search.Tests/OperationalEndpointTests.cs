using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Search.Tests;

public class OperationalEndpointTests
{
    private static WebApplicationFactory<Program> App(string elasticsearchUrl) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("Elasticsearch:Url", elasticsearchUrl)
            .UseSetting("Elasticsearch:BootstrapRetrySeconds", "1")
            .UseSetting("Kafka:BootstrapServers", ""));

    [Fact]
    public async Task ElasticsearchDown_StartsAndStaysAlive_ButIsNotReady()
    {
        await using var app = App("http://127.0.0.1:1");
        using var client = app.CreateClient();

        (await client.GetAsync("/health/live")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/health/ready")).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await client.GetAsync("/metrics")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task BecomesReady_OnceElasticsearchAnswers()
    {
        await using var es = await FakeElasticsearch.StartAsync();
        var up = false;
        es.Answer = (_, _) => (Volatile.Read(ref up) ? 200 : 503, "{}");
        await using var app = App(es.Url.ToString());
        using var client = app.CreateClient();

        (await client.GetAsync("/health/ready")).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        Volatile.Write(ref up, true);

        var status = HttpStatusCode.ServiceUnavailable;
        for (var attempt = 0; attempt < 100 && status != HttpStatusCode.OK; attempt++)
        {
            await Task.Delay(100);
            status = (await client.GetAsync("/health/ready")).StatusCode;
        }

        status.Should().Be(HttpStatusCode.OK);
    }
}
