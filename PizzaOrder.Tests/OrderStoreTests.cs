using static PizzaOrder.Tests.TestData;

namespace PizzaOrder.Tests;

// White-box tests of OrderStore with a fake clock: I1 (total shown = total charged), I4 (edit/cancel only while
// NotStarted), I5 (forward-only lifecycle), I6 (cancel vs kitchen start), I7 (safe retries), I8 (no lost updates),
// I11 (FIFO kitchen; edits keep their timer), I12 (session-scoped, expiring retry keys).
public class OrderStoreTests
{
    private static readonly OrderInput SmallOnions = Confirmed(Order(Pizza("small", 1, "onions")));
    private static readonly OrderInput LargePlain = Confirmed(Order(Pizza("large")));

    [Fact]
    public void Submit_stores_the_order_at_the_confirmed_total()
    {
        var (store, _) = NewStore();

        var (order, created) = store.Submit("s", "k", SmallOnions);

        Assert.True(created);
        Assert.Equal(("NotStarted", 1, 575L), (order.Status, order.Version, order.Quote.TotalCents));
        Assert.Equal(575, store.Get(order.OrderId).Quote.TotalCents);
    }

    [Fact]
    public void Submit_with_a_total_that_does_not_match_is_rejected_and_not_saved()
    {
        var (store, _) = NewStore();

        var mismatch = Assert.Throws<OrderError>(() => store.Submit("s", "k1", SmallOnions with { ExpectedTotalCents = 574 }));
        var missing = Assert.Throws<OrderError>(() => store.Submit("s", "k2", SmallOnions with { ExpectedTotalCents = null }));

        Assert.Equal((422, "price_changed"), (mismatch.Status, mismatch.Code));
        Assert.Equal((400, "missing_expected_total"), (missing.Status, missing.Code));
        Assert.Equal(0, store.Count);
    }

    [Fact]
    public void Retry_returns_the_same_order_in_its_current_state()
    {
        var (store, _) = NewStore();
        var (order, _) = store.Submit("s", "k", SmallOnions);
        store.Cancel(order.OrderId);

        var (retried, created) = store.Submit("s", "k", SmallOnions);

        Assert.False(created);
        Assert.Equal((order.OrderId, "Cancelled", 2), (retried.OrderId, retried.Status, retried.Version));
        Assert.Equal(1, store.Count);
    }

    [Fact]
    public void Same_session_and_key_with_a_different_body_is_rejected()
    {
        var (store, _) = NewStore();
        store.Submit("s", "k", SmallOnions);

        var error = Assert.Throws<OrderError>(() => store.Submit("s", "k", LargePlain));

        Assert.Equal((422, "idempotency_key_reused"), (error.Status, error.Code));
        Assert.Equal(1, store.Count);
    }

    [Fact]
    public void A_rejected_submit_does_not_use_up_the_key()
    {
        var (store, _) = NewStore();
        Assert.Throws<OrderError>(() => store.Submit("s", "k", SmallOnions with { ExpectedTotalCents = 1 }));

        var (_, created) = store.Submit("s", "k", SmallOnions);

        Assert.True(created);
    }

    [Fact]
    public void Retry_keys_are_scoped_to_the_session()
    {
        var (store, _) = NewStore();
        var (first, _) = store.Submit("session-a", "k", SmallOnions);

        var (second, created) = store.Submit("session-b", "k", SmallOnions);

        Assert.True(created);
        Assert.NotEqual(first.OrderId, second.OrderId);
    }

    [Fact]
    public void Retry_keys_expire_after_30_minutes()
    {
        var (store, clock) = NewStore();
        var (first, _) = store.Submit("s", "k", SmallOnions);

        clock.Advance(KeyLifetime - TimeSpan.FromSeconds(1));
        var (beforeExpiry, createdBefore) = store.Submit("s", "k", SmallOnions);
        clock.Advance(TimeSpan.FromSeconds(1));
        var (afterExpiry, createdAfter) = store.Submit("s", "k", SmallOnions);

        Assert.False(createdBefore);
        Assert.Equal(first.OrderId, beforeExpiry.OrderId);
        Assert.True(createdAfter);
        Assert.NotEqual(first.OrderId, afterExpiry.OrderId);
    }

    [Fact]
    public void Update_while_not_started_reprices_and_bumps_the_version()
    {
        var (store, _) = NewStore();
        var (order, _) = store.Submit("s", "k", SmallOnions);

        var updated = store.Update(order.OrderId, 1, LargePlain);

        Assert.Equal((2, 1278L), (updated.Version, updated.Quote.TotalCents));
    }

