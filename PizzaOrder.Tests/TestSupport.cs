using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;

namespace PizzaOrder.Tests;

static class TestData
{
    public static readonly DateTimeOffset Start = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    public static readonly TimeSpan Stage = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan KeyLifetime = TimeSpan.FromMinutes(30);

    public static readonly Menu ShippedMenu = JsonSerializer.Deserialize<Menu>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "menu.json")),
        new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    public static Pricing Pricing(Menu? menu = null) => new(menu ?? ShippedMenu, [new PercentOff(), new FixedOffOverMinimum()]);

    public static LineItem Pizza(string size, int quantity = 1, params string[] toppings) => new(size, quantity, toppings);

    public static OrderInput Order(params LineItem[] items) => new(items);

    public static OrderInput Confirmed(OrderInput input) =>
        input with { ExpectedTotalCents = Pricing().Calculate(input).TotalCents };

    public static (OrderStore Store, FakeTimeProvider Clock) NewStore()
    {
        var clock = new FakeTimeProvider(Start);
        return (new OrderStore(Pricing(), new OrderSettings(Stage, KeyLifetime), clock), clock);
    }
}

// Hosts the real service in memory with a fake clock. The kitchen worker is removed by default so tests
// move orders through the kitchen explicitly and deterministically.
sealed class ServiceFactory(bool keepKitchenWorker = false) : WebApplicationFactory<Program>
{
    public FakeTimeProvider Clock { get; } = new(TestData.Start);

    public OrderStore Store => Services.GetRequiredService<OrderStore>();

    public void AdvanceKitchen(TimeSpan by)
    {
        Clock.Advance(by);
        Store.AdvanceDue();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder) =>
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(Clock);
            services.RemoveAll<OrderSettings>();
            services.AddSingleton(new OrderSettings(TestData.Stage, TestData.KeyLifetime));
            if (!keepKitchenWorker)
            {
                foreach (var worker in services.Where(d => d.ImplementationType == typeof(OrderProcessor)).ToList())
                    services.Remove(worker);
            }
        });
}
