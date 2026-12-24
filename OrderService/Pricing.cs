namespace PizzaOrder;

// Code is a stable, machine-readable reason returned with every error (problem+json "code").
sealed class OrderError(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}

interface IPromoRule
{
    string Name { get; }
    decimal? Discount(Promo promo, long subtotalCents);
}

sealed class PercentOff : IPromoRule
{
    public string Name => "percentOff";
    public decimal? Discount(Promo promo, long subtotalCents) => subtotalCents * promo.Value;
}

sealed class FixedOffOverMinimum : IPromoRule
{
    public string Name => "fixedOffOverMinimum";
    public decimal? Discount(Promo promo, long subtotalCents) =>
        subtotalCents > promo.MinimumCents ? promo.Value : null;
}

sealed class Pricing(Menu menu, IEnumerable<IPromoRule> promoRules)
{
    public const int MaxToppingPortions = 5;

    private readonly Dictionary<string, Size> sizes = Index(menu.Sizes, x => x.Code);
    private readonly Dictionary<string, ToppingCategory> categories = Index(menu.Categories, x => x.Code);
    private readonly Dictionary<string, Topping> toppings = Index(menu.Toppings, x => x.Code);
    private readonly Dictionary<string, Promo> promos = Index(menu.Promos, x => x.Code);
    private readonly Dictionary<string, IPromoRule> rules = Index(promoRules, x => x.Name);

    // Fail at startup on bad menu data instead of returning 500 when a customer first picks the bad item.
    public void Validate()
    {
        var problems = new List<string>();
        if (sizes.Count == 0)
            problems.Add("menu has no sizes");
        problems.AddRange(menu.Sizes.Where(s => s.PriceCents <= 0).Select(s => $"size '{s.Code}' needs a positive price"));
        problems.AddRange(menu.Categories.Where(c => c.Rate < 0).Select(c => $"category '{c.Code}' has a negative rate"));
        problems.AddRange(menu.Toppings.Where(t => !categories.ContainsKey(t.Category))
            .Select(t => $"topping '{t.Code}' uses unknown category '{t.Category}'"));
        problems.AddRange(menu.Promos.Where(p => !rules.ContainsKey(p.Rule))
            .Select(p => $"promo '{p.Code}' uses unknown rule '{p.Rule}'"));
        problems.AddRange(menu.Promos.Where(p => p.Value < 0).Select(p => $"promo '{p.Code}' has a negative value"));
        if (menu.TaxRate < 0)
            problems.Add("tax rate is negative");
        if (menu.MaxPizzasPerOrder <= 0)
            problems.Add("maxPizzasPerOrder must be positive");
        if (problems.Count > 0)
            throw new InvalidOperationException("Invalid menu.json: " + string.Join("; ", problems) + ".");
    }

    public Quote Calculate(OrderInput input)
    {
        if (input.Items is not { Length: > 0 } items)
            throw new OrderError(400, "invalid_order", "Add at least one pizza.");

        try
        {
            return Calculate(input, items);
        }
        catch (OverflowException)
        {
            throw new OrderError(400, "invalid_order", "The order or tip amount is too large.");
        }
    }

    private Quote Calculate(OrderInput input, LineItem[] items)
    {
        var lines = new List<LinePrice>();
        var descriptions = new List<string>();
        long pizzas = 0;
        foreach (var item in items)
        {
            if (item is null || item.Quantity <= 0)
                throw new OrderError(400, "invalid_order", "Each item needs a positive whole-number quantity.");
            pizzas += item.Quantity;
            if (pizzas > menu.MaxPizzasPerOrder)
                throw new OrderError(400, "invalid_order", $"An order can have at most {menu.MaxPizzasPerOrder} pizzas in total.");
            if (!sizes.TryGetValue(item.Size?.Trim() ?? "", out var size))
                throw new OrderError(400, "invalid_order", $"Unknown size: '{item.Size}'.");
            if (item.Toppings is { Length: > MaxToppingPortions })
                throw new OrderError(400, "invalid_order", $"A pizza can have at most {MaxToppingPortions} topping portions.");

            var names = new List<string>();
            var prices = new List<long>();
            foreach (var code in item.Toppings ?? [])
            {
                if (!toppings.TryGetValue(code?.Trim() ?? "", out var topping))
                    throw new OrderError(400, "invalid_order", $"Unknown topping: '{code}'.");
                names.Add(topping.Code);
                prices.Add(Cents(size.PriceCents * categories[topping.Category].Rate));
            }
            var lineTotal = checked((size.PriceCents + prices.Sum()) * item.Quantity);
            lines.Add(new(size.PriceCents, [.. prices], lineTotal));
            descriptions.Add($"{item.Quantity} x {size.Code}: {(names.Count == 0 ? "no toppings" : string.Join(", ", names))}");
        }

        var subtotal = lines.Sum(x => x.LineTotalCents);
        long discount = 0;
        string? warning = null;
        if (!string.IsNullOrWhiteSpace(input.PromoCode))
        {
            if (!promos.TryGetValue(input.PromoCode.Trim(), out var promo))
                throw new OrderError(400, "unknown_promo", "Unknown promo code. Enter one code or leave it blank.");
            var amount = rules[promo.Rule].Discount(promo, subtotal);
            if (amount is null)
                warning = $"{promo.Code} does not apply to this subtotal.";
            else
                discount = Math.Clamp(Cents(amount.Value), 0, subtotal);
        }
        var discounted = subtotal - discount;
        var tax = Cents(discounted * menu.TaxRate);
        var tip = input.Tip switch
        {
            null => 0,
            { Mode: "fixed", Value: >= 0 } t when decimal.Round(t.Value, 2) == t.Value => Cents(t.Value * 100),
            { Mode: "percent", Value: >= 0 } t => Cents(t.Value / 100 * discounted),
            _ => throw new OrderError(400, "invalid_tip", "Use a nonnegative dollar amount (whole cents) or percentage for the tip.")
        };
        return new([.. lines], subtotal, discount, tax, tip, checked(discounted + tax + tip),
            string.Join("\n", descriptions), warning);
    }

    private static long Cents(decimal value) => decimal.ToInt64(decimal.Round(value, 0, MidpointRounding.AwayFromZero));
    private static Dictionary<string, T> Index<T>(IEnumerable<T> values, Func<T, string> key) =>
        values.ToDictionary(key, StringComparer.OrdinalIgnoreCase);
}
