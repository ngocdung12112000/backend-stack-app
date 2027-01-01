using Catalog.Application.Abstractions;
using Catalog.Domain;
using MediatR;
using Microsoft.Extensions.Options;

namespace Catalog.Application.Products;

public sealed record SkuInfo(
    string Sku, Guid ProductId, string Slug, string Name, string VariantLabel, string? ImageUrl,
    decimal Price, string Currency, long Version, bool Purchasable);

/// <summary>Current data per SKU for other services (the cart). Unknown SKUs are left out.</summary>
public sealed record GetSkusQuery(IReadOnlyList<string> Skus) : IRequest<IReadOnlyList<SkuInfo>>;

public sealed class GetSkusHandler(IProductRepository products, IOptions<CatalogOptions> options)
    : IRequestHandler<GetSkusQuery, IReadOnlyList<SkuInfo>>
{
    public async Task<IReadOnlyList<SkuInfo>> Handle(GetSkusQuery query, CancellationToken ct)
    {
        var wanted = query.Skus.ToHashSet(StringComparer.Ordinal);
        var found = await products.GetBySkusAsync([.. wanted], ct);
        return [.. found.SelectMany(p => p.Variants.Where(v => wanted.Contains(v.Sku)).Select(v => Info(p, v)))];
    }

    private SkuInfo Info(Product product, Variant variant)
    {
        var label = string.Join(" / ", product.Options.Select(o => variant.Options.GetValueOrDefault(o.Name)).Where(v => v is not null));
        var image = product.Images.OrderBy(i => i.Sort).FirstOrDefault();
        return new SkuInfo(variant.Sku, product.Id, product.Slug, product.Name, label, image?.ThumbUrl ?? image?.Url,
            variant.Price, options.Value.Currency, product.Version, product.Status == ProductStatus.Published && variant.IsActive);
    }
}
