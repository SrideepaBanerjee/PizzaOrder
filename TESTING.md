# Pizza Order: test strategy

## 1. Goal and scope
The goal is to prove the core invariants of the order builder and order service with automated tests, from pricing logic up to full customer journeys.

- **In scope:** Order Builder (CLI), Order Service (API), Order Processor (kitchen simulation), and `menu.json`.
- **Out of scope:** authentication, payment, delivery, more than one kitchen, and lasting storage (v1 keeps everything in memory).

## 2. Strategy

### 2.1 Test levels
| Level | Box | What it proves | How | Runs |
|---|---|---|---|---|
| **Unit** | White box | Pricing math, promo and tip rules, rounding, allowed status changes, retry keys, kitchen order (first in, first out) | xUnit against `Pricing` and `OrderStore`. `FakeTimeProvider` controls time, so there are no sleeps. | Every build |
| **API integration** | Black box (HTTP) | Every endpoint, status code and error `code`, plus request and response contracts | xUnit with `WebApplicationFactory` hosting the service in-process; fake clock | Every build |
| **CLI** | Black box | Guided flows, input checks, back navigation, cancel edit, retry after a timeout | CLI driven by scripted input against the in-process service; checks the printed output | Every build |
| **End to end** | Black box | Full customer journey from menu to final kitchen status | Real service process plus CLI, with a short kitchen delay | Before release |
| **Concurrency** | Grey box | No duplicate or lost orders and no conflicting outcomes under parallel load | Parallel `HttpClient` calls (`Task.WhenAll`) against the in-process service | Every build |
| **Manual exploratory** | – | Usability and wording in the CLI | Guided run-through | Before release |

### 2.2 How functional scenarios are covered
- **Requirements to tests:** each functional requirement maps to scenario IDs (section 4), so nothing is untested.
- **Happy path and edge cases:** every pricing rule is tested at its boundary, for example SAVE5 at $20.00 and at $20.40. Expected amounts are exact cents worked out from `menu.json`.
- **Negative cases:** every error `code` the API returns has at least one test that triggers it (section 5.2). Invalid input must never cause a 500 or be saved.
- **Same rules in two places:** rules enforced by both the CLI and the service (for example, at most 5 toppings) are tested at both.

### 2.3 How non-functional scenarios are covered
| Area | Approach |
|---|---|
| Concurrency | Parallel submits, retries, updates and cancel-versus-kitchen races, repeated many times. The checks look at the final state, not at timing. |
| Session isolation | Several CLI sessions build at the same time, and parallel quotes run side by side. Retry keys are separate for each `Session-Id`. |
| Money correctness | All money is whole cents. A randomized property test checks that `total = subtotal − discount + tax + tip` and that no amount is negative. |
| Extensibility | Tests run against a test menu with an extra size, topping and promo, with no code change. |
| Reliability | A bad `menu.json` stops the service at startup. The CLI survives the service being down and retries a timed-out submit safely. |
| Performance and security | Basic checks only (see section 6). |

### 2.4 Test data and environment
- **Menu:** small $5.00, medium $7.00, large $12.00. Basic toppings cost 8% of the size price and premium toppings 11%. Tax is 6.5% of (subtotal − discount). ILOVEPIZZA is 10% off; SAVE5 is $5 off orders over $20.00.
- **Rounding:** half away from zero, to the cent, for each topping, the discount, tax and a percentage tip.
- **Time:** controlled through `TimeProvider`, so the kitchen, FIFO order and 30-minute key expiry run instantly in tests.
- **Dependencies:** none. Everything runs in memory with no network or database.

## 3. Invariants (the README deliverable)
These are the rules the system must never break. **Status** shows what the automated suite (`PizzaOrder.Tests`, 80 tests) covers today.

