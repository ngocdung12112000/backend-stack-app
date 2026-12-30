using BuildingBlocks.Messaging;
using Elastic.Clients.Elasticsearch;
using Elastic.Transport;
using Elastic.Transport.Products.Elasticsearch;
using Microsoft.Extensions.Logging;
using Search.Application.Products;
using Search.Domain;
using HttpMethod = Elastic.Transport.HttpMethod;

namespace Search.Infrastructure.Indexing;

/// <summary>
/// Writes with <c>version_type=external</c>: Elasticsearch accepts a version only when it is higher than the stored one and
/// answers 409 otherwise, which is how stale and repeated events are dropped (F04 AC-7).
/// </summary>
public sealed class ElasticsearchProductIndex(
    ElasticsearchClient client, ProductIndexInitializer initializer, IndexReadiness readiness,
    ILogger<ElasticsearchProductIndex> logger) : IProductIndex
{
    public async Task<IndexWriteResult> UpsertAsync(ProductDocument document, long version, CancellationToken ct)
    {
        await readiness.WaitAsync(ct);

        // The index being rebuilt comes first: if the swap happens between the two writes, the second one lands in it anyway.
        if (await RebuildTargetAsync(ct) is { } rebuilding)
        {
            var copy = await client.IndexAsync(document, i => i
                .Index(rebuilding).Id(document.Id).Version(version).VersionType(VersionType.External), ct);
            if (!copy.IsValidResponse) Rejected(copy, document.Id, version);
        }

        var response = await client.IndexAsync(document, i => i
            .Index(ProductsIndex.Alias)
            .Id(document.Id)
            .Version(version)
            .VersionType(VersionType.External)
            .RequireAlias(true), ct);

        return response.IsValidResponse ? IndexWriteResult.Applied : Rejected(response, document.Id, version);
    }

    public async Task<IndexWriteResult> DeleteAsync(Guid productId, long version, CancellationToken ct)
    {
        await readiness.WaitAsync(ct);

        // The delete API has no require_alias, and an externally versioned delete auto-creates a missing index.
        if (!await initializer.AliasExistsAsync(ct)) throw new InvalidOperationException("The search index alias is missing.");

        var id = productId.ToString();
        if (await RebuildTargetAsync(ct) is { } rebuilding)
        {
            var copy = await client.DeleteAsync<ProductDocument>(id, d => d
                .Index(rebuilding).Version(version).VersionType(VersionType.External), ct);
            if (!copy.IsValidResponse && copy.Result != Result.NotFound) Rejected(copy, id, version);
        }

        var response = await client.DeleteAsync<ProductDocument>(id, d => d
            .Index(ProductsIndex.Alias)
            .Version(version)
            .VersionType(VersionType.External), ct);

        // "not_found" (404) is a success: there is nothing to remove, and the delete still records the version.
        return response.IsValidResponse || response.Result == Result.NotFound
            ? IndexWriteResult.Applied
            : Rejected(response, id, version);
    }

    /// <summary>The index a running reindex is filling, or null. A concrete name, because a delete through a missing alias would create an index.</summary>
    private async Task<string?> RebuildTargetAsync(CancellationToken ct)
    {
        var response = await client.Transport.RequestAsync<StringResponse>(HttpMethod.GET, "/_alias/" + ProductsIndex.RebuildAlias, ct);
        var status = response.ApiCallDetails.HttpStatusCode;
        if (status == 404) return null;
        if (status != 200)
            throw new InvalidOperationException($"Elasticsearch could not check for a running reindex (status {status?.ToString() ?? "none"}).",
                response.ApiCallDetails.OriginalException);
        using var body = System.Text.Json.JsonDocument.Parse(response.Body);
        foreach (var index in body.RootElement.EnumerateObject()) return index.Name;
        return null;
    }

    private IndexWriteResult Rejected(ElasticsearchResponse response, string id, long version)
    {
        var status = response.ApiCallDetails.HttpStatusCode;
        if (status == 409)
        {
            logger.LogInformation("Skipped a stale write of product {ProductId} at version {Version}", id, version);
            return IndexWriteResult.Stale;
        }

        var error = response.ElasticsearchServerError?.Error;
        var message = $"Elasticsearch rejected the write (status {status?.ToString() ?? "none"}, {error?.Type ?? "no error type"}).";

        // A document the mapping refuses will be refused every time.
        if (status == 400) throw new PoisonMessageException(message);
        throw new InvalidOperationException(message, response.ApiCallDetails.OriginalException);
    }
}
