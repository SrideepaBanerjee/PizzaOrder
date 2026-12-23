extern alias cli;

using static PizzaOrder.Tests.TestData;
using CliBuilder = cli::OrderBuilder;

namespace PizzaOrder.Tests;

// CLI tests: the real Order Builder driven by scripted input against the in-process service.
// Main menu: 1 add, 2 edit, 3 remove, 4 view, 5 checkout, 6 manage, 7 cancel edit / clear draft, 0 exit.
// Toppings: 1 pepperoni ... 4 onions ... 7 bacon ... 12 pineapple.
public class CliTests
{
    private static async Task<string> Run(HttpClient client, params string[] script)
    {
        var output = new StringWriter();
        await new CliBuilder(client, new StringReader(string.Join("\n", script) + "\n"), output).RunAsync();
        return output.ToString();
    }

    [Fact]
    public async Task Guided_checkout_charges_exactly_the_total_shown()
    {
        using var factory = new ServiceFactory();

        var output = await Run(factory.CreateClient(), "1", "3", "2", "1,7", "5", "SAVE5", "2", "1", "0");

        Assert.Contains("Total $28.62", output);
        Assert.Contains("Order placed.", output);
        Assert.Equal(1, factory.Store.Count);
        var id = Guid.Parse(output.Split("Order placed.")[1].Trim()[..36]);
        Assert.Equal(2862, factory.Store.Get(id).Quote.TotalCents);
    }

    [Fact]
    public async Task Invalid_input_at_each_prompt_asks_again_without_changing_the_draft()
    {
        using var factory = new ServiceFactory();

        var output = await Run(factory.CreateClient(),
            "9", "1", "abc", "1", "-1", "x", "", "1,1,1,1,1,1", "13", "4", "4", "0");

        Assert.Contains("Choose one of the displayed options.", output);
        Assert.Contains("Choose a number from 1 to 3.", output);
        Assert.Contains("Enter a positive whole number.", output);
        Assert.Contains("Choose at most 5 topping portions.", output);
        Assert.Contains("Choose topping numbers from 1 to 12", output);
        Assert.Contains("1 x small: onions", output);
        Assert.Equal(0, factory.Store.Count);
    }

    [Fact]
    public async Task Unknown_and_ineligible_promos_are_explained_and_not_applied()
    {
        using var factory = new ServiceFactory();

        var output = await Run(factory.CreateClient(), "1", "1", "", "", "5", "FREEPIZZA", "SAVE5", "none", "", "1", "0");

        Assert.Contains("Unknown promo code", output);
        Assert.Contains("SAVE5 does not apply", output);
        Assert.Contains("Order placed.", output);
        var id = Guid.Parse(output.Split("Order placed.")[1].Trim()[..36]);
        var order = factory.Store.Get(id);
        Assert.Null(order.Input.PromoCode);
        Assert.Equal(533, order.Quote.TotalCents);
    }

    [Fact]
    public async Task Going_back_from_any_checkout_step_keeps_the_draft_and_places_one_order()
    {
        using var factory = new ServiceFactory();

        var output = await Run(factory.CreateClient(),
            "1", "3", "2", "1,7",
            "5", "SAVE5", "0", "", "2", "0",
            "1", "1", "", "",
            "5", "", "2", "1", "0");

        Assert.Contains("Total $34.70", output);
        Assert.Equal(1, factory.Store.Count);
    }

    [Fact]
    public async Task Cancel_edit_discards_changes_and_leaves_the_saved_order_untouched()
    {
        using var factory = new ServiceFactory();
        var (order, _) = factory.Store.Submit("other", "k", Confirmed(Order(Pizza("small", 1, "onions"))));

        var output = await Run(factory.CreateClient(), "6", "2", order.OrderId.ToString(), "1", "3", "", "", "7", "y", "4", "0");

        Assert.Contains("Edit cancelled. The saved order is unchanged.", output);
        Assert.Contains("No pizzas in this order", output);
        Assert.Equal((1, 575L), (factory.Store.Get(order.OrderId).Version, factory.Store.Get(order.OrderId).Quote.TotalCents));
    }

    [Fact]
    public async Task Saving_an_edit_updates_the_order_at_the_total_shown()
    {
        using var factory = new ServiceFactory();
        var (order, _) = factory.Store.Submit("other", "k", Confirmed(Order(Pizza("small", 1, "onions"))));

        var output = await Run(factory.CreateClient(), "6", "2", order.OrderId.ToString(), "1", "1", "", "", "5", "0");

        Assert.Contains("Order updated.", output);
        Assert.Equal((2, 1108L), (factory.Store.Get(order.OrderId).Version, factory.Store.Get(order.OrderId).Quote.TotalCents));
    }

    [Fact]
    public async Task A_lost_submit_response_is_retried_safely_and_creates_exactly_one_order()
    {
        using var factory = new ServiceFactory();
        var lossy = new LoseFirstSubmitResponse();

        var output = await Run(factory.CreateDefaultClient(lossy),
            "1", "1", "", "4",
            "5", "", "", "1",
            "1",
            "5", "y", "0");

        Assert.Contains("may have succeeded", output);
        Assert.Contains("Order placed.", output);
        Assert.Equal(2, lossy.Submits.Count);
        Assert.Single(lossy.Submits.Distinct());
        Assert.Equal(1, factory.Store.Count);
    }

    [Fact]
    public async Task Service_down_at_startup_gives_a_clear_message()
    {
        var output = await Run(new HttpClient(new AlwaysDown()) { BaseAddress = new Uri("http://localhost") }, "0");

        Assert.Contains("Unable to connect to the order service", output);
    }

    // Lets the first POST /orders reach the service, then drops its response, like a network timeout.
    private sealed class LoseFirstSubmitResponse : DelegatingHandler
    {
        public List<string> Submits { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var isSubmit = request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/orders";
            if (isSubmit)
                Submits.Add(request.Headers.GetValues("Session-Id").Single() + "|" + request.Headers.GetValues("Idempotency-Key").Single());
            var response = await base.SendAsync(request, cancellationToken);
            if (isSubmit && Submits.Count == 1)
            {
                response.Dispose();
                throw new HttpRequestException("Simulated lost response.");
            }
            return response;
        }
    }

    private sealed class AlwaysDown : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("Connection refused.");
    }
}