| ID | Invariant | Why it matters | Status | Tests |
|---|---|---|---|---|
| I1 | **The total shown equals the total charged.** The server prices the order again and rejects it if the totals don't match. | Core requirement; this is money | ✅ Automated | `OrderStoreTests` (submit, mismatch), `ApiTests.Quote_then_submit…`, `CliTests.Guided_checkout…` |
| I2 | **Pricing is exact:** whole cents, a fixed order of calculation, and rounding half away from zero. | Wrong money breaks customer trust | ✅ Automated | `PricingTests.Prices_are_exact…` (14 cases), random property test (1,000 orders) |
| I3 | **Promo rules:** one promo at most, SAVE5 only above $20.00, and the discount never exceeds the subtotal. | Stated requirement; mistakes here are costly | ✅ Automated | `PricingTests` (PR-1…PR-6, discount cap), `CliTests.Unknown_and_ineligible_promos…` |
| I4 | **Only `NotStarted` orders can be updated or cancelled.** | Stated requirement | ✅ Automated | `OrderStoreTests` (update/cancel after start, update after cancel) |
| I5 | **Status only moves forward through allowed transitions.** End states never change, and a cancelled order never reaches the kitchen. | A defensible order lifecycle | ✅ Automated | `OrderStoreTests.Kitchen_moves_orders_forward_only…`, `A_cancelled_order_never…`, `ApiTests.The_kitchen_worker…` |
| I6 | **When a cancel or edit races the kitchen's "start", exactly one wins.** | Race that the requirement calls out | ✅ Automated | `OrderStoreTests` cancel-vs-start and edit-vs-start races (500 runs each) |
| I7 | **A retried submit never creates a duplicate.** Within the same session and key it returns the order's current state; the builder never resends after its 30-minute session ends, so it can't reach an expired key. | Retries must be safe on an unreliable network | ✅ Automated | `OrderStoreTests` (retry, 20 parallel submits), `ApiTests.Retried_submit…`, `CliTests.A_lost_submit_response…`, `An_unconfirmed_submit_is_never_resent…` |
| I8 | **No lost updates:** an update with an out-of-date version is rejected with 412. | Safe concurrent edits | ✅ Automated | `OrderStoreTests` (stale version, two parallel updates) |
| I9 | **Invalid input is never priced or saved.** It always gets a clear error with a `code` and never a 500. | Clear errors are a requirement | ✅ Automated | `PricingTests.Invalid_input…` (16 cases), `ApiTests.Every_error_code…`, `Malformed_json…`, `CliTests.Invalid_input…` |
| I10 | **At most 5 topping portions per pizza**, each portion charged. | Business rule (DESIGN assumption 6) | ✅ Automated | `PricingTests` (5 accepted, 6 rejected), `CliTests.Invalid_input…` |
| I10b | **At most 10 pizzas per order** (total quantity), published in `GET /menu` (`maxPizzasPerOrder`) and shown on the CLI main menu. | Business rule (DESIGN assumption 9) | ✅ Automated | `PricingTests.Ten_pizzas_across_lines…`, `Invalid_input…` ("11 pizzas across lines", "huge quantities"), `Bad_menu_fails_validation…`, `ApiTests.Menu_publishes_the_pizza_cap…`, `CliTests.The_menu_shows_the_pizza_cap…` |
| I11 | **The kitchen is first in, first out.** Editing an order doesn't reset its timer or move it in the queue. | Kitchen realism (DESIGN assumption 7) | ✅ Automated | `OrderStoreTests.Kitchen_starts_orders_first_in_first_out`, `Editing_an_order_keeps…` |
| I12 | **Sessions are isolated.** Retry keys are scoped to the session and expire after 30 minutes; parallel customers never mix. | Many customers at once | ✅ Automated | `OrderStoreTests` (session scope, expiry), `ApiTests` (100 customers, parallel quotes) |
| I13 | **Menu changes are data only**, and a bad menu stops the service at startup. | Extensibility requirement | ✅ Automated | `PricingTests.New_size_topping_and_promo…`, `Bad_menu_fails_validation…` |
| I14 | **Several CLI processes running at once don't interfere.** | Isolation from the user's side | Manual | Each CLI is its own process with its own memory; checked by hand |
| I15 | **Performance under sustained load.** | Not a stated requirement | Not covered | Doesn't fit the time box |
| I16 | **Orders survive a restart.** | v1 stores everything in memory by design | Not covered | Documented limit |

