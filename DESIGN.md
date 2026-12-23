# Pizza Order: core design

## 1. Requirements
**Functional**
1. **Build an order:** one or more line items, each with a size, a quantity and toppings. Line items and toppings can be added, removed or changed. The order description can be shown on request.
2. **Running total:** includes the promo, tax and tip, and is updated after every change. The total shown equals the total charged.
3. **Tip and promo:**
   - A tip is a dollar amount or a percentage.
   - `ILOVEPIZZA` takes 10% off.
   - `SAVE5` takes $5 off orders over $20.
   - The two promos can't be combined.
   - Invalid input gets a clear error.
4. **Order lifecycle:**
   - Submitting an order returns an ID.
   - Status can be checked.
   - Update and cancel are allowed only while the order is `NotStarted`.
   - The kitchen is simulated.
   - Retries must be safe.

**Non-functional**
- **Extensible:** a new size, topping, category or promo is added as data, without changes to the pricing logic or the database schema.
- **Scalable:** the services keep no state between requests and coordinate through the database, so each service can run as several copies.

**Non-goals:** authentication, payment, delivery service setup, more than one kitchen.

## 2. Services
| Service | Responsibility |
|---|---|
| **Order Builder** (C# console app) | Builds the order, shows the live total and the order description, submits the order, and checks status, updates and cancels. It asks the server for every price, so it holds no pricing logic. Each run has its own `Session-Id`. |
| **Order Service** (ASP.NET Core API) | The single source of truth for prices. It validates, prices and stores orders, and enforces which status changes are allowed. It checks `menu.json` at startup and refuses to start on bad data. |
| **Order Processor** (.NET background worker) | Simulates the kitchen. It takes active orders first in, first out (FIFO) and moves each one to its next status. |
| **Database** (in memory for v1, SQL later) | Holds the menu, promos, orders and retry keys. |

## 3. API (Order Service)
Every error is `application/problem+json` with a human-readable `detail` and a machine-readable `code`. A malformed body or wrong JSON types returns 400 `invalid_request`.

| API | Request | Response | Errors (status, code) |
|---|---|---|---|
| `GET /menu` | Lets the client show choices and promos without hard-coding them. | – | Sizes, toppings, categories, promos, tax rate | – |
| `POST /quotes` | Prices a draft without saving anything. It is a POST because the draft is a body, and it is the single source of the live total. | `{items[], tip?, promoCode?}` | `{lines[], subtotal, discount, tax, tip, total, description, warning?}` | 400 `invalid_order` (item, size, topping, more than 5 toppings); 400 `invalid_tip`; 400 `unknown_promo` |
| `POST /orders` | Places the order. The key makes a retry safe, and `expectedTotalCents` stops a different amount from being charged. | Headers `Session-Id`, `Idempotency-Key`; body `{items[], tip?, promoCode?, expectedTotalCents}` | 201 `{orderId, status, version, quote}`. A retry returns 200 with the order's **current** state. | 400 `missing_session_id`, `missing_idempotency_key`, `missing_expected_total`, or a validation code; 422 `price_changed`; 422 `idempotency_key_reused` |
| `GET /orders/{id}` | Reads the status and the saved order, for status checks and for loading an order to edit. | – | `{orderId, status, version, input, quote}` | 404 `order_not_found` |
| `PUT /orders/{id}` | Replaces the whole order and prices it again. `If-Match` stops two edits overwriting each other. | Header `If-Match: "version"`; body same as `POST /orders` | 200 the updated order | 400 `invalid_if_match` or a validation code; 404; 409 `order_not_editable`; 412 `version_mismatch`; 422 `price_changed` |
| `POST /orders/{id}/cancel` | A state change, not a deletion: the order stays readable as `Cancelled`. That is why it is not a `DELETE`. | – | 200 `{status: Cancelled}`; repeating it returns the same result | 404; 409 `order_not_editable` |

**How status codes are chosen:**
- **400:** the request itself is invalid.
- **404:** the order doesn't exist.
- **409:** the order's state conflicts with the request (it has already started or is finished).
- **412:** the `If-Match` version is out of date.
- **422:** the request is valid but breaks a business rule. The confirmed total no longer matches, or the retry key was already used for a different order.

**Why these APIs:**
- **Resources, not actions:** orders are `/orders/{id}`, and `/quotes` is separate because pricing has no side effects and can be called on every edit.
- **No separate description endpoint:** the description is part of every quote and order, so it always matches the total.
- **Cancel needs no `If-Match`:** it is final and repeating it changes nothing, so the last cancel can't cause harm.
- **No status-advance endpoint:** only the kitchen worker moves status, so customers can't skip steps.
- **Update retries:** if an update's response is lost, the retry gets 412. The customer then reloads the order (`GET`) to see whether the update was applied; the builder doesn't do this automatically yet.

## 4. Data model (core tables)
**Menu (data only; adding rows never changes the code)**
- `Size(Code PK, Name, PriceCents)`
- `ToppingCategory(Code PK, Name, Rate)`. A topping's price is the category rate times the size price.
- `Topping(Code PK, Name, CategoryCode FK)`
- `Promo(Code PK, Rule {PercentOff | FixedOffOverMin}, Value, MinSubtotalCents, Active)`
- `Settings(TaxRate)`

**Orders**
- `Order(Id PK, Status, Version, KitchenSequence, KitchenDueAt, PromoCode, TipType {Fixed | Percent}, TipValue, SubtotalCents, DiscountCents, TaxCents, TipCents, TotalCents, CreatedAt, UpdatedAt)`
- `OrderItem(Id PK, OrderId FK, SizeCode, Quantity, UnitPriceCents)`
- `OrderItemTopping(OrderItemId FK, Position, ToppingCode, PriceCents)`. A repeated topping is one row per portion.
- `RetryKey(SessionId, IdempotencyKey, RequestHash, OrderId FK, ExpiresAt)`, primary key `(SessionId, IdempotencyKey)`

Money is stored as whole cents. Prices are copied onto the order when it's placed, so later menu changes don't affect existing orders.

## 5. Sequence: customer builds and places an order
```mermaid
sequenceDiagram
  actor C as Customer
  participant B as Order Builder
  participant S as Order Service
  participant DB as Database
  participant P as Order Processor
  C->>B: start order
  B->>S: GET /menu
  S->>DB: read menu and promos
  S-->>B: menu
  loop each change (items, toppings, tip, promo)
    C->>B: edit order
    B->>S: POST /quotes
    S-->>B: totals and description (or error)
    B-->>C: show live total
  end
  C->>B: place order
  B->>S: POST /orders (Session-Id, Idempotency-Key, expectedTotalCents)
  S->>S: validate and price again
  S->>DB: insert order (NotStarted) and add it to the end of the kitchen queue
  S-->>B: 201 orderId
  loop kitchen simulation (FIFO)
    P->>DB: get due orders oldest first, move each to its next status
  end
  C->>B: check status, update or cancel
  B->>S: GET, PUT (If-Match) or POST /cancel
  S->>DB: conditional update (only while NotStarted)
  S-->>B: order / 409 / 412 / 422
```

## 6. Assumptions
1. The promo is applied first and is evaluated on the subtotal, so SAVE5 needs a subtotal over $20. Tax is then charged on the discounted amount. A promo's threshold isn't checked after its own discount, because that would be circular.
2. A percentage tip is calculated on `(subtotal − discount)`, that is, after the promo and before tax. The tip isn't taxed.
3. The kitchen simulation decides whether an order ends as `ReadyForPickup` or `Delivered`. Customers don't choose, because delivery setup is a non-goal.
5. Until an order is submitted, the customer can go back from any checkout step (promo, tip, review) to edit it; the draft is kept. After submission, changes go through update or cancel, allowed only while the order is `NotStarted`.
6. A pizza can have at most 5 topping portions. The same topping can be added more than once, for example extra pepperoni, and each portion is charged at its category rate.
7. The kitchen works first in, first out. Editing an order doesn't reset its timer or move it in the queue. As in a real kitchen, an order can be changed right up until the kitchen starts it.
8. Retry keys only protect against duplicates within one client session for 30 minutes. That covers a timed-out submit being retried.

## 7. Idempotency and atomicity
- **Submit:** `(Session-Id, Idempotency-Key)` means a retried submit returns the existing order, in its current state, instead of creating a duplicate. *(done)*
- **Update:** optimistic concurrency on `Version` (`If-Match`). A stale retry or a concurrent edit gets 412 instead of silently overwriting. *(done)*
- **Cancel:** calling it again on an already-cancelled order has no further effect. *(done)*

## 8. Handling Downtime
| Situation | What happens |
|---|---|
| **Order Service is down at startup** | The builder shows "Unable to connect to the order service" and exits. Nothing is lost. |
| **Order Service goes down mid-session** | Each call has a 5 s timeout and shows a clear message. The draft stays in the builder, and the customer can try again later. If a submit was in flight, the builder keeps the key and blocks other changes until the retry, so a retry can't create a duplicate. |
| **Order Service restarts** | In v1 all state is in memory, so orders, retry keys and the kitchen queue are lost. A persistent store (SQL) is the planned fix and is listed as cut. |
| **Builder crashes or is closed** | Placed orders are unaffected, and the kitchen keeps working. The customer restarts the builder and uses "Manage orders" with the order ID to check, edit or cancel it. An unsubmitted draft is lost. |
| **Builder crashes during a submit** | The retry key is held only in the builder's memory, so a restart can't safely retry the same request. The customer may have a placed order they don't know about. Saving the draft and key to disk is a next step. |

The short answers to the take-home's four design questions are in the README (Design write-up).
