using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Search.Application.Reindex;

namespace Search.Tests;

public class ReindexEndpointTests
{
    private const string Url = "/api/v1/admin/search/reindex";
    private static readonly RSA Key = RSA.Create(2048);

    private sealed class StubJobs : IReindexJobs
    {
        public Guid JobId { get; } = Guid.NewGuid();
        public bool Running { get; set; }

        public Task<ReindexStart> TryStartAsync(CancellationToken ct) => Task.FromResult(new ReindexStart(JobId, Started: !Running));

        public Task<ReindexJob?> GetAsync(Guid id, CancellationToken ct) => Task.FromResult<ReindexJob?>(id == JobId
            ? new ReindexJob(id, ReindexStatus.Running, 63, 101, null, DateTime.UtcNow, null)
            : null);
    }

    private readonly StubJobs _jobs = new();

    private WebApplicationFactory<Program> App() => new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
        .UseSetting("Elasticsearch:Url", "http://127.0.0.1:1")
        .UseSetting("Kafka:BootstrapServers", "")
        .ConfigureTestServices(s =>
        {
            s.Replace(ServiceDescriptor.Singleton<IReindexJobs>(_jobs));
            s.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, o =>
            {
                o.TokenValidationParameters.IssuerSigningKeyResolver = null;
                o.TokenValidationParameters.IssuerSigningKey = new RsaSecurityKey(Key);
            });
        }));

    private static HttpClient Client(WebApplicationFactory<Program> app, string? permission)
    {
        var client = app.CreateClient();
        if (permission is null) return client;
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = "stackshop-identity",
            Audience = "stackshop-api",
            Expires = DateTime.UtcNow.AddMinutes(5),
            Claims = new Dictionary<string, object> { ["sub"] = "u1", ["perm"] = permission },
            SigningCredentials = new SigningCredentials(new RsaSecurityKey(Key), SecurityAlgorithms.RsaSha256),
        });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [Theory]
    [InlineData(null, HttpStatusCode.Unauthorized)]
    [InlineData("catalog:read", HttpStatusCode.Forbidden)]
    public async Task Start_NeedsCatalogWrite(string? permission, HttpStatusCode expected)
    {
        await using var app = App();

        (await Client(app, permission).PostAsync(Url, null)).StatusCode.Should().Be(expected);
    }

    [Fact]
    public async Task Start_Answers202WithTheJobId()
    {
        await using var app = App();

        var response = await Client(app, "catalog:write").PostAsync(Url, null);

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        response.Headers.Location!.ToString().Should().Be($"{Url}/{_jobs.JobId}");
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("jobId").GetGuid().Should().Be(_jobs.JobId);
    }

    [Fact]
    public async Task Start_WhileOneIsRunning_Is409()
    {
        await using var app = App();
        _jobs.Running = true;

        var response = await Client(app, "catalog:write").PostAsync(Url, null);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString().Should().Be("SEARCH_REINDEX_RUNNING");
    }

    [Fact]
    public async Task Progress_ReportsCopiedAndTotal()
    {
        await using var app = App();

        var job = await Client(app, "catalog:write").GetFromJsonAsync<JsonElement>($"{Url}/{_jobs.JobId}");

        job.GetProperty("status").GetString().Should().Be("running");
        job.GetProperty("indexed").GetInt64().Should().Be(63);
        job.GetProperty("total").GetInt64().Should().Be(101);
    }

    [Fact]
    public async Task Progress_UnknownJob_Is404()
    {
        await using var app = App();

        var response = await Client(app, "catalog:write").GetAsync($"{Url}/{Guid.NewGuid()}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString().Should().Be("SEARCH_REINDEX_NOT_FOUND");
    }
}