**Scenarios not yet automated (time box):** C-10 (service stops mid-session), C-12 (CLI refresh after `price_changed`), N-5 (mixed parallel load while the kitchen runs), E-1…E-3 as real-process runs (smoke-checked by hand), and startup config checks for `Kitchen:StageSeconds` and the key lifetime.

## 4. Requirements to scenarios
| Requirement | Scenarios |
|---|---|
| Build an order: items, sizes, toppings, add/remove/change, description | P-1…P-5, C-1…C-3 |
| Running total; total shown equals total charged | P-1…P-5, L-1, C-6, E-1 |
| Tip and promo rules; clear errors | PR-1…PR-6, T-1…T-4, section 5.2, C-4, C-5 |
| Submit, status, update and cancel only while NotStarted, simulated kitchen | L-1…L-13, C-8, C-9, E-2, E-3 |
| Safe retries | L-2…L-5, C-11, N-2 |
| Non-functional: extensible, scalable | N-1…N-9 |

## 5. Functional scenarios

### 5.1 Pricing, promos and tips (unit and API)
Amounts are in cents.

| ID | Scenario | Input | Expected | Pri |
|---|---|---|---|---|
| P-1 | One pizza, one topping | 1 small, onions | Subtotal 540, tax 35, total 575 | P0 |
| P-2 | Several lines, mixed categories | 1 small onions + 1 medium bacon, black olives, pineapple | Subtotal 1450, tax 94, total 1544 | P0 |
| P-3 | Quantity multiplies size and toppings | 2 large pepperoni, bacon | Subtotal 2856 | P0 |
| P-4 | Repeated topping charged per portion | 1 small, onions, onions | Subtotal 580 | P1 |
| P-5 | Description | P-2 input | `1 x small: onions` and `1 x medium: bacon, black olives, pineapple` | P0 |
| PR-1 | ILOVEPIZZA | P-3 + ILOVEPIZZA | Discount 286, tax 167, total 2737 | P0 |
| PR-2 | SAVE5 over $20 | P-3 + SAVE5 | Discount 500, tax 153, total 2509 | P0 |
| PR-3 | SAVE5 at exactly $20.00 | 4 small + SAVE5 | Discount 0, warning, total 2130 | P0 |
| PR-4 | SAVE5 just over $20 | 3 small + 1 small onions (2040) + SAVE5 | Discount 500, tax 100, total 1640 | P0 |
| PR-5 | Two codes together, or an unknown code | `"ILOVEPIZZA,SAVE5"`, `"FREEPIZZA"` | 400 `unknown_promo`; no discount | P0 |
| PR-6 | Code ignores case and spaces | `" save5 "` | Same as PR-2 | P1 |
| T-1 | Fixed tip | P-1 + $3.50 | Tip 350, total 925 | P0 |
| T-2 | Percentage tip after the promo | P-3 + SAVE5 + 15% | Tip 353, total 2862 | P0 |
| T-3 | Rounding half up | P-3 + ILOVEPIZZA + 15% | Tip 386 (from 385.5), total 3123 | P0 |
| T-4 | Zero tip | $0 or 0% | Tip 0 | P1 |

### 5.2 Validation and errors (API): one row per error code
| Code | Status | Triggers to test | Pri |
|---|---|---|---|
| `invalid_order` | 400 | No items; more than 10 pizzas in total; quantity 0 or less; unknown size or topping; 6 topping portions; amount too large | P0 |
| `invalid_tip` | 400 | Negative tip; fixed tip with fractions of a cent (3.555); unknown tip mode | P0 |
| `unknown_promo` | 400 | Unknown or combined code | P0 |
| `missing_session_id` / `missing_idempotency_key` / `missing_expected_total` | 400 | The header or field is missing or blank | P0 |
| `invalid_if_match` | 400 | `If-Match` missing, not in quotes, or not a number | P1 |
| `order_not_found` | 404 | Unknown order ID on get, update or cancel | P1 |
| `order_not_editable` | 409 | Update or cancel when the order is Started, ReadyForPickup, Delivered, or (for update) Cancelled | P0 |
| `version_mismatch` | 412 | Update with an out-of-date version | P0 |
| `price_changed` | 422 | Expected total doesn't match on submit or update | P0 |
| `idempotency_key_reused` | 422 | Same session and key, different body | P0 |
| (any) | 400 | Malformed JSON or wrong types: `invalid_request`, never a 500, and every error is `problem+json` with `detail` and `code` | P1 |

