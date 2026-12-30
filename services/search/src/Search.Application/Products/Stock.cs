using FluentValidation;
using MediatR;
using Search.Domain;

namespace Search.Application.Products;

/// <summary>Current stock as the inventory service knows it. Search keeps only the <c>inStock</c> flag.</summary>
public interface IStockSource
{
    /// <summary>Available quantity per SKU. Throws when inventory cannot answer, so that nothing wrong gets indexed.</summary>
    Task<IReadOnlyDictionary<string, int>> CheckAsync(IReadOnlyCollection<string> skus, CancellationToken ct);
}

public static class StockAwareness
{
    public static IReadOnlyList<string> Skus(this ProductDocument document) =>
        document.Variants.Select(v => v.Sku).Where(s => s.Length > 0).Distinct().ToList();

    /// <summary>A product is in stock when at least one of its active SKUs has something available (one call for all of them).</summary>
    public static async Task<IReadOnlyList<ProductDocument>> WithStockAsync(
        this IStockSource stock, IReadOnlyList<ProductDocument> documents, CancellationToken ct)
    {
        var skus = documents.SelectMany(Skus).Distinct().ToList();
        if (skus.Count == 0) return documents;
        var available = await stock.CheckAsync(skus, ct);
        return documents.Select(d => d with { InStock = d.Skus().Any(s => available.GetValueOrDefault(s) > 0) }).ToList();
    }

    public static async Task<bool> AnyAvailableAsync(this IStockSource stock, IReadOnlyCollection<string> skus, CancellationToken ct) =>
        skus.Count > 0 && (await stock.CheckAsync(skus, ct)).Values.Any(a => a > 0);
}

/// <summary>Inventory says the stock of a product changed: work out <c>inStock</c> again (the number in the event is not used).</summary>
public sealed record RefreshStockCommand(Guid ProductId) : IRequest<IndexWriteResult>;

public sealed class RefreshStockValidator : AbstractValidator<RefreshStockCommand>
{
    public RefreshStockValidator() => RuleFor(c => c.ProductId).NotEmpty();
}

public sealed class RefreshStockHandler(IProductIndex index, IStockSource stock) : IRequestHandler<RefreshStockCommand, IndexWriteResult>
{
    public async Task<IndexWriteResult> Handle(RefreshStockCommand c, CancellationToken ct)
    {
        await index.RefreshStockAsync(c.ProductId, skus => stock.AnyAvailableAsync(skus, ct), ct);
        return IndexWriteResult.Applied;
    }
}
