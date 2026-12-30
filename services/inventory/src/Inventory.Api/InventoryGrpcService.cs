using Grpc.Core;
using Inventory.Application;
using MediatR;
using StackShop.Contracts.Inventory;

namespace Inventory.Api;

public sealed class InventoryGrpcService(ISender sender) : StackShop.Contracts.Inventory.Inventory.InventoryBase
{
    private const int MaxSkus = 1000;

    public override async Task<CheckStockResponse> CheckStock(CheckStockRequest request, ServerCallContext context)
    {
        if (request.Skus.Count > MaxSkus)
            throw new RpcException(new Status(StatusCode.InvalidArgument, $"At most {MaxSkus} SKUs."));

        var stock = await sender.Send(new CheckStockQuery(request.Skus), context.CancellationToken);
        var response = new CheckStockResponse();
        response.Lines.AddRange(stock.Select(s => new SkuStock { Sku = s.Key, Available = s.Value }));
        return response;
    }
}
