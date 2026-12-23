using System.Text.Json;

namespace PizzaOrder;

sealed record OrderSettings(TimeSpan StageDelay, TimeSpan RetryKeyLifetime);

sealed class OrderStore(Pricing pricing, OrderSettings settings, TimeProvider clock)
{
    private readonly Lock gate = new();
    private readonly Dictionary<Guid, Order> orders = [];

    // Retry keys are scoped to the client session and expire after RetryKeyLifetime.
    private readonly Dictionary<(string Session, string Key), (string Request, Guid OrderId)> submissions = [];
    private readonly Queue<((string Session, string Key) Id, DateTimeOffset ExpiresAt)> keyExpiry = new();

    // Kitchen queue: when each active order is due for its next stage, plus a submit sequence for FIFO ties.
    // Edits don't touch this, so an updated order keeps its place and timer.
    private readonly Dictionary<Guid, (DateTimeOffset Due, long Sequence)> kitchen = [];
    private long sequence;

    public (Order Order, bool Created) Submit(string session, string key, OrderInput input)
    {
        var request = JsonSerializer.Serialize(input);
        lock (gate)
        {
            var now = clock.GetUtcNow();
            ExpireKeys(now);
            if (submissions.TryGetValue((session, key), out var previous))
            {
                if (previous.Request != request)
                    throw new OrderError(422, "idempotency_key_reused",
                        "This idempotency key was already used for a different order in this session.");
                return (orders[previous.OrderId], false);
            }

            var quote = ConfirmPrice(input);
            var order = new Order(Guid.NewGuid(), "NotStarted", 1, input, quote);
            orders.Add(order.OrderId, order);
            submissions.Add((session, key), (request, order.OrderId));
            keyExpiry.Enqueue(((session, key), now + settings.RetryKeyLifetime));
            kitchen.Add(order.OrderId, (now + settings.StageDelay, sequence++));
            return (order, true);
        }
    }

    public Order Get(Guid id)
    {
        lock (gate)
            return Find(id);
    }

    public int Count
    {
        get
        {
            lock (gate)
                return orders.Count;
        }
    }

    public Order Update(Guid id, int version, OrderInput input)
    {
        lock (gate)
        {
            var order = Find(id);
            EnsureEditable(order);
            if (version != order.Version)
                throw new OrderError(412, "version_mismatch", "The order changed. Load the current order before editing again.");
            return orders[id] = order with { Input = input, Quote = ConfirmPrice(input), Version = order.Version + 1 };
        }
    }

    public Order Cancel(Guid id)
    {
        lock (gate)
        {
            var order = Find(id);
            if (order.Status == "Cancelled")
                return order;
            EnsureEditable(order);
            kitchen.Remove(id);
            return orders[id] = order with { Status = "Cancelled", Version = order.Version + 1 };
        }
    }

    // Moves every due order one stage forward, oldest first (FIFO).
    public void AdvanceDue()
    {
        lock (gate)
        {
            var now = clock.GetUtcNow();
            var due = kitchen.Where(entry => entry.Value.Due <= now)
                .OrderBy(entry => entry.Value.Due).ThenBy(entry => entry.Value.Sequence)
                .Select(entry => entry.Key).ToArray();
            foreach (var id in due)
            {
                var order = orders[id];
                var next = order.Status switch
                {
                    "NotStarted" => "Started",
                    "Started" => id.ToByteArray()[0] % 2 == 0 ? "ReadyForPickup" : "Delivered",
                    _ => throw new InvalidOperationException("Only active orders can be in the kitchen queue.")
                };
                orders[id] = order with { Status = next, Version = order.Version + 1 };
                if (next == "Started")
                    kitchen[id] = (now + settings.StageDelay, kitchen[id].Sequence);
                else
                    kitchen.Remove(id);
            }
        }
    }

    private void ExpireKeys(DateTimeOffset now)
    {
        while (keyExpiry.TryPeek(out var entry) && entry.ExpiresAt <= now)
        {
            keyExpiry.Dequeue();
            submissions.Remove(entry.Id);
        }
    }

    private Order Find(Guid id) => orders.TryGetValue(id, out var order) ? order :
        throw new OrderError(404, "order_not_found", "Order not found.");

    private static void EnsureEditable(Order order)
    {
        if (order.Status != "NotStarted")
            throw new OrderError(409, "order_not_editable",
                $"The order is {order.Status}; only NotStarted orders can be changed.");
    }

    private Quote ConfirmPrice(OrderInput input)
    {
        var quote = pricing.Calculate(input);
        if (input.ExpectedTotalCents is null)
            throw new OrderError(400, "missing_expected_total", "Send the displayed total as expectedTotalCents.");
        if (input.ExpectedTotalCents != quote.TotalCents)
            throw new OrderError(422, "price_changed", "The total changed. Get a new quote before confirming.");
        return quote;
    }
}

sealed class OrderProcessor(OrderStore store, TimeProvider clock) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
            store.AdvanceDue();
    }
}
