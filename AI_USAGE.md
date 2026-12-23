# AI usage note

## Summary
I used **GitHub Copilot CLI** (Claude models) as a pair programmer for this exercise. It read the take-home doc, drafted the plan and design, wrote the C# service, console client and tests, and kept the docs in step with the code. I worked in short rounds: I gave a direction, reviewed what came back, and corrected it. The design decisions below were mine; the AI proposed options and did the typing.

## How the work went, round by round
| # | What I asked for or decided | What the AI produced | What changed because of me |
|---|---|---|---|
| 1 | Review the take-home doc and lay out deliverables, requirements and an execution order. | A plan with deliverables, requirements, open questions and a 180-minute phase plan. | I asked for the files to live in a set folder and to work offline, with the repo root fixed. I would create the git repo myself. |
| 2 | A clean, one-page C# design that stays scalable without changing core logic or the main database. | A first design. | I found it too heavy and asked for a classic simple one. I set the shape: functional and non-functional requirements, non-goals (no auth, payment or delivery; a single kitchen), an API table, a data model, one sequence diagram, and three services (builder, service, background processor). I told it not to add requirements the doc didn't have. |
| 3 | A final-state nit: the doc lists ReadyForPickup or Delivered as success, so cancelled orders need their own state. | A new `Cancelled` status with a one-line reason. | I also set the first assumptions: tip is calculated after the promo, promos apply before the tip, and idempotency and atomicity are called out for later. I asked for shorter requirements. |
| 4 | "Where is the design?" | The design file path and content. | I wanted to see it before going further. |
| 5 | Core implementation only; I would test it first. | The service with a background kitchen worker, and a console builder. | I ran it and pasted a real session. I saw that typed commands were clumsy (for example, `add small 2 none` failed). |
| 6 | Make the CLI guided, with prompts for promo, then tip (15%, 20%, custom). Suggest other improvements. | A list of ideas, then numbered menus, guided checkout, review before placing, and retry after an uncertain submit. | I picked the ones I liked and asked for them to be recorded in an improvements doc (a clean table of what changed and why). |
| 7 | Quote API and client behaviour. | An explanation that the client gets every price from the service via `/quotes`. | I wanted to be sure there was one source of truth for the total. |
| 8 | "Can the customer go back after checkout?" | A review of the ask, and back navigation at every checkout step until the order is submitted. | I judged that locking customers in was the wrong design, and asked for the better behaviour plus an assumption and an improvements line. |
| 9 | A complete test plan: functional, every error, and non-functional cases such as many customers at once and sessions that don't mix. | A scenario document that also listed gaps. | I asked for it to become a test strategy with levels, scenario tables, and the invariants needed for the README. |
| 10 | Max 5 toppings; repeats allowed and charged. Compare with "each topping once". | An evaluation: repeats are more realistic, since they allow "extra" toppings and stay simple to price. | I made the call (5, repeats charged) and had it implemented in the service and CLI. |
| 11 | Eight gap decisions: add tax to the design; use correct status codes (409 only for conflicts, not "total changed"); a retry returns the current status; editing must not restart the kitchen timer (first in, first out); retry keys per session and expiring after 30 minutes; explain "bad menu data fails as a server error"; add a cancel-edit option. | All of them: 422 `price_changed`, 400 `unknown_promo`, machine-readable error codes, a FIFO queue, session-scoped keys, startup menu validation and a cancel-edit option. | Every one of these decisions was mine. I asked what point 7 meant before accepting it. |
| 12 | The test strategy as a clean scoped doc, plus automated tests for the invariants that matter, with the README noting what is and isn't covered. | A strategy document and a test project (72 tests). | I kept pushing the scope to core invariants and asked why it was taking long. I decided not to automate everything and to list the rest in the strategy. |
| 13 | Revisit the improvements doc: it missed `Cancelled` and repeated itself. | A rewrite based on the original take-home doc: only changes beyond the requirements. | I spotted that the doc was bloated and incomplete. |
| 14 | Is there an order description API? Were the APIs chosen carefully? How are a service outage and a client outage handled? | A check of requirement 3, a review of the six endpoints, and a short "when something is down" section. | I asked for each API to have a purpose line and for failure handling to be written down briefly. |
| 15 | A checkpoint: do build, run and tests all work, against requirements, deliverables and evaluation criteria? | A real-process smoke test, and the README, design answers and this note. | I asked for a validation one-pager (kept separate from this note). |

## AI output I rejected or had to fix
- **Malformed JSON caused a 500.** The error-case tests caught it: bad JSON returned a server error when running in Development. It now always returns 400 `invalid_request`, and it was re-checked against the real service in both environments.
- **A heavier first design.** I rejected it for the simple scoped one above, and told the AI not to invent requirements.
- **Error codes.** The first version used 409 for a changed total. I corrected it to 422 and added codes for each error.
- **Build setup.** A parent OneDrive `Directory.Build.props` broke the build; the fix was an empty local one.

## Invariant I verified myself
*(Edit this to match what you did.)* The total shown equals the total charged. For example, a large pizza with pepperoni and bacon, 15% tip and ILOVEPIZZA comes to $15.62: subtotal $14.28, discount $1.43, tax 6.5% of $12.85 = $0.84, tip 15% of $12.85 = $1.93. I compared the builder's displayed total with the stored order total from the service.
