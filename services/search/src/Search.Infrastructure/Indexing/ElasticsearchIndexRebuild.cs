using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elastic.Clients.Elasticsearch;
using Elastic.Transport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Search.Application.Reindex;
using Search.Domain;
using HttpMethod = Elastic.Transport.HttpMethod;

namespace Search.Infrastructure.Indexing;

public sealed class ElasticsearchIndexRebuild(
    ElasticsearchClient client, IOptions<ElasticsearchOptions> options, TimeProvider time,
    ILogger<ElasticsearchIndexRebuild> logger) : IIndexRebuild
{
    public async Task<string> BeginAsync(CancellationToken ct)
    {
        // A rebuild that died leaves its index behind, and events would keep flowing into it.
        foreach (var leftover in await IndicesOfAsync(ProductsIndex.RebuildAlias, ct))
            await AbortAsync(leftover, ct);

        var index = $"products-v{time.GetUtcNow():yyyyMMddHHmmssfff}";
        var created = await SendAsync(HttpMethod.PUT, "/" + index,
            ProductsIndex.CreateBody(options.Value.DeleteRetentionMinutes, ProductsIndex.RebuildAlias), ct);
        Ensure(created, "create the new index");
        logger.LogInformation("Reindex started into {Index}", index);
        return index;
    }

    public async Task LoadAsync(string index, IReadOnlyList<ProductSnapshot> products, CancellationToken ct)
    {
        var body = new StringBuilder();
        using var buffer = new MemoryStream();
        foreach (var snapshot in products)
        {
            var document = ProductDocument.From(snapshot);
            body.Append(new JsonObject
            {
                ["index"] = new JsonObject { ["_id"] = document.Id, ["version"] = snapshot.Version, ["version_type"] = "external" },
            }.ToJsonString()).Append('\n');
            buffer.SetLength(0);
            client.SourceSerializer.Serialize(document, buffer);
            body.Append(Encoding.UTF8.GetString(buffer.ToArray())).Append('\n');
        }

        var response = await SendAsync(HttpMethod.POST, $"/{index}/_bulk", body.ToString(), ct);
        Ensure(response, "copy products");

        // _bulk answers 200 even when single documents failed. 409 is the version check doing its job.
        using var result = JsonDocument.Parse(response.Body);
        if (!result.RootElement.GetProperty("errors").GetBoolean()) return;
        foreach (var item in result.RootElement.GetProperty("items").EnumerateArray())
        {
            var outcome = item.GetProperty("index");
            var status = outcome.GetProperty("status").GetInt32();
            if (status is 200 or 201 or 409) continue;
            var type = outcome.TryGetProperty("error", out var error) ? error.GetProperty("type").GetString() : null;
            throw new InvalidOperationException(
                $"Elasticsearch rejected product {outcome.GetProperty("_id").GetString()} (status {status}, {type ?? "no error type"}).");
        }
    }

    public async Task PromoteAsync(string index, CancellationToken ct)
    {
        Ensure(await SendAsync(HttpMethod.POST, $"/{index}/_refresh", null, ct), "refresh the new index");

        var actions = new JsonArray(
            Action("add", index, ProductsIndex.Alias, writeIndex: true),
            Action("remove", index, ProductsIndex.RebuildAlias));
        foreach (var old in await IndicesOfAsync(ProductsIndex.Alias, ct))
            actions.Add(new JsonObject { ["remove_index"] = new JsonObject { ["index"] = old } });

        // One request: readers see either the old index or the new one, never neither.
        Ensure(await SendAsync(HttpMethod.POST, "/_aliases", new JsonObject { ["actions"] = actions }.ToJsonString(), ct), "swap the alias");
        logger.LogInformation("Reindex finished: {Alias} now points at {Index}", ProductsIndex.Alias, index);
    }

    public async Task AbortAsync(string index, CancellationToken ct)
    {
        var response = await SendAsync(HttpMethod.DELETE, "/" + index, null, ct);
        if (response.ApiCallDetails.HttpStatusCode != 404) Ensure(response, "delete the unfinished index");
        logger.LogWarning("Deleted unfinished index {Index}", index);
    }

    private static JsonObject Action(string kind, string index, string alias, bool? writeIndex = null)
    {
        var action = new JsonObject { ["index"] = index, ["alias"] = alias };
        if (writeIndex is { } write) action["is_write_index"] = write;
        return new JsonObject { [kind] = action };
    }

    private async Task<IReadOnlyList<string>> IndicesOfAsync(string alias, CancellationToken ct)
    {
        var response = await SendAsync(HttpMethod.GET, "/_alias/" + alias, null, ct);
        if (response.ApiCallDetails.HttpStatusCode == 404) return [];
        Ensure(response, "read the alias");
        using var body = JsonDocument.Parse(response.Body);
        return body.RootElement.EnumerateObject().Select(p => p.Name).ToList();
    }

    private Task<StringResponse> SendAsync(HttpMethod method, string path, string? body, CancellationToken ct) =>
        body is null
            ? client.Transport.RequestAsync<StringResponse>(method, path, ct)
            : client.Transport.RequestAsync<StringResponse>(method, path, PostData.String(body), ct);

    private static void Ensure(StringResponse response, string action)
    {
        if (response.ApiCallDetails.HttpStatusCode is >= 200 and < 300) return;
        throw new InvalidOperationException(
            $"Elasticsearch could not {action} (status {response.ApiCallDetails.HttpStatusCode?.ToString() ?? "none"}).",
            response.ApiCallDetails.OriginalException);
    }
}
