using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using PizzaOrder;

using var http = new HttpClient
{
    BaseAddress = new Uri(args.FirstOrDefault() ?? "http://localhost:5000"),
    Timeout = TimeSpan.FromSeconds(5)
};

var app = new OrderBuilder(http, Console.In, Console.Out);
await app.RunAsync();

sealed class OrderBuilder(HttpClient http, TextReader input, TextWriter output, TimeProvider? clock = null)
{
    // A session is the window to build and submit one order. The service remembers a retry key for 30 minutes
    // after the submit (Idempotency:KeyLifetimeMinutes), so the session must not be longer, and nothing is
    // resent once it has ended. That is what keeps a late retry from creating a duplicate order.
    private static readonly TimeSpan SessionLimit = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan SessionWarning = TimeSpan.FromMinutes(5);

    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private Menu? menu;
    private OrderInput draft = new([]);
    private Quote? quote;
    private Order? lastOrder;
    private bool editingOrder;
    private (string Key, OrderInput Input)? pendingSubmission;

    // Identifies this CLI session to the service; retry keys are only matched within the same session.
    private string sessionId = Guid.NewGuid().ToString();
    private long sessionStart;
    private bool sessionWarned;

    public async Task RunAsync()
    {
        try
        {
            menu = await Call<Menu>(HttpMethod.Get, "/menu");
        }
        catch (Exception error) when (IsExpected(error))
        {
            output.WriteLine($"Unable to connect to the order service: {error.Message}");
            return;
        }

        output.WriteLine("Welcome to Pizza Order.");
        while (true)
        {
            EnforceSession();
            ShowMainMenu();
            var choice = Read("Choose an option: ");
            if (choice is null or "0")
                return;
            if (EnforceSession())
                continue;

            try
            {
                if (pendingSubmission is not null && choice != "5")
                    throw new InvalidOperationException("The last submission may have succeeded. Retry checkout with the same order before making changes.");

                switch (choice)
                {
                    case "1":
                        await AddPizzaAsync();
                        break;
                    case "2":
                        await EditPizzaAsync();
                        break;
                    case "3":
                        await RemovePizzaAsync();
                        break;
                    case "4":
                        ShowQuote(includeDescription: true);
                        break;
                    case "5":
                        if (editingOrder)
                            await SaveOrderUpdateAsync();
                        else
                            await CheckoutAsync();
                        break;
                    case "6":
                        await ManageOrdersAsync();
                        break;
                    case "7" when editingOrder:
                        if (Confirm("Discard unsaved changes to this order?"))
                        {
                            ResetDraft();
                            output.WriteLine("Edit cancelled. The saved order is unchanged.");
                        }
                        break;
                    case "7" when draft.Items is { Length: > 0 }:
                        if (Confirm("Clear this draft?"))
                        {
                            ResetDraft();
                            output.WriteLine("Draft cleared.");
                        }
                        break;
                    default:
                        output.WriteLine("Choose one of the displayed options.");
                        break;
                }
            }
            catch (Exception error) when (IsExpected(error))
            {
                output.WriteLine($"Error: {error.Message}");
                if (pendingSubmission is not null)
                    output.WriteLine("Retry checkout to resend the same order with the same idempotency key.");
            }
        }
    }

    private void ShowMainMenu()
    {
        output.WriteLine();
        if (editingOrder)
            output.WriteLine($"Editing order {lastOrder!.OrderId} ({lastOrder.Status})");
        else if (draft.Items is { Length: > 0 })
            output.WriteLine("Building a new order");
        else if (lastOrder is not null)
            output.WriteLine($"Last order: {lastOrder.OrderId} ({lastOrder.Status})");

        output.WriteLine($"1. Add pizza (up to {menu!.MaxPizzasPerOrder} pizzas per order)");
        output.WriteLine("2. Edit a pizza");
        output.WriteLine("3. Remove a pizza");
        output.WriteLine("4. View order");
        output.WriteLine(editingOrder ? "5. Save order update" : "5. Checkout");
        output.WriteLine("6. Manage orders");
        if (editingOrder)
            output.WriteLine("7. Cancel edit (discard changes)");
        else if (draft.Items is { Length: > 0 })
            output.WriteLine("7. Clear draft and start over");
        output.WriteLine("0. Exit");
    }

