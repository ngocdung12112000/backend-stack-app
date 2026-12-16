using BuildingBlocks.Messaging;
using Elastic.Clients.Elasticsearch;
using Elastic.Transport;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Search.Application.Products;
using Search.Domain;
using Search.Infrastructure.Indexing;

namespace Search.Tests;

public sealed class ElasticsearchAdapterTests : IAsyncLifetime
{
    private const string Written = """{"_index":"products-v1","_id":"1","_version":5,"result":"created"}""";
    private const string Conflict = """{"error":{"type":"version_conflict_engine_exception","reason":"conflict"},"status":409}""";

    private FakeElasticsearch _es = null!;
    private ProductIndexInitializer _initializer = null!;
    private IndexReadiness _readiness = null!;
    private ElasticsearchProductIndex _index = null!;

    // Same HTTP handler as the service: without it no request gets through on Linux (see ElasticsearchHttpHandler).
    private ElasticsearchClient Client() => new(new ElasticsearchClientSettings(
        new SingleNodePool(_es.Url), new HttpRequestInvoker(ElasticsearchHttpHandler.UseDefaultConnect)));

    public async Task InitializeAsync()
    {
        _es = await FakeElasticsearch.StartAsync();
        var client = Client();
        _initializer = new ProductIndexInitializer(
            client, Options.Create(new ElasticsearchOptions()), NullLogger<ProductIndexInitializer>.Instance);
        _readiness = new IndexReadiness();
        _readiness.MarkReady();
        _index = new ElasticsearchProductIndex(client, _initializer, _readiness, NullLogger<ElasticsearchProductIndex>.Instance);
    }

    public async Task DisposeAsync() => await _es.DisposeAsync();

    private static ProductDocument Document => ProductDocument.From(Samples.Snapshot());

    private Task<IndexWriteResult> Upsert() => _index.UpsertAsync(Document, 5, CancellationToken.None);

    private Task<IndexWriteResult> Delete() => _index.DeleteAsync(Samples.ProductId, 5, CancellationToken.None);

    [Fact]
    public async Task F04_AC7_Upsert_UsesExternalVersioning_AndRequiresTheAlias()
    {
        _es.Answer = (_, _) => (201, Written);

        (await Upsert()).Should().Be(IndexWriteResult.Applied);

        var request = _es.Requests.Should().ContainSingle().Subject;
        request.PathAndQuery.Should().StartWith($"/products/_doc/{Samples.ProductId}?")
            .And.Contain("version=5").And.Contain("version_type=external").And.Contain("require_alias=true");
    }

    [Fact]
    public async Task F04_AC7_VersionConflict_IsStale()
    {
        _es.Answer = (method, _) => method == "HEAD" ? (200, "") : (409, Conflict);

        (await Upsert()).Should().Be(IndexWriteResult.Stale);
        (await Delete()).Should().Be(IndexWriteResult.Stale);
    }

    [Fact]
    public async Task Delete_OfAMissingDocument_Succeeds_AndSendsTheVersion()
    {
        _es.Answer = (method, _) => method == "HEAD"
            ? (200, "")
            : (404, """{"_index":"products-v1","_id":"1","_version":5,"result":"not_found"}""");

        (await Delete()).Should().Be(IndexWriteResult.Applied);

        _es.Requests.Last().PathAndQuery.Should().Contain("version=5").And.Contain("version_type=external");
    }

    [Fact]
    public async Task Delete_WithoutTheAlias_FailsBeforeElasticsearchCouldCreateAnIndex()
    {
        _es.Answer = (_, _) => (404, "{}");

        await FluentActions.Awaiting(Delete).Should().ThrowAsync<InvalidOperationException>();

        _es.Requests.Should().NotContain(r => r.Method == "DELETE");
    }

    [Theory]
    [InlineData(400, typeof(PoisonMessageException))]
    [InlineData(404, typeof(InvalidOperationException))]
    [InlineData(503, typeof(InvalidOperationException))]
    public async Task RejectedWrite_IsPoisonOnlyWhenItCanNeverSucceed(int status, Type expected)
    {
        _es.Answer = (_, _) => (status, $$"""{"error":{"type":"some_exception","reason":"r"},"status":{{status}}}""");

        var thrown = await Assert.ThrowsAnyAsync<Exception>(Upsert);

        thrown.Should().BeOfType(expected);
    }

    [Fact]
    public async Task Writes_WaitUntilTheIndexIsSetUp()
    {
        var index = new ElasticsearchProductIndex(
            Client(), _initializer, new IndexReadiness(),
            NullLogger<ElasticsearchProductIndex>.Instance);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await FluentActions.Awaiting(() => index.UpsertAsync(Document, 1, cancel.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        _es.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Bootstrap_CreatesTheVersionedIndexWithTheAlias()
    {
        _es.Answer = (method, _) => method == "HEAD" ? (404, "") : (200, """{"acknowledged":true}""");

        await _initializer.EnsureAsync(CancellationToken.None);

        var create = _es.Requests.Single(r => r.Method == "PUT");
        create.PathAndQuery.Should().Be("/products-v1");
        create.Body.Should().Contain("\"aliases\"").And.Contain("edge_ngram_2_20").And.Contain("\"1440m\"");
    }

    [Fact]
    public async Task Bootstrap_WhenTheAliasExists_ChangesNothing()
    {
        _es.Answer = (_, _) => (200, "");

        await _initializer.EnsureAsync(CancellationToken.None);

        _es.Requests.Should().OnlyContain(r => r.Method == "HEAD");
    }

    [Fact]
    public async Task Bootstrap_IndexWithoutAlias_AddsTheAlias()
    {
        _es.Answer = (method, path) => (method, path) switch
        {
            ("HEAD", _) => (404, ""),
            ("PUT", "/products-v1") => (400, """{"error":{"type":"resource_already_exists_exception"},"status":400}"""),
            _ => (200, """{"acknowledged":true}"""),
        };

        await _initializer.EnsureAsync(CancellationToken.None);

        _es.Requests.Last().PathAndQuery.Should().Be("/products-v1/_alias/products");
    }

    [Fact]
    public async Task Bootstrap_WhenCreationFails_Throws()
    {
        _es.Answer = (method, _) => method == "HEAD" ? (404, "") : (400, """{"error":{"type":"invalid_alias_name_exception"}}""");

        await FluentActions.Awaiting(() => _initializer.EnsureAsync(CancellationToken.None))
            .Should().ThrowAsync<InvalidOperationException>();
    }
}
