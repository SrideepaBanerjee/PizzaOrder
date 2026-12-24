# Improvements over the take-home requirements

The exercise leaves some things open or doesn't mention them. This lists what we added or decided beyond the written requirements, and why. All of it is implemented. Assumptions are in `DESIGN.md`.

## Order Service and lifecycle
| Area | Requirement says | What we did beyond it | Why |
|---|---|---|---|
| Cancelled state | Four statuses: Not Started, Started, Ready for Pickup, Delivered. Orders can be cancelled but no status is given for it. | Added a fifth, final status: `Cancelled`. Cancelled orders can't be updated, started or cancelled again. A retry of a cancelled order's submit shows `Cancelled`. | A cancelled order needs a visible end state. Without it, it would look unfinished or be deleted, and a status query would give "not found". |
| One source of truth for the total | "The total the customer sees must match the total charged." | One pricing function in the service. A `/quotes` endpoint prices a draft, and the CLI shows only what the service returns. Submit and update carry the total the customer saw; if it differs from the server's total, the order is rejected with 422 `price_changed` and the new quote. | No price logic in the client to drift out of sync, and the customer is never charged a different amount. |
| Safe retries | "Retries must be safe." | Submit needs `Idempotency-Key` plus `Session-Id`. A retry gets the same order ID and doesn't create a second order. Keys are per session and expire after 30 minutes. A retry returns the order's current status, for example `Cancelled`. | Duplicate orders are the main risk on a flaky connection. Per-session keys stop clients colliding, and expiry stops memory growing forever. |
| No silent overwrites | Not mentioned. | Orders carry a version. Update and cancel need `If-Match`; a stale version gets 412 `version_mismatch`. | Two sessions editing the same order can't overwrite each other. |
| Cancel/edit racing the kitchen | "Only while Not Started." | One lock protects every state change, so a cancel, an edit and the kitchen's start have exactly one winner. The loser gets 409 `order_not_editable`. | A defensible lifecycle with a clear guarantee. |
| FIFO kitchen simulation | "Simulate however you like." | A background worker moves orders forward on a timer (default 30 s per stage), oldest first. Editing doesn't reset the timer or the order's place in the queue. | Like a real kitchen: an order can change until the moment it's started. |
| Clear status codes | Not specified. | Every error has a machine-readable `code`. 400 for bad input, 404 not found, 409 only for state conflicts, 412 stale version, 422 for a changed price or a reused key. Bad JSON always gets 400 `invalid_request`, never a 500. | Clients can react to the exact reason, and no input crashes the service. |
| Maximum 5 topping portions | Toppings are "zero or more". Says nothing on repeats. | Up to 5 portions per pizza. The same topping may repeat (extra pepperoni), and each portion is charged. More than 5 gives 400 `invalid_order`. | Lets a customer who loves a topping get more of it, and blocks unrealistic pizzas. |
| Maximum 10 pizzas per order | An order has "one or more" line items, with no upper limit. | The cap is on total pizzas (sum of quantities across all lines), set once at order scope as `maxPizzasPerOrder` in `menu.json`. It is returned by `GET /menu` and shown on the CLI main menu. The CLI limits quantities to what's left; the service rejects more with 400 `invalid_order` on quote, submit and update. | Bounds the cost of one order. Future item types (calzone, pasta, cookies) can get their own per-order cap beside it in the menu. |
| Menu is data, and validated | New sizes, toppings, categories and promos need no core changes. | They're all in `menu.json`; promos use a small rule interface. A bad file stops the service at startup with every problem listed. | Bad data is caught at startup, not as a 500 when a customer picks the broken item. |

## Order Builder (CLI)
| Area | What we did beyond the requirement | Why |
|---|---|---|
| Guided choices | Numbered menus for size and toppings, with quantity defaulting to 1, instead of typed commands. | No syntax to memorize and no misspelled topping names. |
| Easier edits | Pick a numbered line to edit or remove. Current values are kept unless changed, and the new total shows after each edit. | No re-entering a whole line, and price changes are visible. |
| Guided checkout | Promo first, with clear messages for invalid or ineligible codes. Then tip: none, 15%, 20% or custom. Both optional. | The discount is visible before the tip choice. |
| Review before placing | Itemized order and final total shown, then confirm. Declining keeps the draft. | Mistakes are caught before submission. |
| Back and cancel-edit | Back at every checkout step before submitting. While editing a saved order, option 7 discards unsaved changes; for a new order, it clears the draft. | Customers aren't locked in. After submission, changes go through update or cancel, and only while Not Started. |
| Timeout recovery | After an uncertain submit, the CLI keeps the order and retry key; retrying resends the same request. | No duplicate if the service got the order but the response was lost. |
| 30-minute session | A session lasts 30 minutes, with a warning 5 minutes before it ends. After that the draft is cleared, a new session starts, and an unconfirmed submit is never resent. | A late retry can't hit an expired retry key and create a duplicate order. |
| Follow-up | Remembers the last order ID for status, edit, cancel or load. | Saves copying IDs. |
| Single session- single Order limit| Limit one order per session and update the menu choices | Customer session should allow one order | 