    private void ResetDraft()
    {
        draft = new([]);
        quote = null;
        editingOrder = false;
    }

    private bool HasWork => draft.Items is { Length: > 0 } || pendingSubmission is not null;

    private void StartSession()
    {
        sessionId = Guid.NewGuid().ToString();
        sessionStart = time.GetTimestamp();
        sessionWarned = false;
    }

    // The clock only runs while there is a draft or an unconfirmed submit; an idle builder starts a fresh
    // session on its next input. Returns true when the session ended and the draft was cleared.
    private bool EnforceSession()
    {
        if (!HasWork)
        {
            StartSession();
            return false;
        }

        var remaining = SessionLimit - time.GetElapsedTime(sessionStart);
        if (remaining <= TimeSpan.Zero)
        {
            output.WriteLine();
            output.WriteLine(editingOrder
                ? "Your 30-minute session ended, so the unsaved edit was discarded. The saved order is unchanged."
                : "Your 30-minute session ended, so the draft was cleared. Start a new order any time.");
            if (pendingSubmission is not null)
                output.WriteLine("The last submission could not be confirmed and will not be resent.");
            ResetDraft();
            pendingSubmission = null;
            StartSession();
            return true;
        }

        if (remaining <= SessionWarning && !sessionWarned)
        {
            sessionWarned = true;
            output.WriteLine($"Your session ends in {Math.Ceiling(remaining.TotalMinutes)} min. Place your order before then or the draft will be cleared.");
        }
        return false;
    }

    private async Task AddPizzaAsync()
    {
        var room = menu!.MaxPizzasPerOrder - draft.Items!.Sum(x => x.Quantity);
        if (room <= 0)
        {
            output.WriteLine($"An order can have at most {menu.MaxPizzasPerOrder} pizzas in total. Edit or remove a pizza first.");
            return;
        }
        var size = await ChooseSizeAsync();
        if (size is null)
            return;
        var quantity = ReadQuantity(1, room);
        if (quantity is null)
            return;
        var toppings = ChooseToppings([]);
        if (toppings is null)
            return;

        await EditDraftAsync(draft with { Items = [.. draft.Items!, new LineItem(size, quantity.Value, toppings)] });
    }

    private async Task EditPizzaAsync()
    {
        if (draft.Items is not { Length: > 0 } items)
        {
            output.WriteLine("Add a pizza before editing.");
            return;
        }

        ShowLines();
        var selected = ReadIndex("Choose a pizza to edit: ", items.Length);
        if (selected is null)
            return;

        var itemIndex = selected.Value;
        var item = items[itemIndex];
        while (true)
        {
            output.WriteLine($"Editing {item.Quantity} x {item.Size} ({FormatToppings(item.Toppings)}):");
            output.WriteLine("1. Change size");
            output.WriteLine("2. Change quantity");
            output.WriteLine("3. Change toppings");
            output.WriteLine("0. Done");
            var choice = Read("Choose an option: ");
            if (choice is null or "0")
                return;

            LineItem changed;
            switch (choice)
            {
                case "1":
                    var size = await ChooseSizeAsync(item.Size);
                    if (size is null)
                        continue;
                    changed = item with { Size = size };
                    break;
                case "2":
                    var quantity = ReadQuantity(item.Quantity, menu!.MaxPizzasPerOrder - items.Sum(x => x.Quantity) + item.Quantity);
                    if (quantity is null)
                        continue;
                    changed = item with { Quantity = quantity.Value };
                    break;
                case "3":
                    var toppings = ChooseToppings(item.Toppings ?? []);
                    if (toppings is null)
                        continue;
                    changed = item with { Toppings = toppings };
                    break;
                default:
                    output.WriteLine("Choose one of the displayed options.");
                    continue;
            }

            var updated = items.ToArray();
            updated[itemIndex] = changed;
            await EditDraftAsync(draft with { Items = updated });
            items = draft.Items!;
            item = items[itemIndex];
        }
    }

