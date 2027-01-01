using System.Globalization;
using Cart.Application;
using Cart.Domain;
using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Net.Client.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using StackShop.Contracts.Catalog;
using StackShop.Contracts.Inventory;

namespace Cart.Infrastructure;

/// <summary>Catalog over gRPC (<c>Catalog:GrpcUrl</c>): 2 s deadline (the first call also opens the connection), up to 3 attempts while it is unavailable.</summary>
public sealed class GrpcCatalogSkus : ICatalogSkus, IDisposable
{
    private readonly GrpcChannel _channel;
    private readonly CatalogQuery.CatalogQueryClient _client;

    public GrpcCatalogSkus(IConfiguration config)
    {
        _channel = GrpcChannel.ForAddress(config["Catalog:GrpcUrl"] ?? "http://localhost:5011", new GrpcChannelOptions
        {
            ServiceConfig = new ServiceConfig
            {
                MethodConfigs =
                {
                    new MethodConfig
                    {
                        Names = { MethodName.Default },
                        RetryPolicy = new RetryPolicy
                        {
                            MaxAttempts = 3,
                            InitialBackoff = TimeSpan.FromMilliseconds(100),
                            MaxBackoff = TimeSpan.FromMilliseconds(300),
                            BackoffMultiplier = 2,
                            RetryableStatusCodes = { StatusCode.Unavailable },
                        },
                    },
                },
            },
        });
        _client = new CatalogQuery.CatalogQueryClient(_channel);
    }

    public async Task<CatalogSku?> FindAsync(string sku, CancellationToken ct)
    {
        try
        {
            var response = await _client.GetSkusAsync(
                new GetSkusRequest { Skus = { sku } }, deadline: DateTime.UtcNow.AddSeconds(2), cancellationToken: ct);
            var item = response.Items.FirstOrDefault();
            return item is null
                ? null
                : new CatalogSku(new SkuSnapshot(item.Sku, Guid.Parse(item.ProductId), item.Slug, item.Name, item.VariantLabel,
                    item.ImageUrl.Length == 0 ? null : item.ImageUrl, decimal.Parse(item.Price, CultureInfo.InvariantCulture),
                    item.Currency, item.Version), item.Purchasable);
        }
        catch (RpcException ex) when (!ct.IsCancellationRequested)
        {
            throw new CatalogUnavailableException(ex);
        }
    }

    public void Dispose() => _channel.Dispose();
}

/// <summary>Inventory over gRPC (<c>Inventory:GrpcUrl</c>). The cart does not wait long for it: one try, 1 s.</summary>
public sealed class GrpcStockSource : IStockSource, IDisposable
{
    private readonly GrpcChannel _channel;
    private readonly StackShop.Contracts.Inventory.Inventory.InventoryClient _client;
    private readonly ILogger<GrpcStockSource> _logger;

    public GrpcStockSource(IConfiguration config, ILogger<GrpcStockSource> logger)
    {
        _channel = GrpcChannel.ForAddress(config["Inventory:GrpcUrl"] ?? "http://localhost:5014");
        _client = new StackShop.Contracts.Inventory.Inventory.InventoryClient(_channel);
        _logger = logger;
    }

    public async Task<IReadOnlyDictionary<string, int>?> TryCheckAsync(IReadOnlyCollection<string> skus, CancellationToken ct)
    {
        try
        {
            var request = new CheckStockRequest();
            request.Skus.AddRange(skus);
            var response = await _client.CheckStockAsync(request, deadline: DateTime.UtcNow.AddSeconds(1), cancellationToken: ct);
            return response.Lines.ToDictionary(l => l.Sku, l => l.Available);
        }
        catch (RpcException ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("Stock could not be checked ({Status})", ex.StatusCode);
            return null;
        }
    }

    public void Dispose() => _channel.Dispose();
}
