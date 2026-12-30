using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Net.Client.Configuration;
using Microsoft.Extensions.Configuration;
using Search.Application.Products;
using StackShop.Contracts.Inventory;

namespace Search.Infrastructure.Stock;

/// <summary>Asks inventory over gRPC (<c>Inventory:GrpcUrl</c>): 2 s deadline, up to 3 attempts while it is unavailable.</summary>
public sealed class GrpcStockSource : IStockSource, IDisposable
{
    private const int BatchSize = 1000; // the server's limit
    private readonly GrpcChannel _channel;
    private readonly StackShop.Contracts.Inventory.Inventory.InventoryClient _client;

    public GrpcStockSource(IConfiguration config)
    {
        _channel = GrpcChannel.ForAddress(config["Inventory:GrpcUrl"] ?? "http://localhost:5014", new GrpcChannelOptions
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
                            MaxBackoff = TimeSpan.FromSeconds(1),
                            BackoffMultiplier = 2,
                            RetryableStatusCodes = { StatusCode.Unavailable },
                        },
                    },
                },
            },
        });
        _client = new StackShop.Contracts.Inventory.Inventory.InventoryClient(_channel);
    }

    public async Task<IReadOnlyDictionary<string, int>> CheckAsync(IReadOnlyCollection<string> skus, CancellationToken ct)
    {
        var available = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var batch in skus.Chunk(BatchSize))
        {
            var request = new CheckStockRequest();
            request.Skus.AddRange(batch);
            var response = await _client.CheckStockAsync(request, deadline: DateTime.UtcNow.AddSeconds(2), cancellationToken: ct);
            foreach (var line in response.Lines) available[line.Sku] = line.Available;
        }

        return available;
    }

    public void Dispose() => _channel.Dispose();
}
