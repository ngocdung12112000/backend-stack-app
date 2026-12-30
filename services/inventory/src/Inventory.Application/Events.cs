namespace Inventory.Application;

/// <summary>Base type of integration events written to the outbox.</summary>
public abstract record IntegrationEvent
{
    public abstract string Type { get; }
    public abstract string Topic { get; }
    public abstract string AggregateType { get; }
    public abstract string AggregateId { get; }
    public abstract object Data { get; }
}

/// <summary>Published to <c>inventory.stock-events</c> (key = sku). Schemas live in contracts/events.</summary>
public abstract record StockEvent(string Sku) : IntegrationEvent
{
    public override string Topic => "inventory.stock-events";
    public override string AggregateType => "StockItem";
    public override string AggregateId => Sku;
}

public sealed record StockChangedV1(string Sku, Guid ProductId, int Available, int OnHand, string WarehouseId) : StockEvent(Sku)
{
    public const string EventType = "inventory.stock-changed.v1";
    public override string Type => EventType;
    public override object Data => new { sku = Sku, productId = ProductId, available = Available, onHand = OnHand, warehouseId = WarehouseId };
}

public sealed record LowStockV1(string Sku, Guid ProductId, int Available, int Threshold) : StockEvent(Sku)
{
    public const string EventType = "inventory.low-stock.v1";
    public override string Type => EventType;
    public override object Data => new { sku = Sku, productId = ProductId, available = Available, threshold = Threshold };
}
