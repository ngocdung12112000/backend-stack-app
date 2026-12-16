using System.Text.Json;
using BuildingBlocks.Messaging;
using Search.Domain;

namespace Search.Tests;

internal static class Samples
{
    public static readonly Guid ProductId = Guid.Parse("0193f1c2-0000-7000-8000-000000000001");

    public static ProductSnapshot Snapshot(string status = "published", long version = 3) => new()
    {
        ProductId = ProductId,
        Slug = "ao-thun",
        Name = "Áo thun basic",
        Description = "Soft cotton",
        Status = status,
        Version = version,
        Brand = new BrandSnapshot("Acme"),
        CategoryIds = [Guid.Parse("0193f1c2-0000-7000-8000-0000000000aa")],
        CategoryPath = ["men", "t-shirts"],
        Tags = ["cotton"],
        Attributes = new Dictionary<string, JsonElement> { ["material"] = JsonSerializer.SerializeToElement("cotton") },
        Variants =
        [
            new("TS-S", 12.50m, true, new Dictionary<string, string> { ["size"] = "S" }),
            new("TS-M", 15m, true, new Dictionary<string, string> { ["size"] = "M" }),
            new("TS-OLD", 1m, false, null),
        ],
        Images = [new("https://img/2.jpg", 1), new("https://img/1.jpg", 0)],
        Rating = new(4.5, 2),
        PublishedAt = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
    };

    public static EventEnvelope Envelope(string type, object data) => new(
        Guid.NewGuid(), type, "catalog", DateTime.UtcNow, null, null, null,
        JsonSerializer.SerializeToElement(data, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
}
