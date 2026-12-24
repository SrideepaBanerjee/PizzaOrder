# AI usage note

## Summary
I used **GitHub Copilot CLI** (Claude models) as a pair programmer for this exercise. It read the take-home doc, drafted the plan and design, wrote the C# service, console client and tests, and kept the docs in step with the code. I worked in short rounds: I gave a direction, reviewed what came back, and corrected it. The design decisions below were mine; the AI proposed options and did the typing.

## How the work went- core decisions
| # | What I asked for or decided | What the AI produced | What changed because of me |
|---|---|---|---|
| 1 | A clean, one-page C# design that stays scalable without changing core logic or the main database. | A first design. | I found it too heavy and asked for a classic simple one. I set the shape: functional and non-functional requirements, non-goals (no auth, payment or delivery; a single kitchen), an API table, a data model, one sequence diagram, and three services (builder, service, background processor). I told it not to add requirements the doc didn't have. |
| 2| The doc lists ReadyForPickup or Delivered as success, so cancelled orders need their own state. | A new `Cancelled` status with a one-line reason. | I also set the first assumptions: tip is calculated after the promo, promos apply before the tip, and idempotency and atomicity are called out for later.  |
| 3| Core implementation only; I would test it first. | The service with a background kitchen worker, and a console builder. | I ran it and pasted a real session. I saw that typed commands were clumsy (for example, `add small 2 none` failed). |
| 4 | Make the CLI guided, with prompts for promo, then tip (15%, 20%, custom). Suggest other improvements, like back option each turn| A list of ideas, then numbered menus, guided checkout, review before placing, and retry after an uncertain submit. | I picked the ones I liked and asked for them to be recorded in an improvement's doc (a clean table of what changed and why). |
| 5 | Quote API and client behaviour. | An explanation that the client gets every price from the service via `/quotes`. | I wanted to be sure there was one source of truth for the total. |
| 6| A complete test plan and strategy: functional, every error, and non-functional cases such as many customers at once and sessions that don't mix. | A scenario document that also listed gaps. | I asked for it to become a test strategy with levels, scenario tables, and the invariants needed for the README. |
| 7| Max 5 toppings; repeats allowed and charged. Compare with "each topping once". | An evaluation: repeats are more realistic, since they allow "extra" toppings and stay simple to price. | I made the call (5, repeats charged) and had it implemented in the service and CLI. |
| 8 | A checkpoint: do build, run and tests all work, against requirements, deliverables and evaluation criteria? | A real-process smoke test, and the README, design answers and this note. | I asked for a validation one-pager (kept separate from this note). |

## AI output I rejected or had to fix
- **Malformed JSON caused a 500.** The error-case tests caught it: bad JSON returned a server error when running in Development. It now always returns 400 `invalid_request`, and it was re-checked against the real service in both environments.
- **A heavier first design.** I rejected it for the simple scoped one above, and told the AI not to invent requirements.
- **Error codes.** The first version used 409 for a changed total. I corrected it to 422 and added codes for each error.
- **Build setup.** A parent OneDrive `Directory.Build.props` broke the build; the fix was an empty local one.
- **Multi-Model Review** After the initial setup and functionality testing, I used high reasoning level for end-to-end secondary review to find gaps and issues. This helped find some gaps in documentation and identify the helpful order cap feature to limit size of orders.

## Invariant I verified myself
- The total shown equals the total charged. For example, a large pizza with pepperoni and bacon, 15% tip and ILOVEPIZZA comes to $15.62: subtotal $14.28, discount $1.43, tax 6.5% of $12.85 = $0.84, tip 15% of $12.85 = $1.93. I compared the builder's displayed total with the stored order total from the service.
- End to end validation and running client service edge cases and running parallel clients.
- After the end-to-end validations, I found that we missed to cover the check for limiting one order per session and that customers could continue to create new orders while the previous order was in progress. Limiting one order per client session should have been implemented 
