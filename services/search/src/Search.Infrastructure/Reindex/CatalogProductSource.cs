using System.Net.Http.Json;
using Microsoft.Extensions.Configuration;
using Search.Application.Reindex;

namespace Search.Infrastructure.Reindex;

/// <summary>Reads published products from catalog's internal export (<c>Catalog:BaseUrl</c>).</summary>
public sealed class CatalogProductSource(IHttpClientFactory clients, IConfiguration config) : IProductSource
{
    public const int PageSize = 200;

    public async Task<SnapshotPage> GetPageAsync(Guid? after, CancellationToken ct)
    {
        var baseUrl = config["Catalog:BaseUrl"] ?? "http://localhost:5001";
        var url = $"{baseUrl.TrimEnd('/')}/internal/v1/products/snapshots?limit={PageSize}" + (after is null ? "" : $"&after={after}");
        using var client = clients.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(30);
        return await client.GetFromJsonAsync<SnapshotPage>(url, ct)
            ?? throw new InvalidOperationException("Catalog answered the export with an empty body.");
    }
}