### 5.3 Order lifecycle and kitchen (unit and API)
| ID | Scenario | Expected | Pri |
|---|---|---|---|
| L-1 | Submit a valid order | 201, status NotStarted, version 1, stored total equals the quote | P0 |
| L-2 | Retry with the same session, key and body | 200, same order ID, **current** status; only one order exists | P0 |
| L-3 | Retry after a rejected submit (for example `price_changed`) | The key isn't used up; the corrected submit gets 201 | P1 |
| L-4 | Same key from a different session | A new order (201) | P1 |
| L-5 | Same key after 30 minutes (fake clock) | The key has expired, so a new order is created; just before 30 minutes, the original is returned | P1 |
| L-6 | Update while NotStarted | 200, version +1, priced again | P0 |
| L-7 | Cancel while NotStarted, then cancel again | Cancelled, version +1; the second call has no further effect | P0 |
| L-8 | Update or cancel after Started | 409 `order_not_editable` | P0 |
| L-9 | Kitchen moves the order forward | NotStarted → Started → ReadyForPickup or Delivered; version reaches 3; end states don't change | P0 |
| L-10 | A cancelled order isn't started by the kitchen | Stays Cancelled | P0 |
| L-11 | FIFO | Orders that become due together are processed oldest first | P1 |
| L-12 | An edit doesn't reset the timer or queue position | The edited order starts on its original schedule | P1 |
| L-13 | Edit or cancel races the kitchen start at the exact due time | Exactly one wins; never both | P0 |

### 5.4 Order Builder (CLI)
| ID | Scenario | Expected | Pri |
|---|---|---|---|
| C-1 | Add a pizza through the numbered prompts | Line added; the live total equals the server quote | P0 |
| C-2 | Invalid input at each prompt (size, quantity, toppings, more than 5 toppings) | Clear message and the prompt repeats; draft unchanged | P0 |
| C-2b | Quantity or an added pizza takes the order past 10 pizzas in total | The main menu shows "up to 10 pizzas per order"; the CLI asks for a smaller quantity, or refuses to add when full | P0 |
| C-3 | Edit size, quantity or toppings; remove a pizza with confirmation | Only that change is applied; total updated | P0 |
| C-4 | Promo step: valid, unknown, not eligible, Enter keeps, `none` removes | Discount shown or a clear message; an ineligible code isn't applied | P0 |
| C-5 | Tip step: none, 15%, 20%, custom amount or percent, invalid custom value | Total matches the quote; invalid input asks again | P0 |
| C-6 | Review, then place the order | Itemized total, then the order ID. The CLI total equals the stored total. | P0 |
| C-7 | Back navigation: promo → menu, tip → promo, review → edit | Draft, promo and tip kept; one order placed in the end | P0 |
| C-8 | Cancel edit (option 7) or clear draft | Unsaved changes discarded; the saved order is unchanged | P0 |
| C-9 | Follow-up: status of the last order, load to edit (NotStarted only), cancel | Correct status and messages; asks before discarding a draft | P1 |
| C-10 | Service down at startup or in the middle of a session | Clear error; draft kept; works again once the service is back | P1 |
| C-11 | Submit times out, then the customer retries | Pending state blocks other actions; the retry uses the same session and key; exactly one order | P0 |
| C-11b | Submit times out, then the customer retries after the 30-minute session | Nothing is resent; the draft and key are dropped with an "unconfirmed" message; still one order | P0 |
| C-11c | Session warning and expiry: draft is intact until 30 minutes, with one warning at 5 minutes left | Draft cleared at expiry; placing an order after expiry sends nothing; a new session then works | P1 |
| C-12 | Server returns `price_changed` | Quote refreshed and shown; the customer confirms again | P1 |