    private async Task RemovePizzaAsync()
    {
        if (draft.Items is not { Length: > 0 } items)
        {
            output.WriteLine("There are no pizzas to remove.");
            return;
        }
        ShowLines();
        var index = ReadIndex("Choose a pizza to remove: ", items.Length);
        if (index is null)
            return;
        if (!Confirm("Remove this pizza?"))
            return;
        await EditDraftAsync(draft with { Items = items.Where((_, i) => i != index.Value).ToArray() });
    }

    private Task<string?> ChooseSizeAsync(string? current = null)
    {
        var sizes = menu!.Sizes;
        output.WriteLine("Pizza sizes:");
        for (var i = 0; i < sizes.Length; i++)
            output.WriteLine($"{i + 1}. {sizes[i].Code} ({Money(sizes[i].PriceCents)})");
        if (current is not null)
            output.WriteLine($"Current: {current}");
        while (true)
        {
            var answer = Read(current is null
                ? "Choose a size number (0 to go back): "
                : "Choose a size number (Enter to keep current, 0 to go back): ");
            if (answer is null or "0")
                return Task.FromResult<string?>(null);
            if (answer.Length == 0 && current is not null)
                return Task.FromResult<string?>(current);
            if (int.TryParse(answer, out var index) && index > 0 && index <= sizes.Length)
                return Task.FromResult<string?>(sizes[index - 1].Code);
            output.WriteLine($"Choose a number from 1 to {sizes.Length}.");
        }
    }

    private int? ReadQuantity(int current, int limit)
    {
        while (true)
        {
            var answer = Read($"Quantity (current/default {current}, 0 to go back): ");
            if (answer is null or "0")
                return null;
            if (answer.Length == 0)
                return current;
            if (!int.TryParse(answer, NumberStyles.None, CultureInfo.InvariantCulture, out var quantity) || quantity <= 0)
                output.WriteLine("Enter a positive whole number.");
            else if (quantity > limit)
                output.WriteLine($"An order can have at most {menu!.MaxPizzasPerOrder} pizzas in total; choose 1 to {limit}.");
            else
                return quantity;
        }
    }

    private string[]? ChooseToppings(string[] selected)
    {
        var options = new List<string>();
        foreach (var category in menu!.Categories)
        {
            output.WriteLine($"{category.Code} toppings ({category.Rate:P0} of base price):");
            foreach (var topping in menu.Toppings.Where(t => t.Category.Equals(category.Code, StringComparison.OrdinalIgnoreCase)))
            {
                options.Add(topping.Code);
                var marker = selected.Contains(topping.Code, StringComparer.OrdinalIgnoreCase) ? " [selected]" : "";
                output.WriteLine($"{options.Count}. {topping.Code}{marker}");
            }
        }

        output.WriteLine("Enter up to 5 topping portions separated by commas (repeats allowed); Enter keeps current (none on a new pizza); type 'none' to clear, or 0 to go back.");
        while (true)
        {
            var answer = Read("Toppings: ");
            if (answer is null or "0")
                return null;
            if (answer.Length == 0)
                return selected;
            if (answer.Equals("none", StringComparison.OrdinalIgnoreCase))
                return [];

            var indexes = answer.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (indexes.Length == 0 || indexes.Any(x => !int.TryParse(x, out var n) || n < 1 || n > options.Count))
            {
                output.WriteLine($"Choose topping numbers from 1 to {options.Count}, separated by commas.");
                continue;
            }
            if (indexes.Length > 5)
            {
                output.WriteLine("Choose at most 5 topping portions.");
                continue;
            }
            var numbers = indexes.Select(int.Parse).ToArray();
            return numbers.Select(n => options[n - 1]).ToArray();
        }
    }

