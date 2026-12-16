using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using BackWave.Storage;

namespace BackWave.Conformance;

public abstract partial class ConformanceSuite
{
    // ── §5.20 Budgets ───────────────────────────────────────────────────────────

    /// <summary>
    /// Gates a budgets clause on <see cref="ConformanceCapabilities.Budgets"/>. Fails the clause when the
    /// declaration and the store disagree, in either direction; otherwise writes the "skipped" line when the
    /// capability is not declared.
    /// </summary>
    private bool ProvidesBudgets(
        IJobStore store, [NotNullWhen(true)] out IBudgetStore? budgets, [CallerMemberName] string clause = "")
    {
        budgets = store as IBudgetStore;
        var declared = Capabilities.HasFlag(ConformanceCapabilities.Budgets);
        if (declared && budgets is null)
        {
            Assert.Fail(
                $"{clause}: {nameof(Capabilities)} declares {ConformanceCapabilities.Budgets}, but the store does "
                + $"not implement {nameof(IBudgetStore)}. Implement it, or drop "
                + $"{ConformanceCapabilities.Budgets} from {nameof(Capabilities)}.");
        }
        if (budgets is not null && !declared)
        {
            Assert.Fail(
                $"{clause}: the store implements {nameof(IBudgetStore)}, but {nameof(Capabilities)} does not "
                + $"declare {ConformanceCapabilities.Budgets}. Add {ConformanceCapabilities.Budgets} to "
                + $"{nameof(Capabilities)}.");
        }
        return Declares(ConformanceCapabilities.Budgets, clause);
    }

    private static NewBudget Budget(
        string key, BudgetMode mode = BudgetMode.Hard, long? limit = 100, string unit = "tokens", Guid? workflowId = null)
        => new() { BudgetKey = key, Mode = mode, Unit = unit, Limit = limit, WorkflowId = workflowId };

    private static BudgetReservation Reservation(JobRecord slot, long? bound, params NewBudget[] lines) => new()
    {
        ReservationId = Guid.NewGuid(),
        WorkflowId = slot.WorkflowId ?? slot.JobId,
        JobId = slot.JobId,
        Attempt = slot.Attempt,
        Bound = bound,
        Lines = lines,
    };

