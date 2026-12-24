# Pizza Order

A pizza order builder (C# console app) and an order service (ASP.NET Core API) with a simulated kitchen.

GitHub Repo Link: https://github.com/SrideepaBanerjee/PizzaOrder 

See [`DESIGN.md`](DESIGN.md) for the design, [`TESTING.md`](TESTING.md) for the test strategy, and
[`IMPROVEMENTS.md`](IMPROVEMENTS.md) for changes made along the way, [`VALIDATION.md`](VALIDATION.md) is a one-page checklist of what was verified.

Use the [`seed.ps1`](seed.ps1) PowerShell script to directly run the project or use the below steps.

## Run it (.NET 10 SDK)
```powershell
# Terminal 1: order service and kitchen worker
dotnet run --project .\OrderService -- --urls http://localhost:5000

For MAC:
dotnet run --project ./OrderService -- --urls http://localhost:5000

# Terminal 2: order builder
dotnet run --project .\OrderBuilder
MAC: dotnet run --project ./OrderBuilder

# Or in one step, from the parent folder (Experiment): build, start the service, open the builder.
# The service stops when you exit the builder.
..\seed.ps1                        # add -SampleOrders to place three sample orders first

# Tests (72 tests, about 3 seconds; no running service needed)
dotnet test
```

## Order service API
Base URL `http://localhost:5000`. Errors are `application/problem+json` with a `code` (full list in [`DESIGN.md`](DESIGN.md) section 3). Money in responses is whole cents. Tip `mode` is `fixed` (dollars) or `percent`.

| Endpoint | Purpose |
|---|---|
| `GET /menu` | Sizes, toppings, categories, promos, tax rate |
| `POST /quotes` | Price a draft order; returns totals and the written description |
| `POST /orders` | Place an order (headers `Session-Id`, `Idempotency-Key`; body includes `expectedTotalCents`) |
| `GET /orders/{id}` | Status and saved order |
| `PUT /orders/{id}` | Replace the order while `NotStarted` (header `If-Match: "<version>"`) |
| `POST /orders/{id}/cancel` | Cancel while `NotStarted` |

```powershell
# Quote: large pizza with pepperoni and bacon, 15% tip, ILOVEPIZZA
$body = '{"items":[{"size":"large","quantity":1,"toppings":["pepperoni","bacon"]}],"tip":{"mode":"percent","value":15},"promoCode":"ILOVEPIZZA"}'
Invoke-RestMethod http://localhost:5000/quotes -Method Post -ContentType application/json -Body $body
# -> subtotalCents 1428, discountCents 143, taxCents 84, tipCents 193, totalCents 1562

# Place it, using the total from the quote
$order = '{"items":[{"size":"large","quantity":1,"toppings":["pepperoni","bacon"]}],"tip":{"mode":"percent","value":15},"promoCode":"ILOVEPIZZA","expectedTotalCents":1562}'
Invoke-RestMethod http://localhost:5000/orders -Method Post -ContentType application/json -Body $order -Headers @{ 'Session-Id'='s1'; 'Idempotency-Key'='k1' }
# Sending the same request again returns the same orderId (200, current status)

Invoke-RestMethod http://localhost:5000/orders/<orderId>
Invoke-RestMethod http://localhost:5000/orders/<orderId>/cancel -Method Post
```

## Kitchen simulation
A background worker in the service moves each order `NotStarted → Started → ReadyForPickup or Delivered`, one stage every 30 seconds (`Kitchen:StageSeconds`, for example `--Kitchen:StageSeconds=2` for a quick demo). Orders are handled first in, first out. A `Cancelled` status was added for cancelled orders.

## Assumptions
Each row is a place the requirements were open, and what I decided. Reasons and edge cases are in [`DESIGN.md`](DESIGN.md) section 7.

| Ambiguity | Decision |
|---|---|
| What the tip percentage applies to ("total bill") | The amount after the promo and before tax. The tip is not taxed. |
| Order of promo, tax and tip | Promo first, then tax on the discounted amount, then tip. |
| What "over $20" for SAVE5 is measured on | The subtotal before the discount, strictly more than $20.00. At exactly $20.00 there is no discount and the customer sees a warning. If an edit drops the order to $20.00 or less, the discount is removed with that warning. |
| Combining promos | Never. One promo per order, and entering another code replaces it. Codes are trimmed and case-insensitive. An unknown code is rejected (400 `unknown_promo`). |
| Money and rounding | Whole cents, rounded half away from zero at the discount, tax and percentage-tip steps. A fixed tip can't have fractions of a cent. A 0% tip and a $0 tip are allowed; a negative tip is not. |
| Toppings | Priced as a percentage of the size's base price, per pizza, multiplied by quantity. A pizza has at most 5 topping portions. Repeating a topping is allowed (extra pepperoni) and each portion is charged. |
| Validation | At least one pizza; quantity at least 1; unknown sizes, toppings and promos are rejected by the server, not only the client. |
| A cancelled order | Needs its own end state, so a `Cancelled` status was added. |
| `ReadyForPickup` then `Delivered` | Kept as the spec gives them. Both are successful end states, and the kitchen simulation picks which one. |
| Kitchen simulation | A background timer moves orders along, 30 seconds per stage. It works first in, first out. Editing an order doesn't reset its timer or place in the queue, so an order can change right up to the moment the kitchen starts it. |
| Updating an order | The update replaces the whole order and prices it again. |
| Total mismatch | The server always recalculates. If its total differs from the one the customer saw, the order is rejected (422 `price_changed`), never charged at another price. |
| Retries | A retry key is scoped to a session and expires after 30 minutes. A retry returns the order's current status. |
| Going back before submitting | The customer can go back at any checkout step and the draft is kept. After submitting, changes go through update or cancel only. |
| Menu data | Prices, toppings, categories and promos are data in `menu.json`; a bad file stops the service at startup. |

## Design write-up
**Money and where pricing lives.** Money is whole cents (`long`), never floating point. One pricing function in the Order Service calculates everything: subtotal, discount, tax, tip, total. The builder doesn't price anything; it asks `POST /quotes` after every change and shows what comes back. When placing or updating, it sends the total the customer saw, and the service rejects the request with 422 if its own total differs. Pricing runs in the service only because that gives one source of truth, so the total shown can't differ from the total charged. The cost is one network call per change, which is fine at this size.

**Extensibility.** Sizes, topping categories, toppings and promos are rows in `menu.json`. A topping's price is its category rate times the size price, so a new size or category needs no code. A promo has a rule type and parameters (`percentOff` with 0.10, or `fixedOffOverMinimum` with 500 cents over a 2000-cent minimum); a new promo of an existing type is a new row. A promo with new conditions is one new class behind the `IPromoRule` interface, and the pricing engine is not changed. Conflicts are handled by a single "one promo per order" rule rather than a pairwise list, so a new promo can't combine with ILOVEPIZZA or SAVE5 without any extra wiring. A test adds a size, a topping and a promo from data alone.

**Lifecycle.** An order is `NotStarted → Started → ReadyForPickup or Delivered`, or `NotStarted → Cancelled`. Update and cancel are allowed only in `NotStarted`.
- *Retry after a timeout:* the builder keeps the same `Session-Id` and `Idempotency-Key` and resends the same request. The service stores the key with the order, so a repeat returns the same order ID (and its current status) and never creates a second order. A reused key with a different body is rejected (422).
- *Cancel as the kitchen starts:* every state change, including the kitchen's start, runs under one lock. So exactly one of cancel and start wins. If cancel wins, the kitchen skips the order; if start wins, cancel returns 409 `order_not_editable`. The same holds for edits. Updates also carry a version in `If-Match`, so two edits to the same order give one success and one 412 instead of a silent overwrite.
- *Guarantees:* no duplicate orders, no lost updates, no change after the kitchen starts, and the customer is never charged a total different from the one shown. Tests check each of these, including 500 repetitions of the race.

**Cut and next.** Cut: Docker, persistent storage, saving the draft and retry key to disk (a builder crash mid-submit can leave an order the customer doesn't know about), automatic reload after a stale update, and several kitchen workers. Next: a SQL store where each change is one conditional update (`WHERE Status=@from AND Version=@v`), the same for claiming orders so several kitchen workers are safe, and saving the pending submit to disk.

## What was cut
| Cut | Note |
|---|---|
| Docker / `docker compose` | Plain `dotnet` commands are used. |
| Persistent storage | In memory only; a restart loses orders. SQL is the planned next step. |
| Saving the draft and retry key to disk | A builder crash during a submit can leave an unknown order. |
| Automatic reload after a stale update (412) | The customer reloads the order through Manage orders. |
| Several kitchen workers | One worker. |
| Pizza Builder UI| The builder for order creating and tracking are in cli for time constraint; simple UI would be next followup.|
| More tests | See the not-covered list at the end of the Tests section. |
## Tests: which invariants are covered and why
The tests target the rules that, if broken, would cost the customer money, create duplicate orders, or let an order change after the kitchen has started it.

| Level | What it covers |
|---|---|
| Unit (white box) | Pricing, promos, tips, validation, order lifecycle, kitchen first-in-first-out order, retry keys. A fake clock means there are no sleeps. |
| API integration | Every endpoint and error code over HTTP, using an in-process host |
| CLI | The real order builder driven by scripted input against the in-process service |
| Concurrency | Races and parallel customers, repeated many times |

**Invariants tested**

| Invariant | Why I chose it |
|---|---|
| The total shown equals the total charged; the server prices the order again and rejects a mismatch | It's the core money guarantee in the requirements |
| Pricing is exact to the cent: whole cents, fixed order of calculation, rounding half away from zero (14 worked cases plus a 1,000-order random property test) | Rounding and ordering bugs are the most likely money errors |
| Promo rules: one promo at most, SAVE5 only over $20.00 (tested at exactly $20.00 and $20.40), discount never above the subtotal | Stated rules where boundary mistakes are easy |
| Orders can be updated or cancelled only while `NotStarted`; status only moves forward; a cancelled order never reaches the kitchen | The lifecycle has to be defensible |
| A cancel or edit racing the kitchen "start" has exactly one winner (500 runs each) | The race the requirements explicitly call out |
| A retried submit never creates a duplicate and returns the order's current state, including when the response is lost in the CLI | Retries over an unreliable connection must be safe |
| No lost updates: two updates with the same version give one success and one 412 | Concurrent edits must not silently overwrite each other |
| Invalid input always gets a 4xx with an error `code`, never a 500, and is never saved | Clear errors are a requirement. This test found a real bug: malformed JSON returned 500. It's fixed. |
| At most 5 topping portions per pizza; first-in-first-out kitchen; session-scoped retry keys that expire after 30 minutes; menu changes are data only; a bad menu stops the service at startup | Design rules (DESIGN assumptions 6–8 and extensibility) |

**Not covered, for lack of time**
- **CLI edge flows:** the service stopping partway through a session, and the CLI refreshing its quote after `price_changed`.
- **Mixed load while the kitchen runs:** quotes, submits and cancels in parallel with the kitchen worker. The races are covered individually.
- **End-to-end journeys against real separate processes:** these were smoke-checked by hand.
- **Startup checks for invalid kitchen-delay or key-lifetime settings.**
- **Several CLI windows at once:** checked by hand. Each CLI is its own process with its own memory.
- **Performance under sustained load**, and **orders surviving a restart:** storage is in memory by design in v1.
