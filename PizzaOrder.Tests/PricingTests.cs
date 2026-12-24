using static PizzaOrder.Tests.TestData;

namespace PizzaOrder.Tests;

// White-box unit tests for invariants I2 (exact pricing), I3 (promo rules), I9 (invalid input), I10 (5 toppings),
// I13 (menu changes are data only; bad menu fails at startup). Amounts are in cents, worked out from menu.json.
public class PricingTests
{
    public static TheoryData<string, OrderInput, long, long, long, long, long> PricedOrders()
    {
        var twoLarge = Pizza("large", 2, "pepperoni", "bacon");
        var data = new TheoryData<string, OrderInput, long, long, long, long, long>
        {
            // id, input, subtotal, discount, tax, tip, total
            { "P-1", Order(Pizza("small", 1, "onions")), 540, 0, 35, 0, 575 },
            { "P-2", Order(Pizza("small", 1, "onions"), Pizza("medium", 1, "bacon", "black olives", "pineapple")), 1450, 0, 94, 0, 1544 },
            { "P-3", Order(twoLarge), 2856, 0, 186, 0, 3042 },
            { "P-4", Order(Pizza("small", 1, "onions", "onions")), 580, 0, 38, 0, 618 },
            { "PR-1", Order(twoLarge) with { PromoCode = "ILOVEPIZZA" }, 2856, 286, 167, 0, 2737 },
            { "PR-2", Order(twoLarge) with { PromoCode = "SAVE5" }, 2856, 500, 153, 0, 2509 },
            { "PR-3", Order(Pizza("small", 4)) with { PromoCode = "SAVE5" }, 2000, 0, 130, 0, 2130 },
            { "PR-4", Order(Pizza("small", 3), Pizza("small", 1, "onions")) with { PromoCode = "SAVE5" }, 2040, 500, 100, 0, 1640 },
            { "PR-6", Order(twoLarge) with { PromoCode = " save5 " }, 2856, 500, 153, 0, 2509 },
            { "T-1", Order(Pizza("small", 1, "onions")) with { Tip = new("fixed", 3.50m) }, 540, 0, 35, 350, 925 },
            { "T-2", Order(twoLarge) with { PromoCode = "SAVE5", Tip = new("percent", 15) }, 2856, 500, 153, 353, 2862 },
            { "T-3", Order(twoLarge) with { PromoCode = "ILOVEPIZZA", Tip = new("percent", 15) }, 2856, 286, 167, 386, 3123 },
            { "T-4a", Order(Pizza("small", 1, "onions")) with { Tip = new("fixed", 0) }, 540, 0, 35, 0, 575 },
            { "T-4b", Order(Pizza("small", 1, "onions")) with { Tip = new("percent", 0) }, 540, 0, 35, 0, 575 },
        };
        return data;
    }

    [Theory]
    [MemberData(nameof(PricedOrders))]
    public void Prices_are_exact_to_the_cent(string id, OrderInput input, long subtotal, long discount, long tax, long tip, long total)
    {
        var quote = Pricing().Calculate(input);

        Assert.True(
            (subtotal, discount, tax, tip, total) ==
            (quote.SubtotalCents, quote.DiscountCents, quote.TaxCents, quote.TipCents, quote.TotalCents),
            $"{id}: expected {(subtotal, discount, tax, tip, total)}, got " +
            $"{(quote.SubtotalCents, quote.DiscountCents, quote.TaxCents, quote.TipCents, quote.TotalCents)}");
    }

    [Fact]
    public void Description_lists_each_line_with_quantity_size_and_toppings()
    {
        var quote = Pricing().Calculate(Order(Pizza("small", 1, "onions"), Pizza("medium", 1, "bacon", "black olives", "pineapple")));

        Assert.Equal("1 x small: onions\n1 x medium: bacon, black olives, pineapple", quote.Description);
    }