    /// <summary>Enqueues a one-member workflow and leases its member, a slot of that run.</summary>
    private static async Task<JobRecord> LeaseRunSlotAsync(IJobStore store, Guid workflowId, DateTimeOffset now)
    {
        var member = WorkflowMember(queue: $"budget-{Guid.NewGuid():N}");
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(Workflow(workflowId, [member]), now));
        return Assert.Single(await ClaimAsync(store, now, queue: member.Queue));
    }

    /// <summary>Enqueues a one-member workflow whose member waits ten days, so the workflow exists.</summary>
    private static async Task WorkflowAsync(IJobStore store, Guid workflowId) => Assert.Equal(
        WorkflowEnqueueResult.Ok,
        await store.EnqueueWorkflowAsync(Workflow(workflowId, [WorkflowMember(queue: $"budget-{workflowId:N}", dueTime: T0.AddDays(10))]), T0));

    private static async Task<(long Consumed, long Reserved)> SpendAsync(IBudgetStore budgets, NewBudget budget)
    {
        var row = Assert.Single(await budgets.GetBudgetsAsync([budget.BudgetKey]));
        return (row.Consumed, row.Reserved);
    }

    private static BudgetReserveResult.Denied Exhausted(NewBudget budget) => new(budget.BudgetKey, BudgetDenial.Exhausted);

    /// <summary>
    /// Certifies the Hard limit under concurrency, over many rounds. In each round, many live attempts reserve on
    /// one Hard budget at once with bounds of 1 to 3, while earlier reservations settle at their bounds, which
    /// moves spend from reserved to consumed and frees nothing. After every round, consumed plus reserved is at
    /// most the limit, the reserved total is the sum of the bounds that were Reserved, and every denied attempt's
    /// bound is more than is left, so the reservations that were let in are all that fit.
    /// </summary>
    [Fact]
    public async Task Clause_5_20_Budgets_ConcurrentReservations_NeverTakeAHardBudgetPastItsLimit()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesBudgets(store, out var budgets))
        {
            return;
        }
        const int rounds = 20, reservers = 24, settlers = 4;

        for (var round = 0; round < rounds; round++)
        {
            var limit = 20 + round % 7;
            var budget = Budget($"race-{round:D2}", limit: limit);
            var held = new List<BudgetReservation>();
            for (var i = 0; i < settlers; i++)
            {
                var reservation = Reservation(await LeaseSlotAsync(store, T0), 2, budget);
                Assert.IsType<BudgetReserveResult.Reserved>(await budgets.ReserveAsync(reservation, T0));
                held.Add(reservation);
            }
            var racers = new List<BudgetReservation>();
            for (var i = 0; i < reservers; i++)
            {
                racers.Add(Reservation(await LeaseSlotAsync(store, T0), 1 + i % 3, budget));
            }

            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reserves = racers.Select(r => Task.Run(async () =>
            {
                await start.Task;
                return await budgets.ReserveAsync(r, T0);
            })).ToList();
            var settles = held.Select((r, i) => Task.Run(async () =>
            {
                await start.Task;
                return await budgets.SettleAsync(r.ReservationId, i % 2 == 0 ? r.Bound : null);
            })).ToList();
            start.SetResult();
            var results = await Task.WhenAll(reserves);
            Assert.All(await Task.WhenAll(settles), settled => Assert.Equal(BudgetCloseResult.Closed, settled));

            var (consumed, reserved) = await SpendAsync(budgets, budget);
            Assert.True(
                consumed + reserved <= limit,
                $"Round {round}: consumed {consumed} plus reserved {reserved} passes the Hard limit {limit}.");
            Assert.Equal(settlers * 2L, consumed);
            Assert.Equal(racers.Where((_, i) => results[i] is BudgetReserveResult.Reserved).Sum(r => r.Bound!.Value), reserved);
            var left = limit - consumed - reserved;
            for (var i = 0; i < racers.Count; i++)
            {
                if (results[i] is BudgetReserveResult.Reserved)
                {
                    continue;
                }
                Assert.Equal(Exhausted(budget), results[i]);
                Assert.True(
                    racers[i].Bound > left,
                    $"Round {round}: a reservation of {racers[i].Bound} was denied, and {left} is left of the limit {limit}.");
            }
        }
    }

    /// <summary>
    /// Certifies how each mode decides. A Hard budget denies a reservation with no bound as NoBound, lets in a
    /// bound that brings consumed plus reserved to exactly its limit, and denies one past it as Exhausted, even
    /// a bound so large that the sum would pass the largest 64-bit value. A Soft
    /// budget ignores what is reserved: it lets in a reservation with no bound and one far past its limit while
    /// consumed is below the limit, and denies as Exhausted once consumed reaches it. A Soft budget with no limit
    /// lets in every reservation and only counts what was spent.
    /// </summary>
    [Fact]
    public async Task Clause_5_20_Budgets_AHardBudgetNeedsABound_AndASoftBudgetDeniesOnlyOnceSpent()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesBudgets(store, out var budgets))
        {
            return;
        }
        async Task<BudgetReserveResult> ReserveAsync(long? bound, NewBudget budget)
            => await budgets.ReserveAsync(Reservation(await LeaseSlotAsync(store, T0), bound, budget), T0);

        var hard = Budget("hard", limit: 10);
        Assert.Equal(new BudgetReserveResult.Denied(hard.BudgetKey, BudgetDenial.NoBound), await ReserveAsync(null, hard));
        Assert.IsType<BudgetReserveResult.Reserved>(await ReserveAsync(10, hard));
        Assert.IsType<BudgetReserveResult.Reserved>(await ReserveAsync(0, hard));
        Assert.Equal(Exhausted(hard), await ReserveAsync(1, hard));
        Assert.Equal(new BudgetReserveResult.Denied(hard.BudgetKey, BudgetDenial.NoBound), await ReserveAsync(null, hard));
        Assert.Equal((0L, 10L), await SpendAsync(budgets, hard));
        var wide = Budget("hard-wide", limit: 100);
        Assert.IsType<BudgetReserveResult.Reserved>(await ReserveAsync(10, wide));
        Assert.Equal(Exhausted(wide), await ReserveAsync(long.MaxValue, wide));
        Assert.Equal((0L, 10L), await SpendAsync(budgets, wide));

        var soft = Budget("soft", BudgetMode.Soft, limit: 5);
        var first = Reservation(await LeaseSlotAsync(store, T0), 3, soft);
        Assert.IsType<BudgetReserveResult.Reserved>(await budgets.ReserveAsync(first, T0));
        Assert.IsType<BudgetReserveResult.Reserved>(await ReserveAsync(100, soft));
        Assert.Equal((0L, 103L), await SpendAsync(budgets, soft));
        Assert.IsType<BudgetReserveResult.Reserved>(await ReserveAsync(null, soft));
        Assert.Equal(BudgetCloseResult.Closed, await budgets.SettleAsync(first.ReservationId, 4));
        var last = Reservation(await LeaseSlotAsync(store, T0), 1, soft);
        Assert.IsType<BudgetReserveResult.Reserved>(await budgets.ReserveAsync(last, T0));
        Assert.Equal(BudgetCloseResult.Closed, await budgets.SettleAsync(last.ReservationId, 1));
        Assert.Equal(5L, (await SpendAsync(budgets, soft)).Consumed);
        Assert.Equal(Exhausted(soft), await ReserveAsync(1, soft));
        Assert.Equal(Exhausted(soft), await ReserveAsync(null, soft));

        var counting = Budget("counting", BudgetMode.Soft, limit: null);
        var unbounded = Reservation(await LeaseSlotAsync(store, T0), null, counting);
        var large = Reservation(await LeaseSlotAsync(store, T0), 1_000_000, counting);
        Assert.IsType<BudgetReserveResult.Reserved>(await budgets.ReserveAsync(unbounded, T0));
        Assert.IsType<BudgetReserveResult.Reserved>(await budgets.ReserveAsync(large, T0));
        Assert.Equal(BudgetCloseResult.Closed, await budgets.SettleAsync(unbounded.ReservationId, 7));
        Assert.Equal(BudgetCloseResult.Closed, await budgets.SettleAsync(large.ReservationId, 2_000_000));
        Assert.Equal(2_000_007L, (await SpendAsync(budgets, counting)).Consumed);
        Assert.IsType<BudgetReserveResult.Reserved>(await ReserveAsync(5, counting));
    }

    /// <summary>
    /// Certifies that a reservation is all or nothing. When one line does not fit, no line is reserved and no
    /// absent budget is created, and the denial names the first budget in ordinal key order that does not fit,
    /// whatever order the lines came in. Since nothing was written, the same reservation fits once every budget
    /// has room. The read returns the budgets that exist in ascending ordinal key order.
    /// </summary>
    [Fact]
    public async Task Clause_5_20_Budgets_AReservationReservesOnEveryBudgetOrOnNone()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesBudgets(store, out var budgets))
        {
            return;
        }
        var (upper, lower, roomy, absent) = (Budget("B", limit: 3), Budget("a", limit: 3), Budget("m"), Budget("z", BudgetMode.Soft, limit: null));
        foreach (var budget in new[] { upper, lower, roomy })
        {
            Assert.Equal(BudgetSetResult.Created, await budgets.SetBudgetAsync(budget, null, T0));
        }
        string[] keys = [absent.BudgetKey, roomy.BudgetKey, lower.BudgetKey, upper.BudgetKey];
        var reservation = Reservation(await LeaseSlotAsync(store, T0), 5, absent, roomy, lower, upper);

        Assert.Equal(Exhausted(upper), await budgets.ReserveAsync(reservation, T0));
        var rows = await budgets.GetBudgetsAsync(keys);
        Assert.Equal(["B", "a", "m"], rows.Select(r => r.BudgetKey));
        Assert.All(rows, row => Assert.Equal((0L, 0L), (row.Consumed, row.Reserved)));

        Assert.Equal(BudgetSetResult.Changed, await budgets.SetBudgetAsync(upper with { Limit = 10 }, null, T0));
        Assert.Equal(Exhausted(lower), await budgets.ReserveAsync(reservation, T0));
        Assert.All(await budgets.GetBudgetsAsync(keys), row => Assert.Equal((0L, 0L), (row.Consumed, row.Reserved)));
        Assert.Empty(await budgets.GetBudgetsAsync([absent.BudgetKey]));

        Assert.Equal(BudgetSetResult.Changed, await budgets.SetBudgetAsync(lower with { Limit = 10 }, null, T0));
        Assert.IsType<BudgetReserveResult.Reserved>(await budgets.ReserveAsync(reservation, T0));
        rows = await budgets.GetBudgetsAsync(keys);
        Assert.Equal(["B", "a", "m", "z"], rows.Select(r => r.BudgetKey));
        Assert.All(rows, row => Assert.Equal((0L, 5L), (row.Consumed, row.Reserved)));
    }

    /// <summary>
    /// Certifies the close of a reservation. A settle charges its actual once: a second settle, or a release after
    /// it, is AlreadyClosed and changes nothing. A settle with no actual charges the bound, or 0 when the
    /// reservation has no bound, and an actual above the bound is charged in full. A release frees the bound and
    /// charges nothing, and a settle or release after it is AlreadyClosed. An unknown id is NotFound.
    /// </summary>
    [Fact]
    public async Task Clause_5_20_Budgets_ASettleChargesOnce_AndAReleaseChargesNothing()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesBudgets(store, out var budgets))
        {
            return;
        }
        var (budget, soft) = (Budget("settle"), Budget("settle-soft", BudgetMode.Soft, limit: null));
        async Task<BudgetReservation> ReserveAsync(long? bound, NewBudget on)
        {
            var reservation = Reservation(await LeaseSlotAsync(store, T0), bound, on);
            Assert.IsType<BudgetReserveResult.Reserved>(await budgets.ReserveAsync(reservation, T0));
            return reservation;
        }

        var once = await ReserveAsync(10, budget);
        Assert.Equal(BudgetCloseResult.Closed, await budgets.SettleAsync(once.ReservationId, 4));
        Assert.Equal(BudgetCloseResult.AlreadyClosed, await budgets.SettleAsync(once.ReservationId, 4));
        Assert.Equal(BudgetCloseResult.AlreadyClosed, await budgets.SettleAsync(once.ReservationId, 9));
        Assert.Equal(BudgetCloseResult.AlreadyClosed, await budgets.ReleaseAsync(once.ReservationId));
        Assert.Equal((4L, 0L), await SpendAsync(budgets, budget));

        var atTheBound = await ReserveAsync(10, budget);
        Assert.Equal(BudgetCloseResult.Closed, await budgets.SettleAsync(atTheBound.ReservationId, null));
        Assert.Equal((14L, 0L), await SpendAsync(budgets, budget));

        var over = await ReserveAsync(10, budget);
        Assert.Equal(BudgetCloseResult.Closed, await budgets.SettleAsync(over.ReservationId, 25));
        Assert.Equal((39L, 0L), await SpendAsync(budgets, budget));

        var released = await ReserveAsync(10, budget);
        Assert.Equal((39L, 10L), await SpendAsync(budgets, budget));
        Assert.Equal(BudgetCloseResult.Closed, await budgets.ReleaseAsync(released.ReservationId));
        Assert.Equal((39L, 0L), await SpendAsync(budgets, budget));
        Assert.Equal(BudgetCloseResult.AlreadyClosed, await budgets.ReleaseAsync(released.ReservationId));
        Assert.Equal(BudgetCloseResult.AlreadyClosed, await budgets.SettleAsync(released.ReservationId, 5));
        Assert.Equal((39L, 0L), await SpendAsync(budgets, budget));

        var unbounded = await ReserveAsync(null, soft);
        Assert.Equal(BudgetCloseResult.Closed, await budgets.SettleAsync(unbounded.ReservationId, null));
        Assert.Equal(0L, (await SpendAsync(budgets, soft)).Consumed);

        Assert.Equal(BudgetCloseResult.NotFound, await budgets.SettleAsync(Guid.NewGuid(), 1));
        Assert.Equal(BudgetCloseResult.NotFound, await budgets.ReleaseAsync(Guid.NewGuid()));
    }

    /// <summary>
    /// Certifies the reclaim. A reservation whose attempt is dead, because its lease expired at the instant given
    /// though no sweep has run, or because its job moved on to its next attempt, is charged at its bound, up to
    /// the limit given per call. A live attempt's reservation is never reclaimed. A late settle of a reclaimed
    /// reservation, the zombie's, corrects consumed from the bound to the actual, once; a release of one is
    /// AlreadyClosed.
    /// </summary>
    [Fact]
    public async Task Clause_5_20_Budgets_TheReclaimChargesADeadAttemptAtItsBound_AndALateSettleCorrectsIt()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesBudgets(store, out var budgets))
        {
            return;
        }
        var budget = Budget("reclaim");
        var (expired, movedOn) = (await LeaseSlotAsync(store, T0), await LeaseSlotAsync(store, T0));
        var (ofExpired, ofMovedOn) = (Reservation(expired, 10, budget), Reservation(movedOn, 10, budget));
        Assert.IsType<BudgetReserveResult.Reserved>(await budgets.ReserveAsync(ofExpired, T0));
        Assert.IsType<BudgetReserveResult.Reserved>(await budgets.ReserveAsync(ofMovedOn, T0));
        Assert.Equal(1, await store.ExpireLeasesAsync(movedOn.LeaseExpiry!.Value.AddSeconds(1), maxJobs: 32, [movedOn.Queue], TwoAttempts));
        var now = T0.AddMinutes(3);
        var next = Assert.Single(await ClaimAsync(store, now, queue: movedOn.Queue));
        Assert.Equal(movedOn.Attempt + 1, next.Attempt);
        var (ofNext, ofLive) = (Reservation(next, 10, budget), Reservation(await LeaseSlotAsync(store, now), 10, budget));
        Assert.IsType<BudgetReserveResult.Reserved>(await budgets.ReserveAsync(ofNext, now));
        Assert.IsType<BudgetReserveResult.Reserved>(await budgets.ReserveAsync(ofLive, now));
        Assert.Equal((0L, 40L), await SpendAsync(budgets, budget));

        await Assert.ThrowsAnyAsync<ArgumentOutOfRangeException>(async () => await budgets.ReclaimAsync(now, 0));
        Assert.Equal(1, await budgets.ReclaimAsync(now, 1));
        Assert.Equal((10L, 30L), await SpendAsync(budgets, budget));
        Assert.Equal(1, await budgets.ReclaimAsync(now, 32));
        Assert.Equal((20L, 20L), await SpendAsync(budgets, budget));
        Assert.Equal(0, await budgets.ReclaimAsync(now, 32));

        Assert.Equal(BudgetCloseResult.AlreadyClosed, await budgets.ReleaseAsync(ofMovedOn.ReservationId));
        Assert.Equal(BudgetCloseResult.Closed, await budgets.SettleAsync(ofExpired.ReservationId, 4));
        Assert.Equal((14L, 20L), await SpendAsync(budgets, budget));
        Assert.Equal(BudgetCloseResult.AlreadyClosed, await budgets.SettleAsync(ofExpired.ReservationId, 4));
        Assert.Equal(BudgetCloseResult.Closed, await budgets.SettleAsync(ofMovedOn.ReservationId, 0));
        Assert.Equal((4L, 20L), await SpendAsync(budgets, budget));

        Assert.Equal(BudgetCloseResult.Closed, await budgets.SettleAsync(ofLive.ReservationId, 3));
        Assert.Equal((7L, 10L), await SpendAsync(budgets, budget));
        Assert.Equal(0, await budgets.ReclaimAsync(now, 32));
        Assert.Equal((7L, 10L), await SpendAsync(budgets, budget));
    }

    /// <summary>
    /// Certifies that no sum wraps. A charge that would carry consumed past the largest 64-bit value leaves it
    /// at that value, and it stays there: a later charge and a late settle that corrects a reclaim leave it, so
    /// a Hard budget never opens again. A Soft budget whose live bounds add up past the largest value reads that
    /// value as reserved, and still takes reservations.
    /// </summary>
    [Fact]
    public async Task Clause_5_20_Budgets_ConsumedAndReservedStopAtTheLargestValue_SoNoSumWrapsOpen()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesBudgets(store, out var budgets))
        {
            return;
        }
        var hard = Budget("hard-overflow");
        var (huge, small, reclaimed) = (
            Reservation(await LeaseSlotAsync(store, T0), 10, hard),
            Reservation(await LeaseSlotAsync(store, T0), 10, hard),
            Reservation(await LeaseSlotAsync(store, T0), 10, hard));
        foreach (var reservation in new[] { huge, small, reclaimed })
        {
            Assert.IsType<BudgetReserveResult.Reserved>(await budgets.ReserveAsync(reservation, T0));
        }
        Assert.Equal(BudgetCloseResult.Closed, await budgets.SettleAsync(huge.ReservationId, long.MaxValue));
        Assert.Equal(BudgetCloseResult.Closed, await budgets.SettleAsync(small.ReservationId, 5));
        Assert.Equal((long.MaxValue, 10L), await SpendAsync(budgets, hard));

        var now = T0.AddMinutes(3);
        Assert.Equal(1, await budgets.ReclaimAsync(now, 32));
        Assert.Equal((long.MaxValue, 0L), await SpendAsync(budgets, hard));
        Assert.Equal(BudgetCloseResult.Closed, await budgets.SettleAsync(reclaimed.ReservationId, 0));
        Assert.Equal((long.MaxValue, 0L), await SpendAsync(budgets, hard));
        Assert.Equal(Exhausted(hard), await budgets.ReserveAsync(Reservation(await LeaseSlotAsync(store, now), 0, hard), now));

        var soft = Budget("soft-overflow", BudgetMode.Soft, limit: null);
        foreach (var bound in new[] { long.MaxValue, long.MaxValue, 1L })
        {
            Assert.IsType<BudgetReserveResult.Reserved>(await budgets.ReserveAsync(Reservation(await LeaseSlotAsync(store, now), bound, soft), now));
            Assert.Equal((0L, long.MaxValue), await SpendAsync(budgets, soft));
        }
    }

    /// <summary>
    /// Certifies the attempt fence of a reserve, which comes before every other check. A reservation is
    /// AttemptNotLive and writes nothing when it names another attempt than the job's current one, when the
    /// lease expired at the instant given, when the job is not leased or does not exist, also when its line would
    /// be denied, and also for an id that is already reserved, once its attempt is dead. A repeat by the live
    /// attempt is AlreadyReserved in any state of the reservation and reserves nothing new.
    /// </summary>
    [Fact]
    public async Task Clause_5_20_Budgets_OnlyTheLiveAttemptReserves_AndARepeatReservesNothingNew()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesBudgets(store, out var budgets))
        {
            return;
        }
        var budget = Budget("live");
        var slot = await LeaseSlotAsync(store, T0);
        var expiry = slot.LeaseExpiry!.Value;
        var done = await LeaseSlotAsync(store, T0);
        await store.ReportOutcomeAsync(done.JobId, "w1", done.Attempt, new JobOutcome.Success(), T0);

        Assert.IsType<BudgetReserveResult.AttemptNotLive>(await budgets.ReserveAsync(Reservation(slot, 10, budget) with { Attempt = slot.Attempt + 1 }, T0));
        Assert.IsType<BudgetReserveResult.AttemptNotLive>(await budgets.ReserveAsync(Reservation(slot, 10, budget), expiry));
        Assert.IsType<BudgetReserveResult.AttemptNotLive>(await budgets.ReserveAsync(Reservation(done, 10, budget), T0));
        Assert.IsType<BudgetReserveResult.AttemptNotLive>(await budgets.ReserveAsync(Reservation(slot, 10, budget) with { JobId = Guid.NewGuid() }, T0));
        Assert.IsType<BudgetReserveResult.AttemptNotLive>(await budgets.ReserveAsync(Reservation(slot, null, budget), expiry));
        Assert.Empty(await budgets.GetBudgetsAsync([budget.BudgetKey]));

        var reservation = Reservation(slot, 10, budget);
        Assert.IsType<BudgetReserveResult.Reserved>(await budgets.ReserveAsync(reservation, T0));
        Assert.IsType<BudgetReserveResult.AlreadyReserved>(await budgets.ReserveAsync(reservation, T0.AddSeconds(1)));
        Assert.IsType<BudgetReserveResult.AlreadyReserved>(await budgets.ReserveAsync(reservation with { Bound = 50 }, T0.AddSeconds(1)));
        Assert.Equal((0L, 10L), await SpendAsync(budgets, budget));
        Assert.IsType<BudgetReserveResult.AttemptNotLive>(await budgets.ReserveAsync(reservation, expiry));

        Assert.Equal(BudgetCloseResult.Closed, await budgets.SettleAsync(reservation.ReservationId, 2));
        Assert.IsType<BudgetReserveResult.AlreadyReserved>(await budgets.ReserveAsync(reservation, T0.AddSeconds(2)));
        Assert.Equal((2L, 0L), await SpendAsync(budgets, budget));
    }

    /// <summary>
    /// Certifies that a child run's spend reduces its ancestor run's budget. A reservation of a slot in the child
    /// run whose lines name the child's run budget and its parent's reserves its bound on both, and its settle
    /// charges both. A later reservation in the parent run that would fit the parent's limit without the child's
    /// spend is denied, and a child reservation that fits its own budget but not the parent's is denied on the
    /// parent's and reserves on neither. A line of another run's budget that is absent is skipped: that run has
    /// no budget, and the reservation never creates it.
    /// </summary>
    [Fact]
    public async Task Clause_5_20_Budgets_AChildRunsReservation_ChargesItsAncestorRunsBudget()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesBudgets(store, out var budgets))
        {
            return;
        }
        var (parentRun, childRun) = (Guid.NewGuid(), Guid.NewGuid());
        var parentSlot = await LeaseRunSlotAsync(store, parentRun, T0);
        var childSlot = await LeaseRunSlotAsync(store, childRun, T0);
        var parent = Budget($"run:{parentRun:N}", limit: 10, workflowId: parentRun);
        var child = Budget($"run:{childRun:N}", limit: 6, workflowId: childRun);
        Assert.Equal(BudgetSetResult.Created, await budgets.SetBudgetAsync(parent, null, T0));

        var spend = Reservation(childSlot, 4, child, parent);
        Assert.IsType<BudgetReserveResult.Reserved>(await budgets.ReserveAsync(spend, T0));
        Assert.Equal((0L, 4L), await SpendAsync(budgets, child));
        Assert.Equal((0L, 4L), await SpendAsync(budgets, parent));
        Assert.Equal(BudgetCloseResult.Closed, await budgets.SettleAsync(spend.ReservationId, 3));
        Assert.Equal((3L, 0L), await SpendAsync(budgets, child));
        Assert.Equal((3L, 0L), await SpendAsync(budgets, parent));

        Assert.Equal(Exhausted(parent), await budgets.ReserveAsync(Reservation(parentSlot, 8, parent), T0));
        Assert.IsType<BudgetReserveResult.Reserved>(await budgets.ReserveAsync(Reservation(parentSlot, 7, parent), T0));
        Assert.Equal(Exhausted(parent), await budgets.ReserveAsync(Reservation(childSlot, 3, child, parent), T0));
        Assert.Equal((3L, 0L), await SpendAsync(budgets, child));
        Assert.Equal((3L, 7L), await SpendAsync(budgets, parent));

        var unbudgetedRun = Guid.NewGuid();
        await WorkflowAsync(store, unbudgetedRun);
        var unbudgeted = Budget($"run:{unbudgetedRun:N}", limit: 0, workflowId: unbudgetedRun);
        Assert.IsType<BudgetReserveResult.Reserved>(await budgets.ReserveAsync(Reservation(childSlot, 2, child, unbudgeted), T0));
        Assert.Empty(await budgets.GetBudgetsAsync([unbudgeted.BudgetKey]));
        Assert.Equal((3L, 2L), await SpendAsync(budgets, child));
    }

    /// <summary>
    /// Certifies what goes with a run. The purge that deletes a run's workflow first charges each of its
    /// reservations that is still reserved at its bound, as the reclaim would, so a shared budget never loses
    /// what a dead attempt may have spent. It then deletes the run-scoped budgets, the ones whose terms name that
    /// workflow, and the reservations, which are NotFound and never reclaimed. Definition, attribute, and global
    /// budgets, and the run budgets of other runs, stay with what they consumed.
    /// </summary>
    [Fact]
    public async Task Clause_5_20_Budgets_ThePurgeOfARun_DeletesItsRunBudgetsAndReservations_AndKeepsTheRest()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesBudgets(store, out var budgets))
        {
            return;
        }
        var (run, otherRun) = (Guid.NewGuid(), Guid.NewGuid());
        var slot = await LeaseRunSlotAsync(store, run, T0);
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(
            Workflow(otherRun, [WorkflowMember(queue: $"budget-{otherRun:N}", dueTime: T0.AddDays(10))]), T0));
        var runBudget = Budget($"run:{run:N}", workflowId: run);
        var otherRunBudget = Budget($"run:{otherRun:N}", workflowId: otherRun);
        var definition = Budget("definition:support-agent");
        var attribute = Budget("attribute:tenant=acme", BudgetMode.Soft, limit: 50);
        var global = Budget("global", BudgetMode.Soft, limit: null);
        NewBudget[] lines = [runBudget, definition, attribute, global];
        Assert.Equal(BudgetSetResult.Created, await budgets.SetBudgetAsync(otherRunBudget, null, T0));
        var spent = Reservation(slot, 10, lines);
        var open = Reservation(slot, 5, lines);
        Assert.IsType<BudgetReserveResult.Reserved>(await budgets.ReserveAsync(spent, T0));
        Assert.Equal(BudgetCloseResult.Closed, await budgets.SettleAsync(spent.ReservationId, 4));
        Assert.IsType<BudgetReserveResult.Reserved>(await budgets.ReserveAsync(open, T0));
        await store.ReportOutcomeAsync(slot.JobId, "w1", slot.Attempt, new JobOutcome.Success(), T0);

        while (await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddDays(1), maxJobs: 500) > 0)
        {
        }

        Assert.Null(await store.GetWorkflowAsync(run));
        Assert.NotNull(await store.GetWorkflowAsync(otherRun));
        var kept = await budgets.GetBudgetsAsync([.. lines.Append(otherRunBudget).Select(b => b.BudgetKey)]);
        Assert.Equal(
            [(attribute.BudgetKey, 9L, 0L), (definition.BudgetKey, 9L, 0L), (global.BudgetKey, 9L, 0L), (otherRunBudget.BudgetKey, 0L, 0L)],
            kept.Select(r => (r.BudgetKey, r.Consumed, r.Reserved)));
        Assert.Equal(BudgetCloseResult.NotFound, await budgets.SettleAsync(open.ReservationId, 1));
        Assert.Equal(BudgetCloseResult.NotFound, await budgets.ReleaseAsync(open.ReservationId));
        Assert.Equal(0, await budgets.ReclaimAsync(T0.AddDays(2), 32));
        Assert.Equal((9L, 0L), await SpendAsync(budgets, definition));
    }

    /// <summary>
    /// Certifies what goes with a job outside any workflow, which reserves under its own job id. Its budgets and
    /// reservations stay while the job does, also when the purge of another run deletes that run's budgets. Once
    /// the job is purged, a sweep charges each of its reservations still reserved at its bound, as the reclaim
    /// would, and deletes its reservations and the budgets that name the job, which are then NotFound. A purged
    /// job that left only reserved reservations and no budget of its own waits for the reclaim, and its reclaimed
    /// reservations go with a later sweep.
    /// </summary>
    [Fact]
    public async Task Clause_5_20_Budgets_AJobOutsideAnyWorkflow_KeepsItsBudgetsAndReservationsUntilItsPurge()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesBudgets(store, out var budgets))
        {
            return;
        }
        var slot = await LeaseSlotAsync(store, T0);
        var lone = await LeaseSlotAsync(store, T0);
        Assert.Null(slot.WorkflowId);
        var own = Budget($"job:{slot.JobId:N}", workflowId: slot.JobId);
        var shared = Budget("definition:standalone-agent");
        var spent = Reservation(slot, 10, own, shared);
        var open = Reservation(slot, 5, own, shared);
        var loneOpen = Reservation(lone, 3, shared);
        Assert.IsType<BudgetReserveResult.Reserved>(await budgets.ReserveAsync(spent, T0));
        Assert.Equal(BudgetCloseResult.Closed, await budgets.SettleAsync(spent.ReservationId, 4));
        Assert.IsType<BudgetReserveResult.Reserved>(await budgets.ReserveAsync(open, T0));
        Assert.IsType<BudgetReserveResult.Reserved>(await budgets.ReserveAsync(loneOpen, T0));
        var run = Guid.NewGuid();
        var runSlot = await LeaseRunSlotAsync(store, run, T0);
        await store.ReportOutcomeAsync(runSlot.JobId, "w1", runSlot.Attempt, new JobOutcome.Success(), T0);
        await PurgeAllAsync(store);

        Assert.Null(await store.GetWorkflowAsync(run));
        Assert.NotNull(await store.GetJobAsync(slot.JobId));
        Assert.Equal((4L, 5L), await SpendAsync(budgets, own));
        Assert.Equal((4L, 8L), await SpendAsync(budgets, shared));

        await store.ReportOutcomeAsync(slot.JobId, "w1", slot.Attempt, new JobOutcome.Success(), T0);
        await store.ReportOutcomeAsync(lone.JobId, "w1", lone.Attempt, new JobOutcome.Success(), T0);
        await PurgeAllAsync(store);

        Assert.Null(await store.GetJobAsync(slot.JobId));
        Assert.Empty(await budgets.GetBudgetsAsync([own.BudgetKey]));
        Assert.Equal((9L, 3L), await SpendAsync(budgets, shared));
        Assert.Equal(BudgetCloseResult.NotFound, await budgets.SettleAsync(open.ReservationId, 1));
        Assert.Equal(BudgetCloseResult.NotFound, await budgets.SettleAsync(spent.ReservationId, 1));

        Assert.Equal(1, await budgets.ReclaimAsync(T0.AddDays(2), 32));
        Assert.Equal((12L, 0L), await SpendAsync(budgets, shared));
        await PurgeAllAsync(store);
        Assert.Equal(BudgetCloseResult.NotFound, await budgets.SettleAsync(loneOpen.ReservationId, 1));
        Assert.Equal((12L, 0L), await SpendAsync(budgets, shared));

        static async Task PurgeAllAsync(IJobStore store)
        {
            while (await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddDays(1), maxJobs: 500) > 0)
            {
            }
        }
    }

    /// <summary>
    /// Certifies the decision a reservation funds. A Reserved reservation records its Allow effect decision in
    /// the same step, and a second reservation with that decision is AlreadyReserved and reserves nothing. A
    /// reservation that is Denied, or EpochMoved because a control moved the epoch since the decision, writes
    /// neither its lines, nor an absent budget, nor the decision. A decision of another job or another attempt,
    /// or one that is not an Allow effect decision, is rejected with an ArgumentException and writes nothing.
    /// </summary>
    [Fact]
    public async Task Clause_5_20_Budgets_AFundedDecision_IsRecordedWithTheReservation_OrNotAtAll()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesBudgets(store, out var budgets))
        {
            return;
        }
        var controls = Assert.IsAssignableFrom<IAgentControlStore>(store);
        var audit = Assert.IsAssignableFrom<IGovernanceAuditStore>(store);
        async Task<IReadOnlyList<GovernanceRecordRow>> RecordsAsync(JobRecord slot)
            => await audit.ListGovernanceRecordsAsync(new GovernanceRecordQuery { ExecutionId = slot.JobId });
        var (budget, absent) = (Budget("decision", limit: 10), Budget("decision-absent"));
        var epoch = await controls.ReadControlEpochAsync();

        var slot = await LeaseSlotAsync(store, T0);
        var funded = Reservation(slot, 4, budget) with { Decision = Decision(slot, epoch) };
        Assert.IsType<BudgetReserveResult.Reserved>(await budgets.ReserveAsync(funded, T0));
        var recorded = Assert.Single(await RecordsAsync(slot)).Record;
        Assert.Equal((funded.Decision!.RecordId, GovernanceDecision.Allow), (recorded.RecordId, recorded.Decision));
        Assert.IsType<BudgetReserveResult.AlreadyReserved>(await budgets.ReserveAsync(funded with { ReservationId = Guid.NewGuid() }, T0));
        Assert.Equal((0L, 4L), await SpendAsync(budgets, budget));

        var denied = await LeaseSlotAsync(store, T0);
        Assert.Equal(Exhausted(budget), await budgets.ReserveAsync(Reservation(denied, 7, absent, budget) with { Decision = Decision(denied, epoch) }, T0));
        Assert.Empty(await RecordsAsync(denied));

        var moved = await LeaseSlotAsync(store, T0);
        Assert.Equal(ControlApplyResult.Applied, await controls.ApplyControlAsync(Control(), null, T0));
        Assert.IsType<BudgetReserveResult.EpochMoved>(
            await budgets.ReserveAsync(Reservation(moved, 1, absent, budget) with { Decision = Decision(moved, epoch) }, T0));
        Assert.Empty(await RecordsAsync(moved));
        Assert.Empty(await budgets.GetBudgetsAsync([absent.BudgetKey]));
        Assert.Equal((0L, 4L), await SpendAsync(budgets, budget));

        epoch = await controls.ReadControlEpochAsync();
        var other = await LeaseSlotAsync(store, T0);
        var reservation = Reservation(other, 1, absent, budget);
        GovernanceRecord[] mismatched =
        [
            Decision(slot, epoch),
            Decision(other, epoch, attempt: other.Attempt + 1),
            Decision(other, epoch, GovernanceDecision.Deny),
            Decision(other, epoch) with { Kind = GovernanceRecordKind.Outcome },
        ];
        foreach (var decision in mismatched)
        {
            await Assert.ThrowsAnyAsync<ArgumentException>(async () => await budgets.ReserveAsync(reservation with { Decision = decision }, T0));
        }
        Assert.Empty(await RecordsAsync(other));
        Assert.Empty(await budgets.GetBudgetsAsync([absent.BudgetKey]));
        Assert.Equal((0L, 4L), await SpendAsync(budgets, budget));

        Assert.IsType<BudgetReserveResult.Reserved>(await budgets.ReserveAsync(reservation with { Decision = Decision(other, epoch) }, T0));
        Assert.Single(await RecordsAsync(other));
    }

    /// <summary>
    /// Certifies that the decision a reservation funds uses its approval once, as a recorded decision does. Two
    /// reservations of one action, in two executions, fund decisions that name one approval and both reserve. A
    /// reservation whose decision names an approval that a decision of another action names, recorded or funded,
    /// is ApprovalUsed and writes neither its lines, nor an absent budget, nor the decision, and a decision write
    /// that names an approval a funded decision of another action names is ApprovalUsed too. In a caller
    /// transaction, a use that is still open counts, and once it rolls back the approval is free.
    /// </summary>
    [Fact]
    public async Task Clause_5_20_Budgets_AFundedDecision_UsesItsApprovalForOneActionOnly()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesBudgets(store, out var budgets))
        {
            return;
        }
        var audit = Assert.IsAssignableFrom<IGovernanceAuditStore>(store);
        async Task<IReadOnlyList<GovernanceRecordRow>> RecordsAsync(JobRecord slot)
            => await audit.ListGovernanceRecordsAsync(new GovernanceRecordQuery { ExecutionId = slot.JobId });
        var (budget, absent) = (Budget("approval", limit: 100), Budget("approval-absent"));
        var epoch = await Assert.IsAssignableFrom<IAgentControlStore>(store).ReadControlEpochAsync();
        BudgetReservation Funding(JobRecord slot, Guid approval, Guid? action = null)
            => Reservation(slot, 1, absent, budget) with { Decision = Decision(slot, epoch) with { ActionId = action ?? slot.JobId, ApprovalId = approval } };

        var (approval, recorded) = (Guid.NewGuid(), Guid.NewGuid());
        var (first, again, other, decided) =
            (await LeaseSlotAsync(store, T0), await LeaseSlotAsync(store, T0), await LeaseSlotAsync(store, T0), await LeaseSlotAsync(store, T0));
        Assert.Equal(GovernanceWriteResult.Recorded, await audit.RecordDecisionAsync(Decision(decided, epoch) with { ApprovalId = recorded }, T0));
        Assert.IsType<BudgetReserveResult.ApprovalUsed>(await budgets.ReserveAsync(Funding(other, recorded), T0));
        Assert.Empty(await budgets.GetBudgetsAsync([absent.BudgetKey, budget.BudgetKey]));

        Assert.IsType<BudgetReserveResult.Reserved>(await budgets.ReserveAsync(Funding(first, approval), T0));
        Assert.IsType<BudgetReserveResult.Reserved>(await budgets.ReserveAsync(Funding(again, approval, first.JobId), T0));
        Assert.Equal(approval, Assert.Single(await RecordsAsync(again)).Record.ApprovalId);
        Assert.IsType<BudgetReserveResult.ApprovalUsed>(await budgets.ReserveAsync(Funding(other, approval), T0));
        Assert.Equal(GovernanceWriteResult.ApprovalUsed, await audit.RecordDecisionAsync(Decision(other, epoch) with { ApprovalId = approval }, T0));
        Assert.Empty(await RecordsAsync(other));
        Assert.Equal((0L, 2L), await SpendAsync(budgets, budget));
        Assert.IsType<BudgetReserveResult.Reserved>(await budgets.ReserveAsync(Funding(other, Guid.NewGuid()), T0));

        if (!store.SupportsTransactionalEnqueue)
        {
            return;
        }
        var (open, openFunded) = (Guid.NewGuid(), Guid.NewGuid());
        var (holder, waiter, funder, writer) =
            (await LeaseSlotAsync(store, T0), await LeaseSlotAsync(store, T0), await LeaseSlotAsync(store, T0), await LeaseSlotAsync(store, T0));
        using (var transaction = BeginTransaction(store))
        {
            Assert.Equal(GovernanceWriteResult.Recorded, await audit.RecordDecisionAsync(Decision(holder, epoch) with { ApprovalId = open }, T0, transaction));
            Assert.IsType<BudgetReserveResult.ApprovalUsed>(await budgets.ReserveAsync(Funding(waiter, open), T0, transaction));
            Assert.IsType<BudgetReserveResult.Reserved>(await budgets.ReserveAsync(Funding(funder, openFunded), T0, transaction));
            Assert.Equal(
                GovernanceWriteResult.ApprovalUsed,
                await audit.RecordDecisionAsync(Decision(writer, epoch) with { ApprovalId = openFunded }, T0, transaction));
            transaction.Rollback();
        }
        Assert.IsType<BudgetReserveResult.Reserved>(await budgets.ReserveAsync(Funding(waiter, open), T0));
        Assert.Equal(GovernanceWriteResult.Recorded, await audit.RecordDecisionAsync(Decision(writer, epoch) with { ApprovalId = openFunded }, T0));
    }

    /// <summary>
    /// Certifies that a reserve, a settle, a release, and a budget change in a caller transaction commit or roll
    /// back with it. After a rollback nothing changed, not even an absent budget, and the reservation id is free;
    /// after a commit the change and the change's job are there. A reserve that funds a decision commits both
    /// the reservation and the decision, and one whose decision the same transaction recorded already is
    /// AlreadyReserved and reserves nothing.
    /// </summary>
    [Fact]
    public async Task Clause_5_20_Budgets_WritesCommitAndRollBackWithTheCallersTransaction()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesBudgets(store, out var budgets) || !store.SupportsTransactionalEnqueue)
        {
            return;
        }
        var budget = Budget("transaction");
        var slot = await LeaseSlotAsync(store, T0);
        var reservation = Reservation(slot, 10, budget);

        using (var transaction = BeginTransaction(store))
        {
            Assert.IsType<BudgetReserveResult.Reserved>(await budgets.ReserveAsync(reservation, T0, transaction));
            transaction.Rollback();
        }
        Assert.Empty(await budgets.GetBudgetsAsync([budget.BudgetKey]));
        using (var transaction = BeginTransaction(store))
        {
            Assert.IsType<BudgetReserveResult.Reserved>(await budgets.ReserveAsync(reservation, T0, transaction));
            transaction.Commit();
        }
        Assert.Equal((0L, 10L), await SpendAsync(budgets, budget));

        using (var transaction = BeginTransaction(store))
        {
            Assert.Equal(BudgetCloseResult.Closed, await budgets.SettleAsync(reservation.ReservationId, 4, transaction));
            transaction.Rollback();
        }
        Assert.Equal((0L, 10L), await SpendAsync(budgets, budget));
        using (var transaction = BeginTransaction(store))
        {
            Assert.Equal(BudgetCloseResult.Closed, await budgets.SettleAsync(reservation.ReservationId, 4, transaction));
            transaction.Commit();
        }
        Assert.Equal((4L, 0L), await SpendAsync(budgets, budget));

        var released = Reservation(slot, 5, budget);
        Assert.IsType<BudgetReserveResult.Reserved>(await budgets.ReserveAsync(released, T0));
        using (var transaction = BeginTransaction(store))
        {
            Assert.Equal(BudgetCloseResult.Closed, await budgets.ReleaseAsync(released.ReservationId, transaction));
            transaction.Rollback();
        }
        Assert.Equal((4L, 5L), await SpendAsync(budgets, budget));
        using (var transaction = BeginTransaction(store))
        {
            Assert.Equal(BudgetCloseResult.Closed, await budgets.ReleaseAsync(released.ReservationId, transaction));
            transaction.Commit();
        }
        Assert.Equal((4L, 0L), await SpendAsync(budgets, budget));

        var audit = Assert.IsAssignableFrom<IGovernanceAuditStore>(store);
        var epoch = await Assert.IsAssignableFrom<IAgentControlStore>(store).ReadControlEpochAsync();
        var fundedSlot = await LeaseSlotAsync(store, T0);
        var funded = Reservation(fundedSlot, 3, budget) with { Decision = Decision(fundedSlot, epoch) };
        using (var transaction = BeginTransaction(store))
        {
            Assert.IsType<BudgetReserveResult.Reserved>(await budgets.ReserveAsync(funded, T0, transaction));
            transaction.Commit();
        }
        Assert.Single(await audit.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RecordId = funded.Decision!.RecordId }));
        Assert.Equal((4L, 3L), await SpendAsync(budgets, budget));
        Assert.Equal(BudgetCloseResult.Closed, await budgets.SettleAsync(funded.ReservationId, 3));
        Assert.Equal((7L, 0L), await SpendAsync(budgets, budget));

        var recordedSlot = await LeaseSlotAsync(store, T0);
        var recorded = Reservation(recordedSlot, 3, budget) with { Decision = Decision(recordedSlot, epoch) };
        using (var transaction = BeginTransaction(store))
        {
            Assert.Equal(GovernanceWriteResult.Recorded, await audit.RecordDecisionAsync(recorded.Decision!, T0, transaction));
            Assert.IsType<BudgetReserveResult.AlreadyReserved>(await budgets.ReserveAsync(recorded, T0, transaction));
            transaction.Commit();
        }
        Assert.Single(await audit.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RecordId = recorded.Decision!.RecordId }));
        Assert.Equal((7L, 0L), await SpendAsync(budgets, budget));
        Assert.Equal(BudgetCloseResult.NotFound, await budgets.SettleAsync(recorded.ReservationId, 1));

        var raised = budget with { Limit = 200 };
        var (rolledBackJob, committedJob) = (Job(), Job());
        using (var transaction = BeginTransaction(store))
        {
            Assert.Equal(BudgetSetResult.Changed, await budgets.SetBudgetAsync(raised, rolledBackJob, T0, transaction));
            transaction.Rollback();
        }
        Assert.Equal(100L, Assert.Single(await budgets.GetBudgetsAsync([budget.BudgetKey])).Limit);
        Assert.Null(await store.GetJobAsync(rolledBackJob.JobId));
        using (var transaction = BeginTransaction(store))
        {
            Assert.Equal(BudgetSetResult.Changed, await budgets.SetBudgetAsync(raised, committedJob, T0, transaction));
            transaction.Commit();
        }
        Assert.Equal(200L, Assert.Single(await budgets.GetBudgetsAsync([budget.BudgetKey])).Limit);
        Assert.NotNull(await store.GetJobAsync(committedJob.JobId));
    }

    /// <summary>
    /// Certifies a budget change. A set creates a budget with its terms and consumed 0, changes the mode or the
    /// limit of an existing one and keeps what it consumed and reserved, is Unchanged for the same terms, and is a
    /// Conflict that changes nothing when the budget counts another unit or names another workflow. A set whose
    /// terms name a workflow that does not exist is NotFound and writes nothing. Its job is enqueued only when it
    /// Created or Changed. A raised limit lets in the reservation it denied before.
    /// </summary>
    [Fact]
    public async Task Clause_5_20_Budgets_ASetCreatesOrChangesABudget_KeepsItsSpend_AndEnqueuesItsJobOnlyThen()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesBudgets(store, out var budgets))
        {
            return;
        }
        var (run, otherRun) = (Guid.NewGuid(), Guid.NewGuid());
        await WorkflowAsync(store, run);
        await WorkflowAsync(store, otherRun);
        var budget = Budget("set", limit: 5, workflowId: run);
        async Task<BudgetRow> RowAsync() => Assert.Single(await budgets.GetBudgetsAsync([budget.BudgetKey]));
        var (createdJob, unchangedJob, otherUnitJob, otherRunJob, changedJob, modeJob) = (Job(), Job(), Job(), Job(), Job(), Job());

        var missingJob = Job();
        var missing = Budget("set-missing", workflowId: Guid.NewGuid());
        Assert.Equal(BudgetSetResult.NotFound, await budgets.SetBudgetAsync(missing, missingJob, T0));
        Assert.Empty(await budgets.GetBudgetsAsync([missing.BudgetKey]));
        Assert.Null(await store.GetJobAsync(missingJob.JobId));

        Assert.Equal(BudgetSetResult.Created, await budgets.SetBudgetAsync(budget, createdJob, T0));
        var created = await RowAsync();
        Assert.Equal(
            (budget.BudgetKey, BudgetMode.Hard, "tokens", (long?)5, (Guid?)run, 0L, 0L),
            (created.BudgetKey, created.Mode, created.Unit, created.Limit, created.WorkflowId, created.Consumed, created.Reserved));
        Assert.NotNull(await store.GetJobAsync(createdJob.JobId));

        var spent = Reservation(await LeaseSlotAsync(store, T0), 3, budget);
        Assert.IsType<BudgetReserveResult.Reserved>(await budgets.ReserveAsync(spent, T0));
        Assert.Equal(BudgetCloseResult.Closed, await budgets.SettleAsync(spent.ReservationId, 3));
        var denied = Reservation(await LeaseSlotAsync(store, T0), 4, budget);
        Assert.Equal(Exhausted(budget), await budgets.ReserveAsync(denied, T0));

        Assert.Equal(BudgetSetResult.Unchanged, await budgets.SetBudgetAsync(budget, unchangedJob, T0));
        Assert.Equal(BudgetSetResult.Conflict, await budgets.SetBudgetAsync(budget with { Unit = "usd-micros", Limit = 50 }, otherUnitJob, T0));
        Assert.Equal(BudgetSetResult.Conflict, await budgets.SetBudgetAsync(budget with { WorkflowId = otherRun, Limit = 50 }, otherRunJob, T0));
        var kept = await RowAsync();
        Assert.Equal((created.Mode, created.Unit, created.Limit, created.WorkflowId, 3L), (kept.Mode, kept.Unit, kept.Limit, kept.WorkflowId, kept.Consumed));
        foreach (var job in new[] { unchangedJob, otherUnitJob, otherRunJob })
        {
            Assert.Null(await store.GetJobAsync(job.JobId));
        }

        Assert.Equal(BudgetSetResult.Changed, await budgets.SetBudgetAsync(budget with { Limit = 10 }, changedJob, T0));
        var raised = await RowAsync();
        Assert.Equal(((long?)10, 3L, 0L), (raised.Limit, raised.Consumed, raised.Reserved));
        Assert.NotNull(await store.GetJobAsync(changedJob.JobId));
        Assert.IsType<BudgetReserveResult.Reserved>(await budgets.ReserveAsync(denied, T0));

        Assert.Equal(BudgetSetResult.Changed, await budgets.SetBudgetAsync(budget with { Mode = BudgetMode.Soft, Limit = 10 }, modeJob, T0));
        var soft = await RowAsync();
        Assert.Equal((BudgetMode.Soft, 3L, 4L), (soft.Mode, soft.Consumed, soft.Reserved));
        Assert.NotNull(await store.GetJobAsync(modeJob.JobId));
    }

    /// <summary>
    /// Certifies the terms. A line creates its absent budget from its own terms, and an existing budget keeps its
    /// own mode and limit whatever the line says. Terms that are not valid are rejected with an ArgumentException
    /// and write nothing: a Hard budget with no limit, a negative limit, a key or a unit that is empty, too long,
    /// or not visible ASCII, a reservation with no line, two lines with one key, lines of two units, a line in
    /// another unit than its existing budget, or a negative bound. A set with invalid terms, a negative actual,
    /// and a reclaim limit below 1 are rejected too.
    /// </summary>
    [Fact]
    public async Task Clause_5_20_Budgets_ALineCreatesAnAbsentBudgetFromItsTerms_AndInvalidTermsWriteNothing()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesBudgets(store, out var budgets))
        {
            return;
        }
        var slot = await LeaseSlotAsync(store, T0);
        var run = slot.WorkflowId ?? slot.JobId;
        var created = Budget("terms-created", BudgetMode.Soft, limit: 50, workflowId: run);
        var existing = Budget("terms-existing");
        Assert.Equal(BudgetSetResult.Created, await budgets.SetBudgetAsync(existing, null, T0));

        var reservation = Reservation(slot, 10, created, existing with { Mode = BudgetMode.Soft, Limit = 1 });
        Assert.IsType<BudgetReserveResult.Reserved>(await budgets.ReserveAsync(reservation, T0));
        Assert.Equal(
            [
                (created.BudgetKey, BudgetMode.Soft, "tokens", (long?)50, (Guid?)run, 0L, 10L),
                (existing.BudgetKey, BudgetMode.Hard, "tokens", (long?)100, (Guid?)null, 0L, 10L),
            ],
            (await budgets.GetBudgetsAsync([existing.BudgetKey, created.BudgetKey]))
                .Select(r => (r.BudgetKey, r.Mode, r.Unit, r.Limit, r.WorkflowId, r.Consumed, r.Reserved)));

        var valid = Budget("terms-valid");
        BudgetReservation[] invalid =
        [
            Reservation(slot, 1),
            Reservation(slot, 1, Budget("terms-hard", limit: null)),
            Reservation(slot, 1, Budget("terms-negative", BudgetMode.Soft, limit: -1)),
            Reservation(slot, 1, Budget("")),
            Reservation(slot, 1, Budget("terms key")),
            Reservation(slot, 1, Budget("terms-café")),
            Reservation(slot, 1, Budget(new string('k', NewBudget.MaxKeyLength + 1))),
            Reservation(slot, 1, Budget("terms-unit", unit: "")),
            Reservation(slot, 1, Budget("terms-unit", unit: new string('u', NewBudget.MaxUnitLength + 1))),
            Reservation(slot, 1, valid, Budget("terms-usd", unit: "usd-micros")),
            Reservation(slot, 1, valid, valid),
            Reservation(slot, 1, valid, existing with { Unit = "usd-micros" }),
            Reservation(slot, -1, valid),
        ];
        foreach (var bad in invalid)
        {
            await Assert.ThrowsAnyAsync<ArgumentException>(async () => await budgets.ReserveAsync(bad, T0));
        }
        await Assert.ThrowsAnyAsync<ArgumentException>(async () => await budgets.SetBudgetAsync(Budget("terms-hard", limit: null), Job(), T0));
        await Assert.ThrowsAnyAsync<ArgumentException>(async () => await budgets.SetBudgetAsync(Budget("terms key"), Job(), T0));
        await Assert.ThrowsAnyAsync<ArgumentOutOfRangeException>(async () => await budgets.SettleAsync(reservation.ReservationId, -1));
        await Assert.ThrowsAnyAsync<ArgumentOutOfRangeException>(async () => await budgets.ReclaimAsync(T0, 0));

        Assert.Empty(await budgets.GetBudgetsAsync([valid.BudgetKey, "terms-hard", "terms-negative", "terms-unit", "terms-usd"]));
        Assert.Equal((0L, 10L), await SpendAsync(budgets, existing));
        Assert.IsType<BudgetReserveResult.Reserved>(await budgets.ReserveAsync(invalid[^1] with { Bound = 1 }, T0));
    }

    /// <summary>
    /// Certifies that a run's own budgets are written with its start. A start with budgets creates each with its
    /// terms and consumed 0, in the start's transaction: a rolled-back start and a rejected start create none. A
    /// budget that names another workflow, or two budgets with one key, are rejected with an ArgumentException and
    /// write nothing, not even the run.
    /// </summary>
    [Fact]
    public async Task Clause_5_20_Budgets_ARunsOwnBudgets_AreCreatedWithItsStart()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesBudgets(store, out var budgets))
        {
            return;
        }
        var index = Assert.IsAssignableFrom<IRunIndexStore>(store);
        async Task<WorkflowEnqueueResult> StartAsync(Guid run, IReadOnlyCollection<NewBudget> owned, DbTransaction? transaction = null)
            => await index.StartRunAsync(Workflow(run, [WorkflowMember(queue: $"budget-{run:N}")]), T0, BlobAddress(30), BlobContent(4), [], owned, transaction);

        var run = Guid.NewGuid();
        var (tokens, cents) = (Budget($"run:{run:N}/tokens", limit: 50, workflowId: run), Budget($"run:{run:N}/cents", BudgetMode.Soft, limit: 9, unit: "cents", workflowId: run));
        Assert.Equal(WorkflowEnqueueResult.Ok, await StartAsync(run, [tokens, cents]));
        Assert.Equal(
            [(cents.BudgetKey, BudgetMode.Soft, (long?)9, (Guid?)run, 0L), (tokens.BudgetKey, BudgetMode.Hard, (long?)50, (Guid?)run, 0L)],
            (await budgets.GetBudgetsAsync([tokens.BudgetKey, cents.BudgetKey])).Select(r => (r.BudgetKey, r.Mode, r.Limit, r.WorkflowId, r.Consumed)));

        var rejected = Budget($"run:{run:N}/rejected", workflowId: run);
        Assert.Equal(WorkflowEnqueueResult.DuplicateWorkflow, await StartAsync(run, [rejected]));
        Assert.Empty(await budgets.GetBudgetsAsync([rejected.BudgetKey]));

        var other = Guid.NewGuid();
        var foreign = Budget($"run:{other:N}/foreign", workflowId: run);
        await Assert.ThrowsAnyAsync<ArgumentException>(async () => await StartAsync(other, [foreign]));
        var twice = Budget($"run:{other:N}/twice", workflowId: other);
        await Assert.ThrowsAnyAsync<ArgumentException>(async () => await StartAsync(other, [twice, twice with { Limit = 1 }]));
        Assert.Null(await store.GetWorkflowAsync(other));
        Assert.Empty(await budgets.GetBudgetsAsync([foreign.BudgetKey, twice.BudgetKey]));

        if (!store.SupportsTransactionalEnqueue)
        {
            return;
        }
        var owned = Budget($"run:{other:N}/owned", workflowId: other);
        using (var transaction = BeginTransaction(store))
        {
            Assert.Equal(WorkflowEnqueueResult.Ok, await StartAsync(other, [owned], transaction));
            transaction.Rollback();
        }
        Assert.Empty(await budgets.GetBudgetsAsync([owned.BudgetKey]));
        using (var transaction = BeginTransaction(store))
        {
            Assert.Equal(WorkflowEnqueueResult.Ok, await StartAsync(other, [owned], transaction));
            transaction.Commit();
        }
        Assert.Equal((0L, 0L), await SpendAsync(budgets, owned));
    }
}
