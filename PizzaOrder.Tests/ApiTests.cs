using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using static PizzaOrder.Tests.TestData;

namespace PizzaOrder.Tests;

// API integration tests over HTTP (in-process host): every error code (I9), request/response contract,
// total shown = total charged end to end (I1), and parallel customers (N-1, N-6).
public class ApiTests
{
    private static readonly object SmallOnions = new { items = new[] { new { size = "small", quantity = 1, toppings = new[] { "onions" } } } };

    private static HttpRequestMessage Request(HttpMethod method, string path, object? body = null, params (string, string)[] headers)
    {
        var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
        foreach (var (name, value) in headers)
            request.Headers.TryAddWithoutValidation(name, value);
        return request;
    }

    private static object WithTotal(long total) => new
    {
        items = new[] { new { size = "small", quantity = 1, toppings = new[] { "onions" } } },
        expectedTotalCents = total,
    };

    private static async Task AssertProblem(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(code, problem.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(problem.GetProperty("detail").GetString()));
    }

    private static async Task<Order> Submit(HttpClient client, object body, string session = "s", string key = "k")
    {
        var response = await client.SendAsync(Request(HttpMethod.Post, "/orders", body, ("Session-Id", session), ("Idempotency-Key", key)));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<Order>())!;
    }

    [Fact]
    public async Task Quote_then_submit_charges_exactly_the_total_shown()
    {
        using var factory = new ServiceFactory();
        var client = factory.CreateClient();
        var draft = new { items = new[] { new { size = "large", quantity = 2, toppings = new[] { "pepperoni", "bacon" } } }, promoCode = "SAVE5", tip = new { mode = "percent", value = 15 } };

        var quote = (await (await client.PostAsJsonAsync("/quotes", draft)).Content.ReadFromJsonAsync<Quote>())!;
        var response = await client.SendAsync(Request(HttpMethod.Post, "/orders",
            new { draft.items, draft.promoCode, draft.tip, expectedTotalCents = quote.TotalCents }, ("Session-Id", "s"), ("Idempotency-Key", "k")));
        var order = (await response.Content.ReadFromJsonAsync<Order>())!;
        var stored = (await client.GetFromJsonAsync<Order>($"/orders/{order.OrderId}"))!;

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal($"/orders/{order.OrderId}", response.Headers.Location?.OriginalString);
        Assert.Equal(2862, quote.TotalCents);
        Assert.Equal(("NotStarted", 1, 2862L), (stored.Status, stored.Version, stored.Quote.TotalCents));
    }

    [Fact]
    public async Task Retried_submit_returns_200_with_the_same_order()
    {
        using var factory = new ServiceFactory();
        var client = factory.CreateClient();
        var first = await Submit(client, WithTotal(575));

        var retry = await client.SendAsync(Request(HttpMethod.Post, "/orders", WithTotal(575), ("Session-Id", "s"), ("Idempotency-Key", "k")));

        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal(first.OrderId, (await retry.Content.ReadFromJsonAsync<Order>())!.OrderId);
        Assert.Equal(1, factory.Store.Count);
    }

    [Fact]
    public async Task Every_error_code_is_returned_as_problem_json()
    {
        using var factory = new ServiceFactory();
        var client = factory.CreateClient();
        var started = await Submit(client, WithTotal(575), key: "started");
        factory.AdvanceKitchen(Stage);
        Assert.Equal("Started", factory.Store.Get(started.OrderId).Status);
        var fresh = await Submit(client, WithTotal(575), key: "fresh");
        var largePlain = new { items = new[] { new { size = "large", quantity = 1 } }, expectedTotalCents = 1278L };

        await AssertProblem(await client.PostAsJsonAsync("/quotes", new { items = Array.Empty<object>() }), HttpStatusCode.BadRequest, "invalid_order");
        await AssertProblem(await client.PostAsJsonAsync("/quotes", new { items = new[] { new { size = "small", quantity = 1 } }, tip = new { mode = "fixed", value = -1 } }), HttpStatusCode.BadRequest, "invalid_tip");
        await AssertProblem(await client.PostAsJsonAsync("/quotes", new { items = new[] { new { size = "small", quantity = 1 } }, promoCode = "FREEPIZZA" }), HttpStatusCode.BadRequest, "unknown_promo");
        await AssertProblem(await client.SendAsync(Request(HttpMethod.Post, "/orders", WithTotal(575), ("Idempotency-Key", "x"))), HttpStatusCode.BadRequest, "missing_session_id");
        await AssertProblem(await client.SendAsync(Request(HttpMethod.Post, "/orders", WithTotal(575), ("Session-Id", "s"))), HttpStatusCode.BadRequest, "missing_idempotency_key");
        await AssertProblem(await client.SendAsync(Request(HttpMethod.Post, "/orders", SmallOnions, ("Session-Id", "s"), ("Idempotency-Key", "y"))), HttpStatusCode.BadRequest, "missing_expected_total");
        await AssertProblem(await client.SendAsync(Request(HttpMethod.Put, $"/orders/{fresh.OrderId}", WithTotal(575), ("If-Match", "1"))), HttpStatusCode.BadRequest, "invalid_if_match");
        await AssertProblem(await client.GetAsync($"/orders/{Guid.NewGuid()}"), HttpStatusCode.NotFound, "order_not_found");
        await AssertProblem(await client.SendAsync(Request(HttpMethod.Post, $"/orders/{started.OrderId}/cancel")), HttpStatusCode.Conflict, "order_not_editable");
        await AssertProblem(await client.SendAsync(Request(HttpMethod.Put, $"/orders/{fresh.OrderId}", WithTotal(575), ("If-Match", "\"9\""))), HttpStatusCode.PreconditionFailed, "version_mismatch");
        await AssertProblem(await client.SendAsync(Request(HttpMethod.Post, "/orders", WithTotal(1), ("Session-Id", "s"), ("Idempotency-Key", "z"))), (HttpStatusCode)422, "price_changed");
        await AssertProblem(await client.SendAsync(Request(HttpMethod.Post, "/orders", largePlain, ("Session-Id", "s"), ("Idempotency-Key", "fresh"))), (HttpStatusCode)422, "idempotency_key_reused");
    }

    [Fact]
    public async Task Menu_publishes_the_pizza_cap_and_quotes_over_it_are_rejected()
    {
        using var factory = new ServiceFactory();
        var client = factory.CreateClient();
        var ten = new { items = new[] { new { size = "small", quantity = 5 }, new { size = "large", quantity = 5 } } };
        var eleven = new { items = new[] { new { size = "small", quantity = 5 }, new { size = "large", quantity = 6 } } };

        var menu = await client.GetFromJsonAsync<JsonElement>("/menu");

        Assert.Equal(10, menu.GetProperty("maxPizzasPerOrder").GetInt32());
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/quotes", ten)).StatusCode);
        await AssertProblem(await client.PostAsJsonAsync("/quotes", eleven), HttpStatusCode.BadRequest, "invalid_order");
        await AssertProblem(await client.SendAsync(Request(HttpMethod.Post, "/orders", new { eleven.items, expectedTotalCents = 5000L },
            ("Session-Id", "s"), ("Idempotency-Key", "k"))), HttpStatusCode.BadRequest, "invalid_order");
        Assert.Equal(0, factory.Store.Count);
    }

    [Fact]
    public async Task Malformed_json_is_a_400_never_a_500()
    {
        using var factory = new ServiceFactory();
        var client = factory.CreateClient();

        var response = await client.PostAsync("/quotes", new StringContent("{not json", Encoding.UTF8, "application/json"));

        await AssertProblem(response, HttpStatusCode.BadRequest, "invalid_request");
        Assert.Equal(0, factory.Store.Count);
    }

    [Fact]
    public async Task The_kitchen_worker_moves_submitted_orders_on_its_own()
    {
        using var factory = new ServiceFactory(keepKitchenWorker: true);
        var client = factory.CreateClient();
        var order = await Submit(client, WithTotal(575));

        var status = "NotStarted";
        for (var i = 0; i < 100 && status == "NotStarted"; i++)
        {
            factory.Clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(20);
            status = (await client.GetFromJsonAsync<Order>($"/orders/{order.OrderId}"))!.Status;
        }

        Assert.Equal("Started", status);
    }

    [Fact]
    public async Task One_hundred_customers_submitting_at_once_each_get_their_own_correct_order()
    {
        using var factory = new ServiceFactory();
        var client = factory.CreateClient();

        var orders = await Task.WhenAll(Enumerable.Range(1, 100).Select(i => Submit(client,
            new { items = new[] { new { size = "small", quantity = i % 10 + 1 } }, expectedTotalCents = Pricing().Calculate(Order(Pizza("small", i % 10 + 1))).TotalCents },
            session: $"customer-{i}", key: "same-key")));

        Assert.Equal(100, orders.Select(o => o.OrderId).Distinct().Count());
        Assert.All(orders, o => Assert.Equal(Pricing().Calculate(Order(Pizza("small", o.Input.Items![0].Quantity))).TotalCents, o.Quote.TotalCents));
        Assert.Equal(100, factory.Store.Count);
    }

    [Fact]
    public async Task Parallel_quotes_for_different_drafts_never_mix_up_answers()
    {
        using var factory = new ServiceFactory();
        var client = factory.CreateClient();
        var drafts = Enumerable.Range(1, 50).Select(i => Order(Pizza(i % 2 == 0 ? "large" : "small", i % 10 + 1, "bacon"))).ToArray();

        var quotes = await Task.WhenAll(drafts.Select(async d => (await (await client.PostAsJsonAsync("/quotes", d)).Content.ReadFromJsonAsync<Quote>())!));

        for (var i = 0; i < drafts.Length; i++)
            Assert.Equal(Pricing().Calculate(drafts[i]).TotalCents, quotes[i].TotalCents);
    }
}