    [Fact]
    public void Update_with_an_outdated_version_is_rejected_and_nothing_is_lost()
    {
        var (store, _) = NewStore();
        var (order, _) = store.Submit("s", "k", SmallOnions);
        store.Update(order.OrderId, 1, LargePlain);

        var error = Assert.Throws<OrderError>(() => store.Update(order.OrderId, 1, SmallOnions));

        Assert.Equal((412, "version_mismatch"), (error.Status, error.Code));
        Assert.Equal(1278, store.Get(order.OrderId).Quote.TotalCents);
    }

    [Fact]
    public void Update_with_a_wrong_total_is_rejected_and_the_order_is_unchanged()
    {
        var (store, _) = NewStore();
        var (order, _) = store.Submit("s", "k", SmallOnions);

        var error = Assert.Throws<OrderError>(() => store.Update(order.OrderId, 1, LargePlain with { ExpectedTotalCents = 1 }));

        Assert.Equal((422, "price_changed"), (error.Status, error.Code));
        Assert.Equal((1, 575L), (store.Get(order.OrderId).Version, store.Get(order.OrderId).Quote.TotalCents));
    }

    [Fact]
    public void Cancel_is_allowed_while_not_started_and_repeating_it_has_no_further_effect()
    {
        var (store, _) = NewStore();
        var (order, _) = store.Submit("s", "k", SmallOnions);

        var first = store.Cancel(order.OrderId);
        var second = store.Cancel(order.OrderId);

        Assert.Equal(("Cancelled", 2), (first.Status, first.Version));
        Assert.Equal(("Cancelled", 2), (second.Status, second.Version));
    }

    [Fact]
    public void Update_and_cancel_are_rejected_once_the_kitchen_has_started()
    {
        var (store, clock) = NewStore();
        var (order, _) = store.Submit("s", "k", SmallOnions);
        clock.Advance(Stage);
        store.AdvanceDue();

        var update = Assert.Throws<OrderError>(() => store.Update(order.OrderId, 2, LargePlain));
        var cancel = Assert.Throws<OrderError>(() => store.Cancel(order.OrderId));

        Assert.Equal((409, "order_not_editable"), (update.Status, update.Code));
        Assert.Equal((409, "order_not_editable"), (cancel.Status, cancel.Code));
        Assert.Equal("Started", store.Get(order.OrderId).Status);
    }

    [Fact]
    public void Update_of_a_cancelled_order_is_rejected()
    {
        var (store, _) = NewStore();
        var (order, _) = store.Submit("s", "k", SmallOnions);
        store.Cancel(order.OrderId);

        var error = Assert.Throws<OrderError>(() => store.Update(order.OrderId, 2, LargePlain));

        Assert.Equal(409, error.Status);
    }

    [Fact]
    public void Kitchen_moves_orders_forward_only_and_end_states_never_change()
    {
        var (store, clock) = NewStore();
        var (order, _) = store.Submit("s", "k", SmallOnions);
        var seen = new List<(string, int)>();
        void Step(TimeSpan by)
        {
            clock.Advance(by);
            store.AdvanceDue();
            var current = store.Get(order.OrderId);
            seen.Add((current.Status, current.Version));
        }

        Step(Stage - TimeSpan.FromSeconds(1));
        Step(TimeSpan.FromSeconds(1));
        Step(Stage);
        Step(Stage);
        Step(TimeSpan.FromHours(1));

        Assert.Equal(("NotStarted", 1), seen[0]);
        Assert.Equal(("Started", 2), seen[1]);
        Assert.Contains(seen[2].Item1, new[] { "ReadyForPickup", "Delivered" });
        Assert.Equal(3, seen[2].Item2);
        Assert.Equal(seen[2], seen[3]);
        Assert.Equal(seen[2], seen[4]);
    }

    [Fact]
    public void A_cancelled_order_never_reaches_the_kitchen()
    {
        var (store, clock) = NewStore();
        var (order, _) = store.Submit("s", "k", SmallOnions);
        store.Cancel(order.OrderId);

        clock.Advance(TimeSpan.FromHours(1));
        store.AdvanceDue();

        Assert.Equal(("Cancelled", 2), (store.Get(order.OrderId).Status, store.Get(order.OrderId).Version));
    }

