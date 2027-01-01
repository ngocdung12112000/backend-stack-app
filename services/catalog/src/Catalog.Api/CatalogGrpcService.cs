using System.Globalization;
using Catalog.Application.Products;
using Grpc.Core;
using MediatR;
using StackShop.Contracts.Catalog;

namespace Catalog.Api;

public sealed class CatalogGrpcService(ISender sender) : CatalogQuery.CatalogQueryBase
{
    private const int MaxSkus = 100;

    public override async Task<GetSkusResponse> GetSkus(GetSkusRequest request, ServerCallContext context)
    {
        if (request.Skus.Count > MaxSkus)
            throw new RpcException(new Status(StatusCode.InvalidArgument, $"At most {MaxSkus} SKUs."));

        var found = await sender.Send(new GetSkusQuery(request.Skus), context.CancellationToken);
        var response = new GetSkusResponse();
        response.Items.AddRange(found.Select(s => new StackShop.Contracts.Catalog.SkuInfo
        {
            Sku = s.Sku,
            ProductId = s.ProductId.ToString(),
            Slug = s.Slug,
            Name = s.Name,
            VariantLabel = s.VariantLabel,
            ImageUrl = s.ImageUrl ?? string.Empty,
            Price = s.Price.ToString(CultureInfo.InvariantCulture),
            Currency = s.Currency,
            Version = s.Version,
            Purchasable = s.Purchasable,
        }));
        return response;
    }
}
