using BuildingBlocks.Messaging;
using BuildingBlocks.Messaging.Consumers;
using FluentValidation;
using MediatR;
using Search.Application.Products;
using Search.Domain;

namespace Search.Infrastructure.Messaging;

/// <summary>The catalog events search consumes. <c>product-price-changed</c> is not one: the snapshot sent with it has the new price.</summary>
public static class CatalogEvents
{
    public const string Topic = "catalog.product-events";
    public const string ProductCreated = "catalog.product-created.v1";
    public const string ProductUpdated = "catalog.product-updated.v1";
    public const string ProductDeleted = "catalog.product-deleted.v1";
}

/// <summary><c>product-created</c> and <c>product-updated</c>: both carry the full snapshot.</summary>
public sealed class ProductSnapshotEventHandler(ISender sender) : IEventHandler
{
    public Task HandleAsync(EventEnvelope envelope, CancellationToken ct) =>
        sender.SendEventAsync(envelope, new ProjectProductCommand(envelope.DataAs<ProductSnapshot>()), ct);
}

public sealed class ProductDeletedEventHandler(ISender sender) : IEventHandler
{
    public Task HandleAsync(EventEnvelope envelope, CancellationToken ct)
    {
        var data = envelope.DataAs<ProductDeletedData>();
        return sender.SendEventAsync(envelope, new RemoveProductCommand(data.ProductId, data.Version), ct);
    }

    private sealed record ProductDeletedData(Guid ProductId, long Version);
}

internal static class SenderExtensions
{
    /// <summary>Data that fails validation can never succeed: it goes to the DLQ without retries.</summary>
    public static async Task SendEventAsync<TResponse>(
        this ISender sender, EventEnvelope envelope, IRequest<TResponse> command, CancellationToken ct)
    {
        try
        {
            await sender.Send(command, ct);
        }
        catch (ValidationException ex)
        {
            throw new PoisonMessageException($"The data of {envelope.Type} is invalid.", ex);
        }
    }
}