### 5.5 End-to-end journeys
| ID | Journey | Expected | Pri |
|---|---|---|---|
| E-1 | 2 large pepperoni and bacon → SAVE5 → 15% → place → poll | $28.62; status reaches ReadyForPickup or Delivered | P0 |
| E-2 | Place → load → change quantity → save → cancel | Versions 1 → 2 → 3; Cancelled; the kitchen never starts it | P0 |
| E-3 | Place → wait for Started → try to edit and cancel | Both get 409; the order keeps moving | P1 |

## 6. Non-functional scenarios
| ID | Scenario | Expected | Level | Pri |
|---|---|---|---|---|
| N-1 | 100 customers submit at the same time | 100 distinct orders; each total matches its own quote | Concurrency | P0 |
| N-2 | The same submit sent 20 times in parallel | Exactly one order; every response has the same ID | Concurrency | P0 |
| N-3 | Cancel versus kitchen start, repeated 500 times | Each run ends either Cancelled or Started, never both and never inconsistent | Concurrency | P0 |
| N-4 | Two updates with the same version | One 200 and one 412; no lost update | Concurrency | P0 |
| N-5 | Mixed parallel quotes, submits, gets and cancels while the kitchen runs | No 500s, no deadlock, every order in a valid state | Concurrency | P1 |
| N-6 | Parallel quotes for different drafts | Each response matches its own request | Isolation | P0 |
| N-7 | Two or more CLI sessions building at the same time | Each sees only its own draft and totals | Isolation (manual) | P1 |
| N-8 | Random orders (property test) | Total = subtotal − discount + tax + tip; no negative amounts | Money | P1 |
| N-9 | Test menu with an extra size, topping and promo of an existing type | Priced correctly with no code change | Extensibility | P1 |
| N-10 | Bad `menu.json` (unknown category or rule, negative price) | The service refuses to start and lists every problem | Reliability | P1 |
| N-11 | Service restart | Orders lost (documented v1 limit); the CLI draft is kept | Reliability (manual) | P2 |
| N-12 | Latency under load; very large request bodies; guessing order IDs | Not covered beyond framework defaults; GUID order IDs | Perf/Security | P2 |

## 7. Test project and how to run it
All prerequisites are done:
1. `public partial class Program` lets `WebApplicationFactory` host the service in-process.
2. `InternalsVisibleTo("PizzaOrder.Tests")` on both projects lets the tests reach `Pricing`, `OrderStore` and the CLI's `OrderBuilder`.
3. The CLI takes its input and output streams as parameters, so tests drive it with scripted input.
4. `TimeProvider` is injected, so tests use `FakeTimeProvider` and never sleep for the kitchen or key expiry.

| File | Level | Covers |
|---|---|---|
| `PricingTests.cs` | Unit (white box) | Exact pricing, promos, tips, validation codes, 5-topping limit, random property test, data-only menu changes, menu validation |
| `OrderStoreTests.cs` | Unit (white box) + concurrency | Submit, retries, session keys and expiry, update/cancel rules, lifecycle, FIFO, races, parallel submits and updates |
| `ApiTests.cs` | API integration | Every error code over HTTP, total shown = total charged, kitchen worker wiring, 100 parallel customers, parallel quotes |
| `CliTests.cs` | CLI | Guided checkout, invalid input, promos, back navigation, cancel edit, save edit, lost-response retry, session expiry and warning, service down |

Run everything with `dotnet test` from the repo root (about 3 seconds).

## 8. Exit criteria
- Every P0 scenario is automated and passing; P1 scenarios are automated where time allows.
- No unexpected 500 responses anywhere in the suite.
- The README lists the invariants that are tested and the ones that aren't, using section 3.
