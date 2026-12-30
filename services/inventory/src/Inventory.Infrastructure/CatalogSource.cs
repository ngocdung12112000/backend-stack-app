using System.Net.Http.Json;
using Inventory.Application;
using Microsoft.Extensions.Configuration;

namespace Inventory.Infrastructure;

/// <summary>Reads published products from catalog's internal export (<c>Catalog:BaseUrl</c>).</summary>
internal sealed class CatalogSource(IHttpClientFactory clients, IConfiguration config) : ICatalogSource
{
    public async Task<CatalogPage> GetPageAsync(Guid? after, CancellationToken ct)
    {
        var baseUrl = config["Catalog:BaseUrl"] ?? "http://localhost:5001";
        var url = $"{baseUrl.TrimEnd('/')}/internal/v1/products/snapshots?limit=200" + (after is null ? "" : $"&after={after}");
        using var client = clients.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(30);
        return await client.GetFromJsonAsync<CatalogPage>(url, ct)
            ?? throw new InvalidOperationException("Catalog answered the export with an empty body.");
    }
}
