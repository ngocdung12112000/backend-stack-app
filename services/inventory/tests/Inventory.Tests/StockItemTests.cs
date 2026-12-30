using FluentAssertions;
using Inventory.Domain;

namespace Inventory.Tests;

public class StockItemTests
{
    private static readonly DateTime Now = new(2026, 12, 30, 0, 0, 0, DateTimeKind.Utc);
    private static readonly Actor Admin = new(Guid.NewGuid(), "admin@x.test");

    private static StockItem Item(int onHand = 0)
    {
        var item = StockItem.Create("SKU-1", Guid.NewGuid(), "Phone", Warehouse.Main);
        if (onHand > 0) item.Adjust(onHand, AdjustReason.Restock, null, Admin, Now);
        return item;
    }

    [Fact]
    public void Adjust_ChangesOnHand_AndWritesTheLedger()
    {
        var item = Item(10);

        var change = item.Adjust(-3, AdjustReason.Shrinkage, "broken", Admin, Now);

        item.Available.Should().Be(7);
        change.AvailableChanged.Should().BeTrue();
        change.Movement.Should().BeEquivalentTo(new
        {
            Sku = "SKU-1",
            Delta = -3,
            OnHandAfter = 7,
            Reason = AdjustReason.Shrinkage,
            Note = "broken",
            ActorId = Admin.Id,
            ActorName = Admin.Name,
            OccurredAt = Now,
        });
    }

    [Fact]
    public void F05_AC4_AdjustBelowReserved_IsRefused()
    {
        var item = Item(2);

        var act = () => item.Adjust(-3, AdjustReason.Correction, null, Admin, Now);

        act.Should().Throw<StockException>().Which.Code.Should().Be(StockException.BelowReserved);
        item.OnHand.Should().Be(2);
    }

    [Fact]
    public void Adjust_ByZero_IsRefused() =>
        FluentActions.Invoking(() => Item(2).Adjust(0, AdjustReason.Correction, null, Admin, Now)).Should().Throw<StockException>();

    [Fact]
    public void F05_AC6_LowStock_FiresOnce_UntilStockIsBackAboveTheThreshold()
    {
        var item = Item(10);

        item.Adjust(-6, AdjustReason.Shrinkage, null, Admin, Now).BecameLow.Should().BeTrue("4 is below 5");
        item.Adjust(-1, AdjustReason.Shrinkage, null, Admin, Now).BecameLow.Should().BeFalse("it already fired");
        item.Adjust(10, AdjustReason.Restock, null, Admin, Now).BecameLow.Should().BeFalse();
        item.Adjust(-10, AdjustReason.Shrinkage, null, Admin, Now).BecameLow.Should().BeTrue("it was reset");
    }

    [Fact]
    public void LowStock_DoesNotFire_ForAnItemThatWasNeverStocked() =>
        Item().Adjust(2, AdjustReason.Restock, null, Admin, Now).BecameLow.Should().BeFalse();

    [Fact]
    public void SetThreshold_AboveAvailable_FiresLowStock()
    {
        var item = Item(10);

        item.SetThreshold(20).Should().BeTrue();
        item.SetThreshold(30).Should().BeFalse();
        item.IsLow.Should().BeTrue();
    }

    [Theory]
    [InlineData(0, StockStatus.Out, 0)]
    [InlineData(5, StockStatus.Low, 5)]
    [InlineData(6, StockStatus.InStock, null)]
    public void Shoppers_SeeTheNumber_OnlyWhenFiveOrFewerAreLeft(int available, StockStatus status, int? shown) =>
        Availability.Of("SKU-1", available).Should().Be(new Availability("SKU-1", shown, status));
}
