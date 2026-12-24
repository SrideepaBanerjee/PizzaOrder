namespace PizzaOrder;

public record Size(string Code, long PriceCents);
public record ToppingCategory(string Code, decimal Rate);
public record Topping(string Code, string Category);
public record Promo(string Code, string Rule, decimal Value, long? MinimumCents = null);
public record Menu(Size[] Sizes, ToppingCategory[] Categories, Topping[] Toppings, Promo[] Promos, decimal TaxRate, int MaxPizzasPerOrder);

public record LineItem(string Size, int Quantity, string[]? Toppings = null);
public record Tip(string Mode, decimal Value);
public record OrderInput(LineItem[]? Items, Tip? Tip = null, string? PromoCode = null, long? ExpectedTotalCents = null);
public record LinePrice(long BasePriceCents, long[] ToppingPricesCents, long LineTotalCents);
public record Quote(LinePrice[] Lines, long SubtotalCents, long DiscountCents, long TaxCents, long TipCents,
    long TotalCents, string Description, string? Warning);
public record Order(Guid OrderId, string Status, int Version, OrderInput Input, Quote Quote);