    [Fact]
    public void Save5_at_exactly_20_dollars_is_not_applied_and_explains_why()
    {
        var quote = Pricing().Calculate(Order(Pizza("small", 4)) with { PromoCode = "SAVE5" });

        Assert.Equal(0, quote.DiscountCents);
        Assert.Contains("SAVE5 does not apply", quote.Warning);
    }

    [Fact]
    public void Discount_never_exceeds_the_subtotal()
    {
        var menu = ShippedMenu with { Promos = [.. ShippedMenu.Promos, new Promo("HUGE", "fixedOffOverMinimum", 100_000, 0)] };

        var quote = Pricing(menu).Calculate(Order(Pizza("small")) with { PromoCode = "HUGE" });

        Assert.Equal(quote.SubtotalCents, quote.DiscountCents);
        Assert.Equal(0, quote.TotalCents);
    }

    [Fact]
    public void Five_topping_portions_including_repeats_are_accepted_and_each_is_charged()
    {
        var quote = Pricing().Calculate(Order(Pizza("small", 1, "onions", "onions", "onions", "onions", "onions")));

        Assert.Equal(500 + 5 * 40, quote.SubtotalCents);
    }

    [Fact]
    public void Ten_pizzas_across_lines_are_accepted_and_the_cap_comes_from_the_menu_data()
    {
        var ten = Pricing().Calculate(Order(Pizza("small", 4), Pizza("large", 6)));
        var smallMenu = ShippedMenu with { MaxPizzasPerOrder = 2 };

        Assert.Equal(10, ShippedMenu.MaxPizzasPerOrder);
        Assert.Equal(4 * 500 + 6 * 1200, ten.SubtotalCents);
        Pricing(smallMenu).Calculate(Order(Pizza("small", 2)));
        var error = Assert.Throws<OrderError>(() => Pricing(smallMenu).Calculate(Order(Pizza("small"), Pizza("medium"), Pizza("large"))));
        Assert.Contains("at most 2 pizzas", error.Message);
    }

    public static TheoryData<string, OrderInput, string> InvalidOrders() => new()
    {
        { "no items", Order(), "invalid_order" },
        { "items missing", new OrderInput(null), "invalid_order" },
        { "quantity 0", Order(Pizza("small", 0)), "invalid_order" },
        { "negative quantity", Order(Pizza("small", -1)), "invalid_order" },
        { "unknown size", Order(Pizza("jumbo")), "invalid_order" },
        { "unknown topping", Order(Pizza("small", 1, "anchovies")), "invalid_order" },
        { "6 topping portions", Order(Pizza("small", 1, "onions", "onions", "onions", "onions", "onions", "bacon")), "invalid_order" },
        { "11 pizzas across lines", Order(Pizza("small", 6), Pizza("large", 5)), "invalid_order" },
        { "huge quantities", Order(Pizza("small", int.MaxValue), Pizza("large", int.MaxValue)), "invalid_order" },
        { "amount too large", Order(Pizza("small")) with { Tip = new("fixed", 100_000_000_000_000_000m) }, "invalid_order" },
        { "negative fixed tip", Order(Pizza("small")) with { Tip = new("fixed", -1) }, "invalid_tip" },
        { "negative percent tip", Order(Pizza("small")) with { Tip = new("percent", -5) }, "invalid_tip" },
        { "fraction of a cent", Order(Pizza("small")) with { Tip = new("fixed", 3.555m) }, "invalid_tip" },
        { "unknown tip mode", Order(Pizza("small")) with { Tip = new("tenPercent", 10) }, "invalid_tip" },
        { "unknown promo", Order(Pizza("small")) with { PromoCode = "FREEPIZZA" }, "unknown_promo" },
        { "two promos combined", Order(Pizza("small")) with { PromoCode = "ILOVEPIZZA,SAVE5" }, "unknown_promo" },
    };

