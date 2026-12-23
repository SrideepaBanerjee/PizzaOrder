# Validation summary

Checked against `DESIGN.md` (requirements), `TESTING.md` (strategy and P0 scenarios) and the take-home doc.
✅ = verified, ⚠️ = partly verified, ⬜ = not done. Run date: 2026-12-22.

## 1. Build and startup
| Check | How verified | Result |
|---|---|---|
| Solution builds (service, builder, tests) | `dotnet build`: 0 warnings, 0 errors | ✅ |
| All automated tests pass | `dotnet test`: 72 passed, 0 failed, about 3 s | ✅ |
| Service starts and serves requests | Ran `OrderService` as its own process; `GET /menu` returned the menu | ✅ |
| Builder runs as a separate process and connects | Ran `OrderBuilder` against the service; the main menu appeared | ✅ |
| Builder with the service down | Clear "Unable to connect" message, then exit | ✅ |
| Bad `menu.json` is rejected | Unit-tested (every problem listed); the process refusing to start was not run | ⚠️ |

## 2. Requirements (from the take-home doc)
| Requirement | Evidence | Result |
|---|---|---|
| R1 Build an order: add, remove and change lines and toppings | CLI tests C-1…C-3 | ✅ |
| R2 Running total equals the total charged | Quote equals the stored total in API and CLI tests (I1) | ✅ |
| R3 Order description | P-5; returned in quotes and orders | ✅ |
| R4 Tip (fixed or percent), both promos, no combining, clear errors | P-, PR-, T- and error-code tests; 14 priced cases and a random check | ✅ |
| R5 Submit, status, update and cancel while Not Started | L-1…L-10 tests | ✅ |
| R5 Simulated kitchen, documented | FIFO worker; wired up in an API test; documented in the README | ✅ |
| R5 Safe retries | Same ID on retry; no duplicates; the CLI retry test | ✅ |
| R6 New size, topping, category or promo without code changes | Data-only extensibility test (new size, topping and promo) | ✅ |

## 3. P0 scenarios
| Area | Scenarios | Result |
|---|---|---|
| Pricing, promos, tips (unit and API) | P-1…P-5, PR-1…PR-5, T-1…T-3 | ✅ |
| Error codes (every code returns the right status and `code`) | Section 5.2, including malformed JSON → 400 | ✅ |
| Lifecycle and kitchen | L-1, L-2, L-6…L-10, L-13 | ✅ |
| Order Builder | C-1…C-8, C-11 | ✅ |
| Concurrency | N-1…N-4 (100 customers, 20 parallel submits, 500 cancel-vs-start races, same-version updates), N-6 | ✅ |
| End-to-end journeys | E-1 ran by hand against real processes (quote → place → retry → Delivered). E-2 is covered by in-process tests, not a real-process run. | ⚠️ |

## 4. Not covered or next
| Item | Status |
|---|---|
| Service stops mid-session (C-10); CLI refresh after `price_changed` (C-12); mixed load with the kitchen running (N-5) | ⬜ Not automated |
| Startup checks for bad kitchen or key-lifetime settings | ⬜ |
| Several builders at once (I14, manual); performance (I15) | ⬜ |
| Persistence across a service restart (I16) | Out of scope for v1 (in memory) |
| Docker / `docker compose` | Out of scope |
| Draft and retry key saved to disk; automatic reload after a stale update (412) | Next |
| SQL store with conditional updates; several kitchen workers | Next |
| Git repo and commit history | Yours to create |

**Overall:** the core scope builds, starts and passes. Nothing marked ⬜ blocks the required deliverables.
