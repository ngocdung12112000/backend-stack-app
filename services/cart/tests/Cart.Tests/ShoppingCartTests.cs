using Cart.Domain;

namespace Cart.Tests;

public class ShoppingCartTests
{
    private static readonly DateTime Now = new(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Product = Guid.NewGuid();

    private static SkuSnapshot Sku(string sku, decimal price = 10m, long version = 1, Guid? product = null) =>
        new(sku, product ?? Product, "slug", "Name", "Black", null, price, "USD", version);

    private static ShoppingCart With(params (string Sku, int Quantity)[] lines)
    {
        var cart = new ShoppingCart();
        var minute = 0;
        foreach (var (sku, quantity) in lines) cart.Add(Sku(sku), quantity, null, Now.AddMinutes(minute++));
        return cart;
    }

    private static string Code(Action act) => act.Should().Throw<CartException>().Which.Code;

    [Fact]
    public void AddingAnExistingSku_IncrementsItsQuantity()
    {
        var cart = With(("A", 2), ("A", 3));

        cart.Lines.Should().ContainSingle().Which.Quantity.Should().Be(5);
    }

    [Fact]
    public void MoreThan10OfASku_IsRejected() =>
        Code(() => With(("A", 8), ("A", 3))).Should().Be(CartException.QuantityLimit);

    [Fact]
    public void The51stLine_IsRejected()
    {
        var cart = With([.. Enumerable.Range(0, 50).Select(i => ($"S{i}", 1))]);

        Code(() => cart.Add(Sku("ONE-MORE"), 1, null, Now)).Should().Be(CartException.LineLimit);
    }

    [Fact]
    public void F06_AC3_AddingMoreThanAvailable_IsRejectedWithWhatIsLeft()
    {
        var act = () => new ShoppingCart().Add(Sku("A"), 5, 3, Now);

        var error = act.Should().Throw<CartException>().Which;
        error.Code.Should().Be(CartException.InsufficientStock);
        error.Available.Should().Be(3);
    }

    [Fact]
    public void F06_AC2_Merge_TakesTheLargerQuantityAndAddsNewLines()
    {
        var user = With(("A", 1), ("B", 1));

        user.MergeFrom(With(("A", 2)));

        user.Lines.Select(l => (l.Sku, l.Quantity)).Should().BeEquivalentTo([("A", 2), ("B", 1)]);
    }

    [Fact]
    public void Merge_StopsAt50Lines_DroppingTheNewestGuestLines()
    {
        var user = With([.. Enumerable.Range(0, 49).Select(i => ($"S{i}", 1))]);

        user.MergeFrom(With(("OLDER", 1), ("NEWER", 1)));

        user.Lines.Should().HaveCount(50);
        user.Lines.Select(l => l.Sku).Should().Contain("OLDER").And.NotContain("NEWER");
    }

    private static ProductChange Change(long version, decimal price, bool purchasable = true) =>
        new(Product, version, "New name", "slug", null, new Dictionary<string, VariantChange> { ["A"] = new(price, purchasable) });

    [Fact]
    public void F06_AC4_ANewerPrice_ShowsAsChangedUntilAcknowledged()
    {
        var cart = With(("A", 1));
        cart.Apply(Change(version: 2, price: 12m)).Should().BeTrue();

        var seen = cart.Check(null, acknowledge: false).Warnings.Should().ContainSingle().Subject;
        seen.Should().Be(new CartWarning(CartWarning.PriceChanged, "A", OldPrice: 10m, NewPrice: 12m));

        cart.Check(null, acknowledge: true).Warnings.Should().ContainSingle();
        cart.Check(null, acknowledge: false).Warnings.Should().BeEmpty();
        cart.Lines.Single().UnitPrice.Should().Be(12m);
    }

    [Fact]
    public void AnOlderProductEvent_IsIgnored()
    {
        var cart = With(("A", 1));
        cart.Apply(Change(version: 5, price: 12m));

        cart.Apply(Change(version: 4, price: 99m)).Should().BeFalse();

        cart.Lines.Single().UnitPrice.Should().Be(12m);
    }

    [Fact]
    public void ADeletedProduct_IsUnavailableAndNotInTheSubtotal()
    {
        var cart = With(("A", 2));

        cart.MarkDeleted(Product, version: 2).Should().BeTrue();

        cart.Check(null, false).Warnings.Should().ContainSingle().Which.Code.Should().Be(CartWarning.Unavailable);
        cart.Subtotal(null).Should().Be(0);
    }

    [Fact]
    public void RepublishingTheProduct_MakesTheLineAvailableAgain()
    {
        var cart = With(("A", 2));
        cart.MarkDeleted(Product, version: 2);

        cart.Apply(Change(version: 3, price: 10m));

        cart.Subtotal(null).Should().Be(20m);
    }

    [Fact]
    public void LessStockThanInTheCart_ReducesTheQuantity()
    {
        var cart = With(("A", 5));

        var result = cart.Check(new Dictionary<string, int> { ["A"] = 2 }, false);

        result.Changed.Should().BeTrue();
        cart.Lines.Single().Quantity.Should().Be(2);
        result.Warnings.Should().ContainSingle().Which.Should().Be(new CartWarning(CartWarning.QuantityReduced, "A", Quantity: 2));
    }

    [Fact]
    public void NoStockLeft_KeepsTheLineOutOfTheSubtotal()
    {
        var cart = With(("A", 5));
        var stock = new Dictionary<string, int> { ["A"] = 0 };

        var result = cart.Check(stock, false);

        result.Warnings.Should().ContainSingle().Which.Code.Should().Be(CartWarning.OutOfStock);
        cart.Lines.Single().Quantity.Should().Be(5);
        cart.Subtotal(stock).Should().Be(0);
    }
}
