using Elastic.Clients.Elasticsearch;
using Elastic.Transport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using HttpMethod = Elastic.Transport.HttpMethod;

namespace Search.Infrastructure.Indexing;

/// <summary>Creates the product index behind its alias. Safe to run repeatedly and from several replicas at once.</summary>
public sealed class ProductIndexInitializer(
    ElasticsearchClient client, IOptions<ElasticsearchOptions> options, ILogger<ProductIndexInitializer> logger)
{
    public async Task<bool> AliasExistsAsync(CancellationToken ct)
    {
        var response = await client.Transport.RequestAsync<StringResponse>(HttpMethod.HEAD, "/_alias/" + ProductsIndex.Alias, ct);
        return response.ApiCallDetails.HttpStatusCode switch
        {
            200 => true,
            404 => false,
            _ => throw Failure("check the alias", response),
        };
    }

    public async Task EnsureAsync(CancellationToken ct)
    {
        if (await AliasExistsAsync(ct)) return;

        var created = await client.Transport.RequestAsync<StringResponse>(
            HttpMethod.PUT, "/" + ProductsIndex.FirstIndex, PostData.String(ProductsIndex.CreateBody(options.Value.DeleteRetentionMinutes)), ct);
        if (created.ApiCallDetails.HttpStatusCode == 200)
        {
            logger.LogInformation("Created index {Index} with alias {Alias}", ProductsIndex.FirstIndex, ProductsIndex.Alias);
            return;
        }

        if (created.Body?.Contains("resource_already_exists_exception", StringComparison.Ordinal) != true)
            throw Failure("create the index", created);

        // Another replica won the race (the alias came with its index), or the index is there without its alias.
        if (await AliasExistsAsync(ct)) return;
        var aliased = await client.Transport.RequestAsync<StringResponse>(
            HttpMethod.PUT, $"/{ProductsIndex.FirstIndex}/_alias/{ProductsIndex.Alias}", PostData.String("""{"is_write_index":true}"""), ct);
        if (aliased.ApiCallDetails.HttpStatusCode != 200) throw Failure("add the alias", aliased);
        logger.LogInformation("Added alias {Alias} to index {Index}", ProductsIndex.Alias, ProductsIndex.FirstIndex);
    }

    private static InvalidOperationException Failure(string action, StringResponse response) => new(
        $"Elasticsearch could not {action} (status {response.ApiCallDetails.HttpStatusCode?.ToString() ?? "none"}): {response.Body}",
        response.ApiCallDetails.OriginalException);
}