    private async Task CheckoutAsync()
    {
        if (draft.Items is not { Length: > 0 })
        {
            output.WriteLine("Add at least one pizza before checkout.");
            return;
        }

        if (pendingSubmission is null)
        {
            // Checkout steps: promo -> tip -> review. "Back" moves one step; leaving keeps the draft.
            var step = 0;
            while (step < 3)
            {
                switch (step)
                {
                    case 0:
                        if (!await ChoosePromoAsync())
                        {
                            output.WriteLine("Back to the order menu. Your draft is kept.");
                            return;
                        }
                        step = 1;
                        break;
                    case 1:
                        step = await ChooseTipAsync() ? 2 : 0;
                        break;
                    case 2:
                        ShowQuote(includeDescription: true);
                        output.WriteLine("1. Place order");
                        output.WriteLine("2. Change promo or tip");
                        output.WriteLine("0. Back to edit pizzas (draft is kept)");
                        var choice = Read("Choose an option: ");
                        if (choice is null or "0")
                            return;
                        if (choice == "2")
                            step = 0;
                        else if (choice == "1")
                            step = 3;
                        else
                            output.WriteLine("Choose one of the displayed options.");
                        break;
                }
            }
        }
        else
        {
            ShowQuote(includeDescription: true);
            if (!Confirm("Retry placing this same order?"))
                return;
        }

        if (EnforceSession())
            return;

        pendingSubmission ??= (Guid.NewGuid().ToString(), ConfirmedInput());
        try
        {
            var order = await Call<Order>(HttpMethod.Post, "/orders", pendingSubmission.Value.Input,
                ("Session-Id", sessionId), ("Idempotency-Key", pendingSubmission.Value.Key));
            pendingSubmission = null;
            lastOrder = order;
            ResetDraft();
            output.WriteLine();
            output.WriteLine("Order placed.");
            ShowOrder(order);
            output.WriteLine("Use Manage orders to check status, edit, or cancel while it is NotStarted.");
        }
        catch (ApiError error) when (error.Status is >= 400 and < 500 and not 408)
        {
            pendingSubmission = null;
            if (error.Code == "price_changed")
                await RefreshQuoteAsync();
            throw;
        }
    }

    // Returns false when the customer goes back.
    private async Task<bool> ChoosePromoAsync()
    {
        output.WriteLine("Available promos: " + string.Join(", ", menu!.Promos.Select(DescribePromo)));
        if (draft.PromoCode is not null)
            output.WriteLine($"Current promo: {draft.PromoCode}");
        while (true)
        {
            var current = draft.PromoCode;
            var code = Read(current is null
                ? "Promo code (Enter to skip, 0 to go back): "
                : $"Promo code (Enter to keep {current}, 'none' to remove, 0 to go back): ");
            if (code is null or "0")
                return false;
            var next = code.Length == 0 ? current : code.Equals("none", StringComparison.OrdinalIgnoreCase) ? null : code;
            try
            {
                var candidate = draft with { PromoCode = next };
                var candidateQuote = await Call<Quote>(HttpMethod.Post, "/quotes", candidate);
                if (candidateQuote.Warning is not null)
                {
                    output.WriteLine($"{candidateQuote.Warning} Enter another code, or 'none' to continue without one.");
                    continue;
                }
                draft = candidate;
                quote = candidateQuote;
                ShowQuote(includeDescription: false);
                return true;
            }
            catch (ApiError error) when (error.Code == "unknown_promo")
            {
                output.WriteLine($"{error.Message} Enter another code, or 'none' to continue without one.");
            }
        }
    }

    // Returns false when the customer goes back.
    private async Task<bool> ChooseTipAsync()
    {
        output.WriteLine("Choose a tip:");
        output.WriteLine("1. No tip (default)");
        output.WriteLine("2. 15%");
        output.WriteLine("3. 20%");
        output.WriteLine("4. Custom amount or percentage");
        output.WriteLine("0. Back to promo");
        while (true)
        {
            var choice = Read("Choose an option [1]: ");
            if (choice is null or "0")
                return false;
            Tip? tip = choice switch
            {
                "" or "1" => null,
                "2" => new Tip("percent", 15),
                "3" => new Tip("percent", 20),
                "4" => ReadCustomTip(),
                _ => null
            };
            if (choice is not ("" or "1" or "2" or "3" or "4"))
            {
                output.WriteLine("Choose one of the displayed options.");
                continue;
            }
            if (choice == "4" && tip is null)
                continue;
            await EditDraftAsync(draft with { Tip = tip });
            return true;
        }
    }

