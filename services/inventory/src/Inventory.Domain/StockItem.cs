using BuildingBlocks.Common;

namespace Inventory.Domain;

public sealed class Warehouse
{
    public const string Main = "MAIN";

    public string Code { get; private set; } = string.Empty;
    public string Name { get; private set; } = string.Empty;

    public static Warehouse Create(string code, string name) => new() { Code = code, Name = name };
}

public enum AdjustReason { Initial, Restock, Shrinkage, Correction, Return }

public sealed record Actor(Guid Id, string Name);

public sealed class StockException(string code, string message) : Exception(message)
{
    public const string BelowReserved = "INVENTORY_BELOW_RESERVED";
    public const string InvalidAdjustment = "INVENTORY_INVALID_ADJUSTMENT";
    public const string SkuNotFound = "INVENTORY_SKU_NOT_FOUND";

    public string Code { get; } = code;
}

/// <summary>One line of the append-only ledger (BR-07).</summary>
public sealed class StockMovement
{
    public Guid Id { get; init; }
    public string Sku { get; init; } = string.Empty;
    public string WarehouseCode { get; init; } = string.Empty;
    public int Delta { get; init; }
    public int OnHandAfter { get; init; }
    public AdjustReason Reason { get; init; }
    public string? Note { get; init; }
    public Guid ActorId { get; init; }
    public string ActorName { get; init; } = string.Empty;
    public DateTime OccurredAt { get; init; }
}

public sealed record StockChange(StockMovement Movement, bool AvailableChanged, bool BecameLow);

/// <summary>Stock of one SKU in one warehouse. <c>available = on_hand - reserved</c>; reservations arrive in phase 3.</summary>
public sealed class StockItem
{
    public const int DefaultThreshold = 5;

    public Guid Id { get; private set; }
    public string Sku { get; private set; } = string.Empty;
    public Guid ProductId { get; private set; }

    /// <summary>Copy of the catalog name, for the admin list. Catalog owns it.</summary>
    public string ProductName { get; private set; } = string.Empty;
    public string WarehouseCode { get; private set; } = string.Empty;
    public int OnHand { get; private set; }
    public int Reserved { get; private set; }
    public int LowStockThreshold { get; private set; }
    public int RowVersion { get; private set; }

    /// <summary>True while low stock was already announced (BR-08). Starts true: a new item has not "crossed" anything.</summary>
    public bool LowStockNotified { get; private set; }

    public int Available => OnHand - Reserved;
    public bool IsLow => Available < LowStockThreshold;

    public static StockItem Create(string sku, Guid productId, string productName, string warehouseCode) => new()
    {
        Id = Ids.NewGuidV7(),
        Sku = sku,
        ProductId = productId,
        ProductName = productName,
        WarehouseCode = warehouseCode,
        LowStockThreshold = DefaultThreshold,
        LowStockNotified = true,
    };

    public void Describe(Guid productId, string productName) => (ProductId, ProductName) = (productId, productName);

    public StockChange Adjust(int delta, AdjustReason reason, string? note, Actor actor, DateTime now)
    {
        if (delta == 0) throw new StockException(StockException.InvalidAdjustment, "The change must not be zero.");
        var onHand = (long)OnHand + delta;
        if (onHand < Reserved)
            throw new StockException(StockException.BelowReserved, $"Only {Available} can be removed from {Sku}.");
        if (onHand > int.MaxValue) throw new StockException(StockException.InvalidAdjustment, "The quantity is too large.");

        OnHand = (int)onHand;
        RowVersion++;
        var movement = new StockMovement
        {
            Id = Ids.NewGuidV7(),
            Sku = Sku,
            WarehouseCode = WarehouseCode,
            Delta = delta,
            OnHandAfter = OnHand,
            Reason = reason,
            Note = note,
            ActorId = actor.Id,
            ActorName = actor.Name,
            OccurredAt = now,
        };
        return new StockChange(movement, AvailableChanged: true, BecameLow: CheckLow());
    }

    /// <summary>Returns true when the new threshold makes the stock low for the first time.</summary>
    public bool SetThreshold(int threshold)
    {
        if (threshold < 0) throw new StockException(StockException.InvalidAdjustment, "The threshold must not be negative.");
        LowStockThreshold = threshold;
        RowVersion++;
        return CheckLow();
    }

    private bool CheckLow()
    {
        var crossed = IsLow && !LowStockNotified;
        LowStockNotified = IsLow;
        return crossed;
    }
}

public enum StockStatus { InStock, Low, Out }

/// <summary>What a shopper may know: the exact number only when few are left (US-05.1).</summary>
public sealed record Availability(string Sku, int? Available, StockStatus Status)
{
    public const int FewLeft = 5;

    public static Availability Of(string sku, int available) => available switch
    {
        <= 0 => new(sku, 0, StockStatus.Out),
        <= FewLeft => new(sku, available, StockStatus.Low),
        _ => new(sku, null, StockStatus.InStock),
    };
}
