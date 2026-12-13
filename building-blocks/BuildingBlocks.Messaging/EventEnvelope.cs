using System.Buffers;
using System.Globalization;
using System.Text.Json;

namespace BuildingBlocks.Messaging;

/// <summary>A message that can never be handled (bad JSON, missing fields, failed validation). It goes straight to the DLQ.</summary>
public sealed class PoisonMessageException : Exception
{
    public PoisonMessageException(string message) : base(message) { }
    public PoisonMessageException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>The envelope of every integration message (docs/04 section 2).</summary>
public sealed record EventEnvelope(
    Guid Id,
    string Type,
    string Source,
    DateTime OccurredAt,
    string? CorrelationId,
    string? CausationId,
    string? Traceparent,
    JsonElement Data)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public byte[] Serialize()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("id", Id);
            writer.WriteString("type", Type);
            writer.WriteString("source", Source);
            writer.WriteString("occurredAt", OccurredAt.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
            writer.WriteString("correlationId", CorrelationId);
            writer.WriteString("causationId", CausationId);
            writer.WriteString("traceparent", Traceparent);
            writer.WritePropertyName("data");
            Data.WriteTo(writer);
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <exception cref="PoisonMessageException">The bytes are not a valid envelope.</exception>
    public static EventEnvelope Parse(ReadOnlyMemory<byte> utf8)
    {
        try
        {
            using var document = JsonDocument.Parse(utf8);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new PoisonMessageException("The envelope is not a JSON object.");

            if (!Guid.TryParse(Required(root, "id"), out var id) || id == Guid.Empty)
                throw new PoisonMessageException("The envelope 'id' is not a UUID.");
            if (!root.TryGetProperty("occurredAt", out var occurred) || occurred.ValueKind != JsonValueKind.String
                || !occurred.TryGetDateTimeOffset(out var occurredAt))
                throw new PoisonMessageException("The envelope 'occurredAt' is missing or not a date-time.");
            if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                throw new PoisonMessageException("The envelope 'data' object is missing.");

            return new EventEnvelope(
                id, Required(root, "type"), Required(root, "source"), occurredAt.UtcDateTime,
                Optional(root, "correlationId"), Optional(root, "causationId"), Optional(root, "traceparent"), data.Clone());
        }
        catch (JsonException ex)
        {
            throw new PoisonMessageException("The message is not valid JSON.", ex);
        }
    }

    /// <summary>Deserializes <see cref="Data"/> (camelCase).</summary>
    /// <exception cref="PoisonMessageException">The data does not fit <typeparamref name="T"/>.</exception>
    public T DataAs<T>()
    {
        try
        {
            return Data.Deserialize<T>(Json) ?? throw new PoisonMessageException($"The data of {Type} is empty.");
        }
        catch (JsonException ex)
        {
            throw new PoisonMessageException($"The data of {Type} has an unexpected shape.", ex);
        }
    }

    private static string Required(JsonElement root, string name) =>
        Optional(root, name) is { Length: > 0 } value ? value : throw new PoisonMessageException($"The envelope '{name}' is missing.");

    private static string? Optional(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
