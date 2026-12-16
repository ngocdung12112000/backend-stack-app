using System.Text.Json;
using BuildingBlocks.Messaging;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Search.Application;
using Search.Application.Products;
using Search.Domain;
using Search.Infrastructure.Messaging;

namespace Search.Tests;

public class ProductEventHandlerTests
{
    private readonly IProductIndex _index = Substitute.For<IProductIndex>();
    private readonly ISender _sender;

    public ProductEventHandlerTests()
    {
        var services = new ServiceCollection().AddLogging().AddSearchApplication().AddSingleton(_index);
        _sender = services.BuildServiceProvider().GetRequiredService<ISender>();
    }

    private Task Snapshot(object data) => new ProductSnapshotEventHandler(_sender)
        .HandleAsync(Samples.Envelope(CatalogEvents.ProductUpdated, data), CancellationToken.None);

    private Task Deleted(object data) => new ProductDeletedEventHandler(_sender)
        .HandleAsync(Samples.Envelope(CatalogEvents.ProductDeleted, data), CancellationToken.None);

    [Fact]
    public async Task Published_Upserts_WithTheProductVersion()
    {
        await Snapshot(Samples.Snapshot("published", 7));

        await _index.Received(1).UpsertAsync(
            Arg.Is<ProductDocument>(d => d.Id == Samples.ProductId.ToString() && d.MinPrice == 12.50m), 7, Arg.Any<CancellationToken>());
        await _index.DidNotReceiveWithAnyArgs().DeleteAsync(default, default, default);
    }

    [Theory]
    [InlineData("draft")]
    [InlineData("archived")]
    public async Task F04_AC4_NotPublished_DeletesFromTheIndex(string status)
    {
        await Snapshot(Samples.Snapshot(status, 8));

        await _index.Received(1).DeleteAsync(Samples.ProductId, 8, Arg.Any<CancellationToken>());
        await _index.DidNotReceiveWithAnyArgs().UpsertAsync(default!, default, default);
    }

    [Fact]
    public async Task F04_AC4_ProductDeleted_DeletesFromTheIndex()
    {
        await Deleted(new { productId = Samples.ProductId, version = 9 });

        await _index.Received(1).DeleteAsync(Samples.ProductId, 9, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task F04_AC7_StaleWrite_IsNotAnError()
    {
        _index.UpsertAsync(default!, default, default).ReturnsForAnyArgs(IndexWriteResult.Stale);

        await FluentActions.Awaiting(() => Snapshot(Samples.Snapshot(version: 1))).Should().NotThrowAsync();
    }

    [Theory]
    [InlineData("""{"slug":"x","name":"X","status":"published","version":1}""")]
    [InlineData("""{"productId":"0193f1c2-0000-7000-8000-000000000001","slug":"x","name":"X","status":"published"}""")]
    [InlineData("""{"productId":"0193f1c2-0000-7000-8000-000000000001","slug":"x","name":"X","status":"hidden","version":1}""")]
    [InlineData("""{"productId":"0193f1c2-0000-7000-8000-000000000001","name":"X","status":"published","version":1}""")]
    [InlineData("""{"productId":"not-a-uuid","slug":"x","name":"X","status":"published","version":1}""")]
    public async Task InvalidSnapshot_IsPoison(string data)
    {
        await FluentActions.Awaiting(() => Snapshot(JsonDocument.Parse(data).RootElement))
            .Should().ThrowAsync<PoisonMessageException>();
        _index.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task DeleteWithoutVersion_IsPoison() =>
        await FluentActions.Awaiting(() => Deleted(new { productId = Samples.ProductId }))
            .Should().ThrowAsync<PoisonMessageException>();

    [Fact]
    public async Task Inbox_RunsEveryDelivery_BecauseWritesAreVersionGuarded()
    {
        var inbox = new VersionedWriteInbox();
        var runs = 0;
        var id = Guid.NewGuid();

        for (var i = 0; i < 2; i++)
            (await inbox.ExecuteOnceAsync(id, "search", _ => { runs++; return Task.CompletedTask; }, CancellationToken.None))
                .Should().BeTrue();

        runs.Should().Be(2);
    }

    /// <summary>Every field search reads must be part of the published contract.</summary>
    [Fact]
    public void SnapshotFields_ExistInTheEventContract()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "StackShop.Backend.sln"))) dir = dir.Parent;
        using var schema = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(dir!.FullName, "contracts", "events", "catalog.product-updated.v1.schema.json")));
        var contract = schema.RootElement.GetProperty("properties").GetProperty("data").GetProperty("properties")
            .EnumerateObject().Select(p => p.Name).ToList();

        var read = typeof(ProductSnapshot).GetProperties().Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name));

        read.Should().BeSubsetOf(contract);
    }
}