    private Tip? ReadCustomTip()
    {
        while (true)
        {
            var answer = Read("Custom tip (for example 3.50 or 15%; Enter to go back): ");
            if (answer is null or "")
                return null;
            var isPercent = answer.EndsWith('%');
            var number = isPercent ? answer[..^1] : answer.TrimStart('$');
            if (decimal.TryParse(number, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
                && value >= 0
                && (isPercent || decimal.Round(value, 2) == value))
                return new(isPercent ? "percent" : "fixed", value);
            output.WriteLine("Enter a nonnegative amount in whole cents or a percentage.");
        }
    }

    private async Task ManageOrdersAsync()
    {
        while (true)
        {
            output.WriteLine("1. Check last order status");
            output.WriteLine("2. Load an order to edit");
            output.WriteLine("3. Cancel an order");
            output.WriteLine("0. Back");
            var choice = Read("Choose an option: ");
            if (choice is null or "0")
                return;
            switch (choice)
            {
                case "1":
                    if (lastOrder is null)
                    {
                        output.WriteLine("No order has been placed in this session.");
                        break;
                    }
                    lastOrder = await Call<Order>(HttpMethod.Get, $"/orders/{lastOrder.OrderId}");
                    ShowOrder(lastOrder);
                    break;
                case "2":
                    if ((editingOrder || draft.Items is { Length: > 0 }) && !Confirm("Discard the current draft or unsaved edit?"))
                        break;
                    var id = Read("Order ID: ");
                    if (id is null)
                        break;
                    var loaded = await Call<Order>(HttpMethod.Get, OrderPath(id));
                    if (loaded.Status != "NotStarted")
                    {
                        ShowOrder(loaded);
                        output.WriteLine("Only NotStarted orders can be edited.");
                        break;
                    }
                    lastOrder = loaded;
                    draft = loaded.Input with { ExpectedTotalCents = null };
                    quote = await Call<Quote>(HttpMethod.Post, "/quotes", draft);
                    editingOrder = true;
                    ShowQuote(includeDescription: true);
                    output.WriteLine("Use the main menu to edit, then Save order update, or Cancel edit to discard.");
                    return;
                case "3":
                    var cancelId = lastOrder is null
                        ? Read("Order ID to cancel: ")
                        : Read($"Order ID to cancel (Enter for {lastOrder.OrderId}): ");
                    if (cancelId is null)
                        break;
                    if (cancelId.Length == 0 && lastOrder is not null)
                        cancelId = lastOrder.OrderId.ToString();
                    var cancelled = await Call<Order>(HttpMethod.Post, $"{OrderPath(cancelId)}/cancel");
                    if (lastOrder?.OrderId == cancelled.OrderId)
                        lastOrder = cancelled;
                    ShowOrder(cancelled);
                    break;
                default:
                    output.WriteLine("Choose one of the displayed options.");
                    break;
            }
        }
    }

    private async Task SaveOrderUpdateAsync()
    {
        if (lastOrder is null || quote is null)
            throw new InvalidOperationException("Load an order and keep at least one pizza before saving an update.");
        try
        {
            lastOrder = await Call<Order>(HttpMethod.Put, $"/orders/{lastOrder.OrderId}", ConfirmedInput(),
                ("If-Match", $"\"{lastOrder.Version}\""));
        }
        catch (ApiError error) when (error.Code == "price_changed")
        {
            await RefreshQuoteAsync();
            throw;
        }
        ResetDraft();
        output.WriteLine("Order updated.");
        ShowOrder(lastOrder);
    }

    private async Task EditDraftAsync(OrderInput candidate)
    {
        var nextQuote = candidate.Items is { Length: > 0 }
            ? await Call<Quote>(HttpMethod.Post, "/quotes", candidate)
            : null;
        draft = candidate;
        quote = nextQuote;
        ShowQuote(includeDescription: false);
    }

    private async Task RefreshQuoteAsync()
    {
        quote = await Call<Quote>(HttpMethod.Post, "/quotes", draft);
        ShowQuote(includeDescription: true);
    }

    private OrderInput ConfirmedInput() => quote is not null
        ? draft with { ExpectedTotalCents = quote.TotalCents }
        : throw new InvalidOperationException("Add and price at least one pizza first.");

    private void ShowQuote(bool includeDescription)
    {
        if (quote is null)
        {
            output.WriteLine("No pizzas in this order. Total: $0.00");
            return;
        }
        if (includeDescription)
        {
            output.WriteLine("Order:");
            var number = 1;
            foreach (var description in quote.Description.Split('\n'))
                output.WriteLine($"  {number++}. {description}");
        }
        output.WriteLine($"Subtotal {Money(quote.SubtotalCents)} | Discount {Money(quote.DiscountCents)} | "
            + $"Tax {Money(quote.TaxCents)} | Tip {Money(quote.TipCents)} | Total {Money(quote.TotalCents)}");
        if (quote.Warning is not null)
            output.WriteLine($"Note: {quote.Warning}");
    }

    private void ShowLines()
    {
        for (var i = 0; i < draft.Items!.Length; i++)
        {
            var item = draft.Items[i];
            output.WriteLine($"{i + 1}. {item.Quantity} x {item.Size}: {FormatToppings(item.Toppings)}");
        }
    }

    private static string FormatToppings(string[]? toppings) =>
        toppings is not { Length: > 0 } ? "no toppings" : string.Join(", ", toppings);

    private string DescribePromo(Promo promo) => promo.Rule switch
    {
        "percentOff" => $"{promo.Code} ({promo.Value:P0} off)",
        "fixedOffOverMinimum" => $"{promo.Code} ({Money(decimal.ToInt64(promo.Value))} off orders over {Money(promo.MinimumCents ?? 0)})",
        _ => promo.Code
    };

    private async Task<T> Call<T>(HttpMethod method, string path, object? body = null, params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        foreach (var (name, value) in headers)
            request.Headers.Add(name, value);
        using var response = await http.SendAsync(request);
        if (!response.IsSuccessStatusCode)
        {
            var message = response.ReasonPhrase ?? "Request failed";
            string? code = null;
            if (response.Content.Headers.ContentType?.MediaType == "application/problem+json")
            {
                var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
                if (problem.TryGetProperty("detail", out var detail))
                    message = detail.GetString() ?? message;
                if (problem.TryGetProperty("code", out var codeElement))
                    code = codeElement.GetString();
            }
            throw new ApiError((int)response.StatusCode, code, message);
        }
        return await response.Content.ReadFromJsonAsync<T>() ?? throw new JsonException("Empty service response.");
    }

    private int? ReadIndex(string prompt, int count)
    {
        while (true)
        {
            var answer = Read(prompt);
            if (answer is null or "0")
                return null;
            if (int.TryParse(answer, out var number) && number > 0 && number <= count)
                return number - 1;
            output.WriteLine($"Choose a number from 1 to {count}, or 0 to go back.");
        }
    }

    private bool Confirm(string prompt)
    {
        var answer = Read($"{prompt} (y/N): ");
        return answer is not null && answer.Equals("y", StringComparison.OrdinalIgnoreCase);
    }

    private string? Read(string prompt)
    {
        output.Write(prompt);
        return input.ReadLine()?.Trim();
    }

    private static string OrderPath(string text) => Guid.TryParse(text, out var id)
        ? $"/orders/{id}"
        : throw new FormatException("Enter a valid order ID.");

    private static string Money(long cents) => FormattableString.Invariant($"${cents / 100m:F2}");

    private static string Money(decimal cents) => FormattableString.Invariant($"${cents / 100m:F2}");

    private void ShowOrder(Order order) =>
        output.WriteLine($"{order.OrderId}: {order.Status} (version {order.Version}), total {Money(order.Quote.TotalCents)}");

    private static bool IsExpected(Exception error) =>
        error is ApiError or HttpRequestException or TaskCanceledException or FormatException or
            InvalidOperationException or JsonException;
}

sealed class ApiError(int status, string? code, string message) : Exception($"{status}: {message}")
{
    public int Status { get; } = status;
    public string? Code { get; } = code;
}
