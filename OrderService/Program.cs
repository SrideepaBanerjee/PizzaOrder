using System.Globalization;
using System.Text.Json;
using PizzaOrder;

var builder = WebApplication.CreateBuilder(args);
var menu = JsonSerializer.Deserialize<Menu>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "menu.json")),
    new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? throw new InvalidOperationException("Missing menu data.");
var settings = new OrderSettings(
    TimeSpan.FromSeconds(builder.Configuration.GetValue("Kitchen:StageSeconds", 30)),
    TimeSpan.FromMinutes(builder.Configuration.GetValue("Idempotency:KeyLifetimeMinutes", 30)));
if (settings.StageDelay <= TimeSpan.Zero)
    throw new InvalidOperationException("Kitchen:StageSeconds must be positive.");
if (settings.RetryKeyLifetime <= TimeSpan.Zero)
    throw new InvalidOperationException("Idempotency:KeyLifetimeMinutes must be positive.");

builder.Services.AddProblemDetails();
// Always surface bad request bodies as exceptions so they get the same problem+json shape (with a code) everywhere.
builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);
builder.Services.AddSingleton(menu);
builder.Services.AddSingleton(settings);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<IPromoRule, PercentOff>();
builder.Services.AddSingleton<IPromoRule, FixedOffOverMinimum>();
builder.Services.AddSingleton<Pricing>();
builder.Services.AddSingleton<OrderStore>();
builder.Services.AddHostedService<OrderProcessor>();

var app = builder.Build();
app.Services.GetRequiredService<Pricing>().Validate();
app.UseExceptionHandler();
app.UseStatusCodePages();
app.Use(async (context, next) =>
{
    try
    {
        await next(context);
    }
    catch (OrderError error)
    {
        await Results.Problem(statusCode: error.Status, detail: error.Message,
            extensions: new Dictionary<string, object?> { ["code"] = error.Code }).ExecuteAsync(context);
    }
    catch (BadHttpRequestException error)
    {
        // Malformed JSON or wrong types: always a 400, never a 500 (Development otherwise rethrows these).
        await Results.Problem(statusCode: error.StatusCode, detail: "The request body is not valid JSON for this endpoint.",
            extensions: new Dictionary<string, object?> { ["code"] = "invalid_request" }).ExecuteAsync(context);
    }
});

app.MapGet("/menu", () => menu);
app.MapPost("/quotes", (OrderInput input, Pricing pricing) => pricing.Calculate(input));
app.MapPost("/orders", (OrderInput input, HttpRequest request, OrderStore store) =>
{
    var session = RequiredHeader(request, "Session-Id", "missing_session_id");
    var key = RequiredHeader(request, "Idempotency-Key", "missing_idempotency_key");
    var (order, created) = store.Submit(session, key, input);
    return created ? Results.Created($"/orders/{order.OrderId}", order) : Results.Ok(order);
});
app.MapGet("/orders/{id:guid}", (Guid id, OrderStore store) => store.Get(id));
app.MapPut("/orders/{id:guid}", (Guid id, OrderInput input, HttpRequest request, OrderStore store) =>
{
    var tag = request.Headers.IfMatch.ToString();
    if (tag.Length < 3 || tag[0] != '"' || tag[^1] != '"' ||
        !int.TryParse(tag.AsSpan(1, tag.Length - 2), NumberStyles.None, CultureInfo.InvariantCulture, out var version))
        throw new OrderError(400, "invalid_if_match", "Send If-Match with the quoted order version, for example \"1\".");
    return store.Update(id, version, input);
});
app.MapPost("/orders/{id:guid}/cancel", (Guid id, OrderStore store) => store.Cancel(id));
app.Run();

static string RequiredHeader(HttpRequest request, string name, string code)
{
    var value = request.Headers[name].ToString().Trim();
    return value.Length > 0 ? value : throw new OrderError(400, code, $"Send a {name} header.");
}

// Lets WebApplicationFactory<Program> host the service in tests.
public partial class Program;