    [Theory]
    [MemberData(nameof(InvalidOrders))]
    public void Invalid_input_is_rejected_with_400_and_a_code(string scenario, OrderInput input, string code)
    {
        var error = Assert.Throws<OrderError>(() => Pricing().Calculate(input));

        Assert.True(error.Status == 400 && error.Code == code, $"{scenario}: got {error.Status} {error.Code}");
    }

    [Fact]
    public void Random_orders_always_add_up_and_never_go_negative()
    {
        var random = new Random(12345);
        var pricing = Pricing();
        string?[] promos = [null, "ILOVEPIZZA", "SAVE5"];
        for (var i = 0; i < 1000; i++)
        {
            var items = Enumerable.Range(0, random.Next(1, 4)).Select(_ => Pizza(
                ShippedMenu.Sizes[random.Next(ShippedMenu.Sizes.Length)].Code,
                random.Next(1, 4),
                Enumerable.Range(0, random.Next(0, 6)).Select(_ => ShippedMenu.Toppings[random.Next(ShippedMenu.Toppings.Length)].Code).ToArray()))
                .ToArray();
            Tip? tip = random.Next(3) switch
            {
                0 => null,
                1 => new Tip("fixed", random.Next(0, 2000) / 100m),
                _ => new Tip("percent", random.Next(0, 31)),
            };

            var quote = pricing.Calculate(new OrderInput(items, tip, promos[random.Next(promos.Length)]));

            Assert.Equal(quote.Lines.Sum(l => l.LineTotalCents), quote.SubtotalCents);
            Assert.Equal(quote.SubtotalCents - quote.DiscountCents + quote.TaxCents + quote.TipCents, quote.TotalCents);
            Assert.InRange(quote.DiscountCents, 0, quote.SubtotalCents);
            Assert.True(quote.TaxCents >= 0 && quote.TipCents >= 0 && quote.TotalCents >= 0);
        }
    }

    [Fact]
    public void New_size_topping_and_promo_are_priced_from_data_without_code_changes()
    {
        var menu = ShippedMenu with
        {
            Sizes = [.. ShippedMenu.Sizes, new Size("xl", 1500)],
            Toppings = [.. ShippedMenu.Toppings, new Topping("anchovies", "premium")],
            Promos = [.. ShippedMenu.Promos, new Promo("SAVE10", "fixedOffOverMinimum", 1000, 4000)],
        };

        var quote = Pricing(menu).Calculate(Order(Pizza("xl", 3, "anchovies")) with { PromoCode = "SAVE10" });

        // (1500 + 11% of 1500) x 3 = 4995; SAVE10 applies over $40; tax 6.5% of 3995 = 259.675 -> 260.
        Assert.Equal((4995L, 1000L, 260L, 4255L), (quote.SubtotalCents, quote.DiscountCents, quote.TaxCents, quote.TotalCents));
    }

    [Fact]
    public void Shipped_menu_is_valid()
    {
        Pricing().Validate();
    }

    [Fact]
    public void Bad_menu_fails_validation_listing_every_problem()
    {
        var menu = ShippedMenu with
        {
            Sizes = [new Size("small", 0), .. ShippedMenu.Sizes.Skip(1)],
            Toppings = [new Topping("pepperoni", "deluxe"), .. ShippedMenu.Toppings.Skip(1)],
            Promos = [new Promo("ILOVEPIZZA", "bogus", 0.10m), .. ShippedMenu.Promos.Skip(1)],
            MaxPizzasPerOrder = 0,
        };

        var error = Assert.Throws<InvalidOperationException>(() => Pricing(menu).Validate());

        Assert.Contains("size 'small' needs a positive price", error.Message);
        Assert.Contains("topping 'pepperoni' uses unknown category 'deluxe'", error.Message);
        Assert.Contains("promo 'ILOVEPIZZA' uses unknown rule 'bogus'", error.Message);
        Assert.Contains("maxPizzasPerOrder must be positive", error.Message);
    }
}
