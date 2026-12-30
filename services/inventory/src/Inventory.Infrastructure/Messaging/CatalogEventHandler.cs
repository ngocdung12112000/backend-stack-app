using BuildingBlocks.Messaging;
using BuildingBlocks.Messaging.Consumers;
using Inventory.Application;
using MediatR;

namespace Inventory.Infrastructure.Messaging;

/// <summary><c>product-created</c> and <c>product-updated</c>: every SKU of the product gets a stock row.</summary>
public sealed class ProductSnapshotEventHandler(ISender sender) : IEventHandler
{
    public const string Topic = "catalog.product-events";
    public const string ProductCreated = "catalog.product-created.v1";
    public const string ProductUpdated = "catalog.product-updated.v1";

    public async Task HandleAsync(EventEnvelope envelope, CancellationToken ct)
    {
        var product = envelope.DataAs<CatalogProduct>();
        if (product.ProductId == Guid.Empty) throw new PoisonMessageException($"The data of {envelope.Type} has no productId.");
        await sender.Send(new EnsureSkusCommand(product), ct);
    }
}
