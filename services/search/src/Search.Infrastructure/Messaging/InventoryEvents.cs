using BuildingBlocks.Messaging;
using BuildingBlocks.Messaging.Consumers;
using MediatR;
using Search.Application.Products;

namespace Search.Infrastructure.Messaging;

public static class InventoryEvents
{
    public const string Topic = "inventory.stock-events";
    public const string StockChanged = "inventory.stock-changed.v1";
}

/// <summary>Only a signal: the current stock is asked from inventory, so duplicates and reordering do no harm.</summary>
public sealed class StockChangedEventHandler(ISender sender) : IEventHandler
{
    public Task HandleAsync(EventEnvelope envelope, CancellationToken ct) =>
        sender.SendEventAsync(envelope, new RefreshStockCommand(envelope.DataAs<StockChangedData>().ProductId), ct);

    private sealed record StockChangedData(Guid ProductId);
}
