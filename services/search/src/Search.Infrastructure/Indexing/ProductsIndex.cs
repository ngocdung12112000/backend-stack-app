using System.Text.Json;
using System.Text.Json.Nodes;

namespace Search.Infrastructure.Indexing;

/// <summary>Names and definition of the product index. Everything reads and writes the alias; the versioned index behind it can be swapped.</summary>
public static class ProductsIndex
{
    public const string Alias = "products";
    public const string FirstIndex = "products-v1";

    /// <summary>Exists only while a reindex runs, on the index being built. Product events are written through it too.</summary>
    public const string RebuildAlias = "products-rebuild";

    private const string Resource = "Search.Infrastructure.Indexing.products-index.json";

    /// <summary>The create-index body: <c>products-index.json</c> (docs/03 section 5.1) plus the delete retention and the alias.</summary>
    public static string CreateBody(int deleteRetentionMinutes, string alias = Alias)
    {
        using var stream = typeof(ProductsIndex).Assembly.GetManifestResourceStream(Resource)
            ?? throw new InvalidOperationException($"Embedded resource {Resource} is missing.");
        var body = JsonNode.Parse(stream)!.AsObject();
        body["settings"]!["index.gc_deletes"] = $"{deleteRetentionMinutes}m";
        body["aliases"] = new JsonObject { [alias] = new JsonObject { ["is_write_index"] = true } };
        return body.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
    }
}