    [Fact]
    public void Kitchen_starts_orders_first_in_first_out()
    {
        var (store, clock) = NewStore();
        var (first, _) = store.Submit("s", "first", SmallOnions);
        clock.Advance(TimeSpan.FromSeconds(10));
        var (second, _) = store.Submit("s", "second", SmallOnions);

        clock.Advance(Stage - TimeSpan.FromSeconds(10));
        store.AdvanceDue();

        Assert.Equal("Started", store.Get(first.OrderId).Status);
        Assert.Equal("NotStarted", store.Get(second.OrderId).Status);
    }

    [Fact]
    public void Editing_an_order_keeps_its_original_kitchen_timer_and_queue_place()
    {
        var (store, clock) = NewStore();
        var (edited, _) = store.Submit("s", "a", SmallOnions);
        clock.Advance(TimeSpan.FromSeconds(20));
        var (later, _) = store.Submit("s", "b", SmallOnions);
        clock.Advance(TimeSpan.FromSeconds(9));
        store.Update(edited.OrderId, 1, LargePlain);

        clock.Advance(TimeSpan.FromSeconds(1));
        store.AdvanceDue();

        var started = store.Get(edited.OrderId);
        Assert.Equal(("Started", 1278L), (started.Status, started.Quote.TotalCents));
        Assert.Equal("NotStarted", store.Get(later.OrderId).Status);
    }

    [Fact]
    public async Task Cancel_racing_the_kitchen_start_has_exactly_one_winner()
    {
        int cancelWins = 0, kitchenWins = 0;
        for (var i = 0; i < 500; i++)
        {
            var (store, clock) = NewStore();
            var (order, _) = store.Submit("s", "k", SmallOnions);
            clock.Advance(Stage);
            var start = new ManualResetEventSlim();

            var cancel = Task.Run(() =>
            {
                start.Wait();
                try { store.Cancel(order.OrderId); return true; }
                catch (OrderError error) when (error.Status == 409) { return false; }
            });
            var kitchen = Task.Run(() => { start.Wait(); store.AdvanceDue(); });
            start.Set();
            await Task.WhenAll(cancel, kitchen);

            var final = store.Get(order.OrderId);
            if (await cancel)
            {
                cancelWins++;
                Assert.Equal(("Cancelled", 2), (final.Status, final.Version));
            }
            else
            {
                kitchenWins++;
                Assert.Equal(("Started", 2), (final.Status, final.Version));
            }
        }

        Assert.Equal(500, cancelWins + kitchenWins);
    }

    [Fact]
    public async Task Edit_racing_the_kitchen_start_is_either_applied_before_starting_or_rejected()
    {
        for (var i = 0; i < 500; i++)
        {
            var (store, clock) = NewStore();
            var (order, _) = store.Submit("s", "k", SmallOnions);
            clock.Advance(Stage);
            var start = new ManualResetEventSlim();

            var edit = Task.Run(() =>
            {
                start.Wait();
                try { store.Update(order.OrderId, 1, LargePlain); return true; }
                catch (OrderError error) when (error.Status == 409) { return false; }
            });
            var kitchen = Task.Run(() => { start.Wait(); store.AdvanceDue(); });
            start.Set();
            await Task.WhenAll(edit, kitchen);

            var final = store.Get(order.OrderId);
            Assert.Equal("Started", final.Status);
            Assert.Equal(await edit ? 1278 : 575, final.Quote.TotalCents);
        }
    }

    [Fact]
    public async Task The_same_submit_sent_20_times_in_parallel_creates_exactly_one_order()
    {
        var (store, _) = NewStore();

        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => store.Submit("s", "k", SmallOnions))));

        Assert.Single(results.Select(r => r.Order.OrderId).Distinct());
        Assert.Single(results, r => r.Created);
        Assert.Equal(1, store.Count);
    }

    [Fact]
    public async Task Two_updates_with_the_same_version_produce_one_success_and_one_412()
    {
        var (store, _) = NewStore();
        var (order, _) = store.Submit("s", "k", SmallOnions);

        var outcomes = await Task.WhenAll(new[] { LargePlain, SmallOnions }.Select(input => Task.Run(() =>
        {
            try { store.Update(order.OrderId, 1, input); return 200; }
            catch (OrderError error) { return error.Status; }
        })));

        Assert.Equal(new[] { 200, 412 }, outcomes.Order());
        Assert.Equal(2, store.Get(order.OrderId).Version);
    }
}
