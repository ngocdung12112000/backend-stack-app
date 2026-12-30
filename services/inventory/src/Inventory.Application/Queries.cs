using BuildingBlocks.Common;
using FluentValidation;
using Inventory.Domain;
using MediatR;

namespace Inventory.Application;

public sealed record AvailabilityQuery(IReadOnlyList<string> Skus) : IRequest<IReadOnlyList<Availability>>;

/// <summary>Exact numbers, for other services (gRPC CheckStock). Never cached.</summary>
public sealed record CheckStockQuery(IReadOnlyList<string> Skus) : IRequest<IReadOnlyDictionary<string, int>>;

public sealed record ListStockQuery(string? Search, bool LowOnly, int Page, int PageSize) : IRequest<PagedResult<StockRow>>;

public sealed record StockDetail(IReadOnlyList<StockRow> Warehouses, IReadOnlyList<MovementRow> Movements);

public sealed record StockDetailQuery(string Sku) : IRequest<StockDetail>;

public sealed record MovementRow(
    Guid Id, string Sku, string WarehouseId, int Delta, int OnHandAfter, AdjustReason Reason, string? Note, Guid ActorId,
    string ActorName, DateTime OccurredAt)
{
    public static MovementRow From(StockMovement m) => new(
        m.Id, m.Sku, m.WarehouseCode, m.Delta, m.OnHandAfter, m.Reason, m.Note, m.ActorId, m.ActorName, m.OccurredAt);
}

public sealed record MovementsQuery(string? Sku, DateTime? From, DateTime? To, int Page, int PageSize)
    : IRequest<PagedResult<MovementRow>>;

public sealed class AvailabilityValidator : AbstractValidator<AvailabilityQuery>
{
    public const int MaxSkus = 100;

    public AvailabilityValidator() => RuleFor(q => q.Skus)
        .Must(s => s.Count is > 0 and <= MaxSkus && s.All(x => x.Length <= 64))
        .WithMessage($"Ask for 1 to {MaxSkus} SKUs.").OverridePropertyName("skus");
}

public sealed class ListStockValidator : AbstractValidator<ListStockQuery>
{
    public ListStockValidator()
    {
        RuleFor(q => q.Page).InclusiveBetween(1, 10_000);
        RuleFor(q => q.PageSize).InclusiveBetween(1, 100);
        RuleFor(q => q.Search).MaximumLength(100);
    }
}

public sealed class MovementsValidator : AbstractValidator<MovementsQuery>
{
    public MovementsValidator()
    {
        RuleFor(q => q.Page).InclusiveBetween(1, 10_000);
        RuleFor(q => q.PageSize).InclusiveBetween(1, 100);
    }
}

public sealed class CheckStockHandler(IStockRepository stock) : IRequestHandler<CheckStockQuery, IReadOnlyDictionary<string, int>>
{
    /// <summary>A SKU without a stock record has nothing available.</summary>
    public async Task<IReadOnlyDictionary<string, int>> Handle(CheckStockQuery q, CancellationToken ct)
    {
        var skus = q.Skus.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var items = await stock.GetAsync(skus, ct);
        return skus.ToDictionary(
            sku => sku,
            sku => items.Where(i => string.Equals(i.Sku, sku, StringComparison.OrdinalIgnoreCase)).Sum(i => i.Available),
            StringComparer.OrdinalIgnoreCase);
    }
}

public sealed class AvailabilityHandler(ISender sender, IAvailabilityCache cache)
    : IRequestHandler<AvailabilityQuery, IReadOnlyList<Availability>>
{
    public async Task<IReadOnlyList<Availability>> Handle(AvailabilityQuery q, CancellationToken ct)
    {
        var skus = q.Skus.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var known = new Dictionary<string, int>(await cache.GetAsync(skus, ct), StringComparer.OrdinalIgnoreCase);
        var missing = skus.Where(s => !known.ContainsKey(s)).ToList();
        if (missing.Count > 0)
        {
            var fresh = await sender.Send(new CheckStockQuery(missing), ct);
            await cache.SetAsync(fresh, ct);
            foreach (var (sku, available) in fresh) known[sku] = available;
        }

        return skus.Select(s => Availability.Of(s, known[s])).ToList();
    }
}

public sealed class ListStockHandler(IStockRepository stock) : IRequestHandler<ListStockQuery, PagedResult<StockRow>>
{
    public async Task<PagedResult<StockRow>> Handle(ListStockQuery q, CancellationToken ct)
    {
        var page = await stock.ListAsync(new StockFilter(q.Search, q.LowOnly, q.Page, q.PageSize), ct);
        return new(page.Items.Select(StockRow.From).ToList(), page.Page, page.PageSize, page.TotalCount);
    }
}

public sealed class MovementsHandler(IStockRepository stock) : IRequestHandler<MovementsQuery, PagedResult<MovementRow>>
{
    public async Task<PagedResult<MovementRow>> Handle(MovementsQuery q, CancellationToken ct)
    {
        var page = await stock.MovementsAsync(new MovementFilter(q.Sku, q.From, q.To, q.Page, q.PageSize), ct);
        return new(page.Items.Select(MovementRow.From).ToList(), page.Page, page.PageSize, page.TotalCount);
    }
}

public sealed class StockDetailHandler(IStockRepository stock) : IRequestHandler<StockDetailQuery, StockDetail>
{
    public async Task<StockDetail> Handle(StockDetailQuery q, CancellationToken ct)
    {
        var items = await stock.GetAsync([q.Sku], ct);
        if (items.Count == 0) throw StockWrites.NotFound(q.Sku);
        var movements = await stock.MovementsAsync(new MovementFilter(q.Sku, null, null, 1, 20), ct);
        return new(items.Select(StockRow.From).ToList(), movements.Items.Select(MovementRow.From).ToList());
    }
}
