using System.Text.Json;
using Catalog.Application.Abstractions;
using MediatR;
using Microsoft.Extensions.Options;

namespace Catalog.Application.Events;

/// <summary>One page of published product snapshots. <c>Next</c> is null on the last page; <c>Total</c> is only filled on the first.</summary>
public sealed record SnapshotPage(IReadOnlyList<JsonElement> Items, Guid? Next, long? Total);

public sealed record ExportSnapshotsQuery(Guid? After, int Limit) : IRequest<SnapshotPage>;

public sealed class ExportSnapshotsHandler(IProductRepository products, IOptions<CatalogOptions> options)
    : IRequestHandler<ExportSnapshotsQuery, SnapshotPage>
{
    public async Task<SnapshotPage> Handle(ExportSnapshotsQuery query, CancellationToken ct)
    {
        var limit = Math.Clamp(query.Limit, 1, 500);
        long? total = query.After is null ? await products.CountPublishedAsync(ct) : null;
        // One extra row tells whether another page follows.
        var rows = await products.ListPublishedAfterAsync(query.After, limit + 1, ct);
        var page = rows.Take(limit).ToList();
        return new SnapshotPage(
            page.Select(p => ProductEvents.SnapshotJson(p, options.Value.Currency)).ToList(),
            rows.Count > limit ? page[^1].Id : null, total);
    }
}
