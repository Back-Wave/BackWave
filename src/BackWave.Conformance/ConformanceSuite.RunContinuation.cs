using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using BackWave.Storage;

namespace BackWave.Conformance;

public abstract partial class ConformanceSuite
{
    // ── §5.21 Run continuation ──────────────────────────────────────────────────

    /// <summary>
    /// Gates a run continuation clause on <see cref="ConformanceCapabilities.RunContinuation"/>. Fails the clause
    /// when the declaration and the store disagree, in either direction, or when the store continues runs but
    /// lacks a capability whose rows a continuation writes or moves; otherwise writes the "skipped" line when the
    /// capability is not declared.
    /// </summary>
    private bool ProvidesRunContinuation(
        IJobStore store, [NotNullWhen(true)] out IRunContinuationStore? continuation, [CallerMemberName] string clause = "")
    {
        continuation = store as IRunContinuationStore;
        var declared = Capabilities.HasFlag(ConformanceCapabilities.RunContinuation);
        if (declared && continuation is null)
        {
            Assert.Fail(
                $"{clause}: {nameof(Capabilities)} declares {ConformanceCapabilities.RunContinuation}, but the store does "
                + $"not implement {nameof(IRunContinuationStore)}. Implement it, or drop "
                + $"{ConformanceCapabilities.RunContinuation} from {nameof(Capabilities)}.");
        }
        if (continuation is not null && !declared)
        {
            Assert.Fail(
                $"{clause}: the store implements {nameof(IRunContinuationStore)}, but {nameof(Capabilities)} does not "
                + $"declare {ConformanceCapabilities.RunContinuation}. Add {ConformanceCapabilities.RunContinuation} to "
                + $"{nameof(Capabilities)}.");
        }
        if (continuation is not null && store is not (IRunIndexStore and IStateBlobStore and ISignalInboxStore and IBudgetStore))
        {
            Assert.Fail(
                $"{clause}: the store implements {nameof(IRunContinuationStore)} but not every one of {nameof(IRunIndexStore)}, "
                + $"{nameof(IStateBlobStore)}, {nameof(ISignalInboxStore)}, and {nameof(IBudgetStore)}, whose rows a continuation "
                + "writes or moves.");
        }
        return Declares(ConformanceCapabilities.RunContinuation, clause);
    }

    /// <summary>
    /// Starts a run with a state at <c>BlobAddress(50)</c>, a tenant row, and the given budgets, and leases its one
    /// member, the slot that rolls the run over.
    /// </summary>
    private static Task<(Guid RunId, JobRecord Slot)> StartRunToContinueAsync(IJobStore store, params NewBudget[] budgets)
        => StartRunToContinueAsync(store, Guid.NewGuid(), budgets);

    /// <summary>Starts run <paramref name="runId"/> as <see cref="StartRunToContinueAsync(IJobStore, NewBudget[])"/> does.</summary>
    private static async Task<(Guid RunId, JobRecord Slot)> StartRunToContinueAsync(IJobStore store, Guid runId, params NewBudget[] budgets)
    {
        var slot = WorkflowMember(queue: ContinueQueue(runId));
        Assert.Equal(WorkflowEnqueueResult.Ok, await ((IRunIndexStore)store).StartRunAsync(
            Workflow(runId, [slot]), T0, BlobAddress(50), BlobContent(40, seed: 50),
            [new("tenant", Tenant(runId)), new(RunAttribute.RunKey, runId.ToString("D"))], budgets));
        return (runId, Assert.Single(await ClaimAsync(store, T0, queue: slot.Queue)));
    }

    private static string ContinueQueue(Guid runId) => $"continue-{runId:N}";

    private static string Tenant(Guid runId) => $"acme-{runId:N}";

    /// <summary>A continuation of <paramref name="runId"/> from <paramref name="from"/> into a new segment of one root member.</summary>
    private static RunContinuation Continuation(Guid runId, Guid from, Guid? segment = null) => new()
    {
        RunId = runId,
        From = from,
        Segment = Workflow(segment ?? Guid.NewGuid(), [WorkflowMember(queue: ContinueQueue(runId))]),
        Attributes = [new("tenant", Tenant(runId))],
        States = [BlobAddress(50)],
        OutputAddress = BlobAddress(60),
        Output = BlobContent(30, seed: 60),
    };

    private static async Task AssertNotContinuedAsync(IJobStore store, Guid runId, RunContinuation continuation)
    {
        var index = (IRunIndexStore)store;
        Assert.Null(await store.GetWorkflowAsync(continuation.Segment.WorkflowId));
        Assert.Equal([continuation.From], await index.FindRunsAsync(RunAttribute.RunKey, runId.ToString("D"), null, 10));
        Assert.Equal([continuation.From], await index.FindRunsAsync("tenant", Tenant(runId), null, 10));
        Assert.Empty(await index.GetRunAttributesAsync(continuation.Segment.WorkflowId));
        Assert.Null(await ((IStateBlobStore)store).GetStateBlobAsync(continuation.Segment.WorkflowId, continuation.OutputAddress));
    }

    /// <summary>
    /// Certifies that a continuation writes the new segment with a claimable root member, a copy of each state the
    /// run goes on with, the output, and the segment's index rows with <c>$run</c> = the run id, so a lookup by the
    /// run or by an attribute finds both segments.
    /// </summary>
    [Fact]
    public async Task Clause_5_21_RunContinuation_AContinue_WritesTheSegmentItsStatesItsOutputAndItsRows()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunContinuation(store, out var runs))
        {
            return;
        }
        var (index, blobs) = ((IRunIndexStore)store, (IStateBlobStore)store);
        var (runId, _) = await StartRunToContinueAsync(store);
        var continuation = Continuation(runId, runId);
        var segment = continuation.Segment.WorkflowId;

        Assert.Equal(WorkflowEnqueueResult.Ok, await runs.ContinueRunAsync(continuation, T0));

        var root = Assert.Single(continuation.Segment.Members);
        Assert.Equal(root.JobId, Assert.Single((await store.GetWorkflowAsync(segment))!.Members).JobId);
        Assert.Equal(root.JobId, Assert.Single(await ClaimAsync(store, T0, queue: root.Queue)).JobId);
        Assert.Equal(BlobContent(40, seed: 50), Assert.NotNull(await blobs.GetStateBlobAsync(segment, BlobAddress(50))).ToArray());
        Assert.Equal(BlobContent(30, seed: 60), Assert.NotNull(await blobs.GetStateBlobAsync(segment, BlobAddress(60))).ToArray());
        Assert.Equal(new HashSet<Guid> { runId, segment }, (await index.FindRunsAsync(RunAttribute.RunKey, runId.ToString("D"), null, 10)).ToHashSet());
        Assert.Equal(new HashSet<Guid> { runId, segment }, (await index.FindRunsAsync("tenant", Tenant(runId), null, 10)).ToHashSet());
        Assert.Equal(
            [(RunAttribute.RunKey, runId.ToString("D")), ("tenant", Tenant(runId))],
            (await index.GetRunAttributesAsync(segment)).Select(row => (row.Key, row.Value)));
    }

    /// <summary>
    /// Certifies the signals: every unconsumed signal of the old segment moves to the new segment in its order, the
    /// consumed one stays and still dedupes its key for the run, a post to the old segment after the continuation is
    /// stored in the new one, and the new segment's slot claims the oldest unconsumed signal first.
    /// </summary>
    [Fact]
    public async Task Clause_5_21_RunContinuation_MovesEveryUnconsumedSignalInOrder_AndAPostToTheOldSegmentReachesTheNewOne()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunContinuation(store, out var runs))
        {
            return;
        }
        var inbox = (ISignalInboxStore)store;
        var (runId, slot) = await StartRunToContinueAsync(store);
        var taken = Signal(runId, "taken", content: 1);
        Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(taken, T0));
        Assert.IsType<WaitDecision.Claimed>(await inbox.DecideAsync(WaitFor(runId, slot.JobId), T0));
        var first = Signal(runId, "first", content: 3);
        var second = Signal(runId, "second", content: 5);
        Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(first, T0));
        Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(second, T0));
        var continuation = Continuation(runId, runId);
        var segment = continuation.Segment.WorkflowId;

        Assert.Equal(WorkflowEnqueueResult.Ok, await runs.ContinueRunAsync(continuation, T0));

        Assert.Equal([taken.SignalId], (await inbox.ListSignalsAsync(runId)).Select(s => s.SignalId));
        Assert.Equal([first.SignalId, second.SignalId], (await inbox.ListSignalsAsync(segment)).Select(s => s.SignalId));
        Assert.All(await inbox.ListSignalsAsync(segment), s => Assert.Equal(segment, s.WorkflowId));
        var late = Signal(runId, "late", content: 7);
        Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(late, T0));
        Assert.Equal([first.SignalId, second.SignalId, late.SignalId], (await inbox.ListSignalsAsync(segment)).Select(s => s.SignalId));
        Assert.Equal([taken.SignalId], (await inbox.ListSignalsAsync(runId)).Select(s => s.SignalId));
        Assert.Equal(SignalPostResult.AlreadyPresent, await inbox.PostSignalAsync(Signal(segment, "taken", content: 1, runId: runId), T0));

        var root = Assert.Single(await ClaimAsync(store, T0, queue: ContinueQueue(runId)));
        var claimed = Assert.IsType<WaitDecision.Claimed>(await inbox.DecideAsync(WaitFor(segment, root.JobId), T0));
        Assert.Equal(first.SignalId, claimed.Signal.SignalId);
    }

    /// <summary>
    /// Certifies that a continuation moves no consumed signal: a signal a slot took and one it denied stay in the old
    /// segment with their claims, the slot reads its claim back there, and a repeat of either is still
    /// <see cref="SignalPostResult.AlreadyPresent"/> and stores nothing in the new segment.
    /// </summary>
    [Fact]
    public async Task Clause_5_21_RunContinuation_MovesNoConsumedSignal_AndTheSlotThatTookOneReadsItBack()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunContinuation(store, out var runs))
        {
            return;
        }
        var inbox = (ISignalInboxStore)store;
        var (runId, slot) = await StartRunToContinueAsync(store);
        var denied = Signal(runId, "denied", content: 1);
        var taken = Signal(runId, "taken", content: 3);
        Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(denied, T0));
        Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(taken, T0));
        Assert.Equal(denied.SignalId, Assert.IsType<WaitDecision.Claimed>(await inbox.DecideAsync(WaitFor(runId, slot.JobId), T0)).Signal.SignalId);
        Assert.Equal(SignalDenyResult.Denied, await inbox.DenySignalAsync(runId, slot.JobId, denied.SignalId, T0));
        Assert.Equal(taken.SignalId, Assert.IsType<WaitDecision.Claimed>(await inbox.DecideAsync(WaitFor(runId, slot.JobId), T0)).Signal.SignalId);
        var pending = Signal(runId, "pending", content: 5);
        Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(pending, T0));
        var continuation = Continuation(runId, runId);
        var segment = continuation.Segment.WorkflowId;

        Assert.Equal(WorkflowEnqueueResult.Ok, await runs.ContinueRunAsync(continuation, T0));

        Assert.Equal(
            [(denied.SignalId, SignalDisposition.Denied), (taken.SignalId, SignalDisposition.Consumed)],
            (await inbox.ListSignalsAsync(runId)).Select(s => (s.SignalId, s.Disposition!.Value)));
        Assert.All(await inbox.ListSignalsAsync(runId), s => Assert.Equal((runId, slot.JobId), (s.WorkflowId, s.ConsumedBy!.Value)));
        Assert.Equal([pending.SignalId], (await inbox.ListSignalsAsync(segment)).Select(s => s.SignalId));
        Assert.Equal(taken.SignalId, Assert.IsType<WaitDecision.Claimed>(await inbox.DecideAsync(WaitFor(runId, slot.JobId), T0)).Signal.SignalId);
        Assert.Equal(SignalPostResult.AlreadyPresent, await inbox.PostSignalAsync(Signal(segment, "denied", content: 1, runId: runId), T0));
        Assert.Equal(SignalPostResult.AlreadyPresent, await inbox.PostSignalAsync(Signal(segment, "taken", content: 3, runId: runId), T0));
        Assert.Equal([pending.SignalId], (await inbox.ListSignalsAsync(segment)).Select(s => s.SignalId));
    }

    /// <summary>
    /// Certifies that a continuation moves no expired signal: an unconsumed signal whose expiry has passed stays in
    /// the old segment, so a continue moves at most the run's pending signals, and its dedupe key is free in the new
    /// segment.
    /// </summary>
    [Fact]
    public async Task Clause_5_21_RunContinuation_LeavesAnExpiredSignalInTheOldSegment()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunContinuation(store, out var runs))
        {
            return;
        }
        var inbox = (ISignalInboxStore)store;
        var (runId, _) = await StartRunToContinueAsync(store);
        var expired = Signal(runId, "expired", content: 1, expiresAt: T0.AddSeconds(1));
        var pending = Signal(runId, "pending", content: 3);
        Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(expired, T0));
        Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(pending, T0));
        var continuation = Continuation(runId, runId);
        var segment = continuation.Segment.WorkflowId;

        Assert.Equal(WorkflowEnqueueResult.Ok, await runs.ContinueRunAsync(continuation, T0.AddSeconds(1)));

        Assert.Equal([expired.SignalId], (await inbox.ListSignalsAsync(runId)).Select(s => s.SignalId));
        Assert.Equal([pending.SignalId], (await inbox.ListSignalsAsync(segment)).Select(s => s.SignalId));
        var again = Signal(segment, "expired", content: 5, runId: runId);
        Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(again, T0.AddSeconds(1)));
        Assert.Equal([pending.SignalId, again.SignalId], (await inbox.ListSignalsAsync(segment)).Select(s => s.SignalId));
    }

    /// <summary>
    /// Certifies that a run's signals on a key list once after a continuation, the one a slot took in the old
    /// segment and the moved one in the new segment, and that an expiry of the key through the last listed
    /// sequence expires the moved signal in the new segment and nothing else.
    /// </summary>
    [Fact]
    public async Task Clause_5_21_RunContinuation_ARunsSignalsOnAKey_ListOnceAfterAContinue_AndExpireInTheNewSegment()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunContinuation(store, out var runs))
        {
            return;
        }
        var inbox = (ISignalInboxStore)store;
        var (runId, slot) = await StartRunToContinueAsync(store);
        var taken = Signal(runId, "taken", content: 1);
        Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(taken, T0));
        Assert.IsType<WaitDecision.Claimed>(await inbox.DecideAsync(WaitFor(runId, slot.JobId), T0));
        var pending = Signal(runId, "pending", content: 3);
        var otherKey = Signal(runId, "other-key", content: 5, waitKey: "other");
        Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(pending, T0));
        Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(otherKey, T0));
        var continuation = Continuation(runId, runId);
        var segment = continuation.Segment.WorkflowId;
        Assert.Equal(WorkflowEnqueueResult.Ok, await runs.ContinueRunAsync(continuation, T0));

        var listed = await inbox.ListRunSignalsAsync(runId, WaitKey);

        Assert.Equal([(taken.SignalId, runId), (pending.SignalId, segment)], listed.Select(s => (s.SignalId, s.WorkflowId)));
        var at = T0.AddSeconds(5);
        Assert.Equal(1, await inbox.ExpireSignalsAsync(runId, WaitKey, listed[^1].Sequence, at));
        Assert.Equal(
            [(pending.SignalId, (DateTimeOffset?)at), (otherKey.SignalId, null)],
            (await inbox.ListSignalsAsync(segment)).Select(s => (s.SignalId, s.ExpiresAt)));
        var kept = Assert.Single(await inbox.ListSignalsAsync(runId));
        Assert.Equal((taken.SignalId, (Guid?)slot.JobId, (DateTimeOffset?)null), (kept.SignalId, kept.ConsumedBy, kept.ExpiresAt));
    }

    /// <summary>
    /// Certifies the budgets: the run-scoped budget of the old segment moves to the new one with its spend, so the
    /// purge of the old segment keeps it.
    /// </summary>
    [Fact]
    public async Task Clause_5_21_RunContinuation_MovesTheRunsBudgets_SoAPurgeOfTheOldSegmentKeepsThem()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunContinuation(store, out var runs))
        {
            return;
        }
        var budgets = (IBudgetStore)store;
        var runId = Guid.NewGuid();
        var own = new NewBudget { BudgetKey = $"run-{runId:N}/tokens", Mode = BudgetMode.Hard, Unit = "tokens", Limit = 100, WorkflowId = runId };
        var slot = WorkflowMember(queue: ContinueQueue(runId));
        Assert.Equal(WorkflowEnqueueResult.Ok, await ((IRunIndexStore)store).StartRunAsync(
            Workflow(runId, [slot]), T0, BlobAddress(50), BlobContent(40, seed: 50), [new(RunAttribute.RunKey, runId.ToString("D"))], [own]));
        var leased = Assert.Single(await ClaimAsync(store, T0, queue: slot.Queue));
        var spend = new BudgetReservation
        {
            ReservationId = Guid.NewGuid(), WorkflowId = runId, JobId = leased.JobId, Attempt = leased.Attempt, Bound = 10, Lines = [own],
        };
        Assert.IsType<BudgetReserveResult.Reserved>(await budgets.ReserveAsync(spend, T0));
        Assert.Equal(BudgetCloseResult.Closed, await budgets.SettleAsync(spend.ReservationId, 7));
        var continuation = Continuation(runId, runId);
        var segment = continuation.Segment.WorkflowId;

        Assert.Equal(WorkflowEnqueueResult.Ok, await runs.ContinueRunAsync(continuation, T0));

        var moved = Assert.Single(await budgets.GetBudgetsAsync([own.BudgetKey]));
        Assert.Equal((segment, 7L, 100L), (moved.WorkflowId!.Value, moved.Consumed, moved.Limit!.Value));
        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(leased.JobId, "w1", leased.Attempt, new JobOutcome.Success(), T0));
        Assert.Equal(1, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddYears(10), maxJobs: 10));
        Assert.Null(await store.GetWorkflowAsync(runId));

        var kept = Assert.Single(await budgets.GetBudgetsAsync([own.BudgetKey]));
        Assert.Equal((segment, 7L), (kept.WorkflowId!.Value, kept.Consumed));
    }

    /// <summary>
    /// Certifies that a signal's dedupe key lasts as long as the run: a key taken in the old segment is still
    /// <see cref="SignalPostResult.AlreadyPresent"/> after the purge of that segment, so a sender's retry is not
    /// taken twice.
    /// </summary>
    [Fact]
    public async Task Clause_5_21_RunContinuation_ADedupeKeyTakenInAPurgedSegment_IsStillAlreadyPresent()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunContinuation(store, out var runs))
        {
            return;
        }
        var inbox = (ISignalInboxStore)store;
        var (runId, slot) = await StartRunToContinueAsync(store);
        Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(Signal(runId, "taken", content: 1), T0));
        Assert.IsType<WaitDecision.Claimed>(await inbox.DecideAsync(WaitFor(runId, slot.JobId), T0));
        var continuation = Continuation(runId, runId);
        var segment = continuation.Segment.WorkflowId;
        Assert.Equal(WorkflowEnqueueResult.Ok, await runs.ContinueRunAsync(continuation, T0));
        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(slot.JobId, "w1", slot.Attempt, new JobOutcome.Success(), T0));
        Assert.Equal(1, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddYears(10), maxJobs: 10));
        Assert.Null(await store.GetWorkflowAsync(runId));

        Assert.Equal(SignalPostResult.AlreadyPresent, await inbox.PostSignalAsync(Signal(segment, "taken", content: 1, runId: runId), T0));
        Assert.Equal(SignalPostResult.Conflict, await inbox.PostSignalAsync(Signal(segment, "taken", content: 2, runId: runId), T0));
        Assert.Empty(await inbox.ListSignalsAsync(segment));
    }

    /// <summary>
    /// Certifies that the run's taken dedupe keys go with its last segment: once the purge deleted every segment of
    /// the run, a workflow started again with the run's id takes a signal with a key the run took before.
    /// </summary>
    [Fact]
    public async Task Clause_5_21_RunContinuation_ARunsTakenDedupeKeys_AreDeletedWithItsLastSegment()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunContinuation(store, out var runs))
        {
            return;
        }
        var inbox = (ISignalInboxStore)store;
        var (runId, slot) = await StartRunToContinueAsync(store);
        Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(Signal(runId, "taken", content: 1), T0));
        Assert.IsType<WaitDecision.Claimed>(await inbox.DecideAsync(WaitFor(runId, slot.JobId), T0));
        var continuation = Continuation(runId, runId);
        Assert.Equal(WorkflowEnqueueResult.Ok, await runs.ContinueRunAsync(continuation, T0));
        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(slot.JobId, "w1", slot.Attempt, new JobOutcome.Success(), T0));
        Assert.Equal(1, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddYears(10), maxJobs: 10));
        Assert.Equal(SignalPostResult.AlreadyPresent, await inbox.PostSignalAsync(Signal(continuation.Segment.WorkflowId, "taken", content: 1, runId: runId), T0));
        var root = Assert.Single(await ClaimAsync(store, T0, queue: ContinueQueue(runId)));
        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(root.JobId, "w1", root.Attempt, new JobOutcome.Success(), T0));
        Assert.Equal(1, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddYears(10), maxJobs: 10));
        Assert.Null(await store.GetWorkflowAsync(continuation.Segment.WorkflowId));

        await StartRunToContinueAsync(store, runId);
        Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(Signal(runId, "taken", content: 2), T0));
    }

    /// <summary>
    /// Certifies that a run-scoped budget set on the old segment after the continuation is set on the run's current
    /// segment: a change of the run's budget changes it rather than conflicting, a new budget names the new segment,
    /// and both outlive the purge of the old segment.
    /// </summary>
    [Fact]
    public async Task Clause_5_21_RunContinuation_ABudgetSetOnTheOldSegment_IsSetOnTheRunsCurrentSegment()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunContinuation(store, out var runs))
        {
            return;
        }
        var budgets = (IBudgetStore)store;
        var runId = Guid.NewGuid();
        var own = new NewBudget { BudgetKey = $"run-{runId:N}/tokens", Mode = BudgetMode.Hard, Unit = "tokens", Limit = 100, WorkflowId = runId };
        var added = new NewBudget { BudgetKey = $"run-{runId:N}/calls", Mode = BudgetMode.Soft, Unit = "calls", Limit = 5, WorkflowId = runId };
        var member = WorkflowMember(queue: ContinueQueue(runId));
        Assert.Equal(WorkflowEnqueueResult.Ok, await ((IRunIndexStore)store).StartRunAsync(
            Workflow(runId, [member]), T0, BlobAddress(50), BlobContent(40, seed: 50), [new(RunAttribute.RunKey, runId.ToString("D"))], [own]));
        var slot = Assert.Single(await ClaimAsync(store, T0, queue: member.Queue));
        var continuation = Continuation(runId, runId);
        var segment = continuation.Segment.WorkflowId;
        Assert.Equal(WorkflowEnqueueResult.Ok, await runs.ContinueRunAsync(continuation, T0));

        Assert.Equal(BudgetSetResult.Changed, await budgets.SetBudgetAsync(own with { Limit = 200 }, null, T0));
        Assert.Equal(BudgetSetResult.Created, await budgets.SetBudgetAsync(added, null, T0));

        Assert.Equal(
            [(added.BudgetKey, segment, 5L), (own.BudgetKey, segment, 200L)],
            (await budgets.GetBudgetsAsync([own.BudgetKey, added.BudgetKey])).Select(b => (b.BudgetKey, b.WorkflowId!.Value, b.Limit!.Value)));
        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(slot.JobId, "w1", slot.Attempt, new JobOutcome.Success(), T0));
        Assert.Equal(1, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddYears(10), maxJobs: 10));
        Assert.Equal(
            [(added.BudgetKey, segment), (own.BudgetKey, segment)],
            (await budgets.GetBudgetsAsync([own.BudgetKey, added.BudgetKey])).Select(b => (b.BudgetKey, b.WorkflowId!.Value)));
    }

    /// <summary>
    /// Certifies that a run never has two live segments: a cancelled segment does not continue, a segment
    /// continues once, also into another new segment id, a retry after a cancel marked a segment that already
    /// continued is a duplicate rather than a cancel, and an unknown segment is not found. None of them writes a
    /// segment.
    /// </summary>
    [Fact]
    public async Task Clause_5_21_RunContinuation_ACancelledSegmentDoesNotContinue_AndASegmentContinuesOnce()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunContinuation(store, out var runs))
        {
            return;
        }
        var unknown = Guid.NewGuid();
        Assert.Equal(WorkflowEnqueueResult.WorkflowNotFound, await runs.ContinueRunAsync(Continuation(unknown, unknown), T0));

        var (cancelled, _) = await StartRunToContinueAsync(store);
        Assert.True(await store.MarkWorkflowCancelledAsync(cancelled, T0));
        var refused = Continuation(cancelled, cancelled);
        Assert.Equal(WorkflowEnqueueResult.WorkflowCancelled, await runs.ContinueRunAsync(refused, T0));
        await AssertNotContinuedAsync(store, cancelled, refused);

        var (runId, _) = await StartRunToContinueAsync(store);
        var continuation = Continuation(runId, runId);
        Assert.Equal(WorkflowEnqueueResult.Ok, await runs.ContinueRunAsync(continuation, T0));
        Assert.Equal(WorkflowEnqueueResult.DuplicateWorkflow, await runs.ContinueRunAsync(continuation, T0));
        var another = Continuation(runId, runId);
        Assert.Equal(WorkflowEnqueueResult.DuplicateWorkflow, await runs.ContinueRunAsync(another, T0));
        Assert.Null(await store.GetWorkflowAsync(another.Segment.WorkflowId));
        Assert.True(await store.MarkWorkflowCancelledAsync(runId, T0));
        Assert.Equal(WorkflowEnqueueResult.DuplicateWorkflow, await runs.ContinueRunAsync(continuation, T0));
        Assert.Equal(
            new HashSet<Guid> { runId, continuation.Segment.WorkflowId },
            (await ((IRunIndexStore)store).FindRunsAsync(RunAttribute.RunKey, runId.ToString("D"), null, 10)).ToHashSet());
    }

    /// <summary>
    /// Certifies that a cancel mark is per segment. A segment that a Cancel control marked while it was active does
    /// not continue. A mark of a segment after its continue committed marks only that segment: the new segment
    /// still takes an append and a signal, and once the control is lifted a mark of the new segment returns
    /// <see cref="ControlCancelResult.ControlEnded"/> and writes nothing, while the segment marked before the lift
    /// still reads <see cref="ControlCancelResult.Cancelled"/>.
    /// </summary>
    [Fact]
    public async Task Clause_5_21_RunContinuation_AControlMarkIsPerSegment_ItRefusesTheContinue_AndAMarkAfterItLeavesTheNewSegmentUnmarked()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunContinuation(store, out var runs) || !ProvidesAgentControls(store, out var controls))
        {
            return;
        }
        var cancel = Control(ControlVerb.Cancel, "run", Guid.NewGuid().ToString("D"), ControlScopeKind.Level);
        Assert.Equal(ControlApplyResult.Applied, await controls.ApplyControlAsync(cancel, null, T0));

        var (refusedRun, _) = await StartRunToContinueAsync(store);
        Assert.Equal(ControlCancelResult.Cancelled, await controls.MarkWorkflowCancelledWhileActiveAsync(cancel.ControlId, refusedRun, T0.AddSeconds(1)));
        var refused = Continuation(refusedRun, refusedRun);
        Assert.Equal(WorkflowEnqueueResult.WorkflowCancelled, await runs.ContinueRunAsync(refused, T0.AddSeconds(2)));
        await AssertNotContinuedAsync(store, refusedRun, refused);

        var (runId, _) = await StartRunToContinueAsync(store);
        var continuation = Continuation(runId, runId);
        var segment = continuation.Segment.WorkflowId;
        Assert.Equal(WorkflowEnqueueResult.Ok, await runs.ContinueRunAsync(continuation, T0.AddSeconds(1)));
        Assert.Equal(ControlCancelResult.Cancelled, await controls.MarkWorkflowCancelledWhileActiveAsync(cancel.ControlId, runId, T0.AddSeconds(2)));
        Assert.Equal(WorkflowEnqueueResult.DuplicateWorkflow, await runs.ContinueRunAsync(continuation, T0.AddSeconds(3)));
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(Workflow(segment, [WorkflowMember()], isAppend: true), T0.AddSeconds(3)));
        var post = new SignalPost
        {
            RunId = runId, WorkflowId = segment, SignalId = Guid.NewGuid(), WaitKey = "answer", DedupeKey = "after-the-mark", Payload = BlobContent(8, seed: 70),
        };
        Assert.Equal(SignalPostResult.Posted, await ((ISignalInboxStore)store).PostSignalAsync(post, T0.AddSeconds(3)));
        Assert.Equal(ControlLiftResult.Lifted, await controls.LiftControlAsync(cancel.ControlId, "bob", null, T0.AddSeconds(4)));
        Assert.Equal(ControlCancelResult.ControlEnded, await controls.MarkWorkflowCancelledWhileActiveAsync(cancel.ControlId, segment, T0.AddSeconds(5)));
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(Workflow(segment, [WorkflowMember()], isAppend: true), T0.AddSeconds(6)));
        Assert.Equal(ControlCancelResult.Cancelled, await controls.MarkWorkflowCancelledWhileActiveAsync(cancel.ControlId, runId, T0.AddSeconds(6)));
    }

    /// <summary>
    /// Certifies that a rejected continuation writes nothing and moves nothing: a state the old segment does not
    /// hold, an old segment of another run, an output over the cap, an append, and a segment the store rejects each
    /// leave no segment, no row, and no blob, and the signal and the budget stay with the old segment.
    /// </summary>
    [Fact]
    public async Task Clause_5_21_RunContinuation_ARejectedContinue_WritesNothing()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunContinuation(store, out var runs))
        {
            return;
        }
        var (inbox, budgets) = ((ISignalInboxStore)store, (IBudgetStore)store);
        var runId = Guid.NewGuid();
        var own = new NewBudget { BudgetKey = $"run-{runId:N}/tokens", Mode = BudgetMode.Soft, Unit = "tokens", WorkflowId = runId };
        await StartRunAsync();
        Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(Signal(runId, "pending"), T0));

        var missingState = Continuation(runId, runId) with { States = [BlobAddress(51)] };
        await Assert.ThrowsAnyAsync<ArgumentException>(async () => await runs.ContinueRunAsync(missingState, T0));
        await AssertNothingMovedAsync(missingState);

        var otherRun = Continuation(Guid.NewGuid(), runId);
        await Assert.ThrowsAnyAsync<ArgumentException>(async () => await runs.ContinueRunAsync(otherRun, T0));
        await AssertNothingMovedAsync(otherRun with { RunId = runId });

        var tooLarge = Continuation(runId, runId) with { Output = BlobContent(store.Bounds.MaxStateBlobBytes + 1) };
        await Assert.ThrowsAsync<StateBlobTooLargeException>(async () => await runs.ContinueRunAsync(tooLarge, T0));
        await AssertNothingMovedAsync(tooLarge);

        var append = Continuation(runId, runId);
        append = append with { Segment = append.Segment with { IsAppend = true } };
        await Assert.ThrowsAnyAsync<ArgumentException>(async () => await runs.ContinueRunAsync(append, T0));
        await AssertNothingMovedAsync(append);

        var rejected = Continuation(runId, runId);
        rejected = rejected with { Segment = rejected.Segment with { Members = [.. rejected.Segment.Members, WorkflowMember() with { Parents = [Guid.NewGuid()] }] } };
        Assert.NotEqual(WorkflowEnqueueResult.Ok, await runs.ContinueRunAsync(rejected, T0));
        await AssertNothingMovedAsync(rejected);

        async Task StartRunAsync() => Assert.Equal(WorkflowEnqueueResult.Ok, await ((IRunIndexStore)store).StartRunAsync(
            Workflow(runId, [WorkflowMember(queue: ContinueQueue(runId))]), T0, BlobAddress(50), BlobContent(40, seed: 50),
            [new("tenant", Tenant(runId)), new(RunAttribute.RunKey, runId.ToString("D"))], [own]));

        async Task AssertNothingMovedAsync(RunContinuation continuation)
        {
            await AssertNotContinuedAsync(store, runId, continuation);
            Assert.Equal(["pending"], (await inbox.ListSignalsAsync(runId)).Select(s => s.DedupeKey));
            Assert.Equal(runId, Assert.Single(await budgets.GetBudgetsAsync([own.BudgetKey])).WorkflowId);
        }
    }

    /// <summary>
    /// Certifies that a continuation interrupted before its commit writes nothing, and that a retry continues the
    /// run.
    /// </summary>
    [Fact]
    public async Task Clause_5_21_RunContinuation_AContinueInterruptedBeforeCommit_WritesNothing()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunContinuation(store, out var runs))
        {
            return;
        }
        var armed = await CreateFaultArmedStoreAsync("run-continue");
        if (!Provided(ConformanceCapabilities.FaultInjection, armed, nameof(CreateFaultArmedStoreAsync)))
        {
            return;
        }
        var (runId, _) = await StartRunToContinueAsync(store);
        var continuation = Continuation(runId, runId);

        await Assert.ThrowsAsync<FaultInjectedException>(async () => await ((IRunContinuationStore)armed).ContinueRunAsync(continuation, T0));
        await AssertNotContinuedAsync(store, runId, continuation);

        Assert.Equal(WorkflowEnqueueResult.Ok, await runs.ContinueRunAsync(continuation, T0));
        Assert.NotNull(await store.GetWorkflowAsync(continuation.Segment.WorkflowId));
    }

    /// <summary>
    /// Certifies that a continuation in the caller's transaction is all or nothing with it: a rolled-back one and
    /// one disposed without a commit write nothing and move nothing, and a committed one writes the segment and
    /// moves the signal.
    /// </summary>
    [Fact]
    public async Task Clause_5_21_RunContinuation_AContinueCommitsAndRollsBackWithTheCallersTransaction()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunContinuation(store, out var runs) || !store.SupportsTransactionalEnqueue)
        {
            return;
        }
        var inbox = (ISignalInboxStore)store;
        var (runId, _) = await StartRunToContinueAsync(store);
        var pending = Signal(runId, "pending");
        Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(pending, T0));
        var continuation = Continuation(runId, runId);

        using (var transaction = BeginTransaction(store))
        {
            Assert.Equal(WorkflowEnqueueResult.Ok, await runs.ContinueRunAsync(continuation, T0, transaction));
            transaction.Rollback();
        }
        await AssertNotContinuedAsync(store, runId, continuation);
        using (var transaction = BeginTransaction(store))
        {
            Assert.Equal(WorkflowEnqueueResult.Ok, await runs.ContinueRunAsync(continuation, T0, transaction));
        }
        await AssertNotContinuedAsync(store, runId, continuation);
        Assert.Equal([pending.SignalId], (await inbox.ListSignalsAsync(runId)).Select(s => s.SignalId));

        using (var transaction = BeginTransaction(store))
        {
            Assert.Equal(WorkflowEnqueueResult.Ok, await runs.ContinueRunAsync(continuation, T0, transaction));
            transaction.Commit();
        }
        Assert.NotNull(await store.GetWorkflowAsync(continuation.Segment.WorkflowId));
        Assert.Empty(await inbox.ListSignalsAsync(runId));
        Assert.Equal([pending.SignalId], (await inbox.ListSignalsAsync(continuation.Segment.WorkflowId)).Select(s => s.SignalId));
    }

    /// <summary>
    /// Certifies that the governance audit purge sees every segment of a run: a <c>RequireApproval</c> decision made
    /// in the old segment stays past the cutoff while the new segment still waits, and goes once the new segment's
    /// member succeeds.
    /// </summary>
    [Fact]
    public async Task Clause_5_21_RunContinuation_TheAuditPurge_KeepsAnOldSegmentsDecision_WhileTheNewSegmentWaits()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunContinuation(store, out var runs) || !Declares(ConformanceCapabilities.GovernanceAudit))
        {
            return;
        }
        var audit = Assert.IsAssignableFrom<IGovernanceAuditStore>(store);
        var (runId, slot) = await StartRunToContinueAsync(store);
        var asked = Decision(slot, 0, GovernanceDecision.RequireApproval) with { RunId = runId };
        await audit.AppendGovernanceRecordsAsync([asked], T0);
        Assert.Equal(WorkflowEnqueueResult.Ok, await runs.ContinueRunAsync(Continuation(runId, runId), T0));
        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(slot.JobId, "w1", slot.Attempt, new JobOutcome.Success(), T0));

        await PurgeAllAsync(audit, T0 + AuditWindow);

        Assert.Equal([asked.RecordId], (await ListAllAsync(audit, new GovernanceRecordQuery { RunId = runId })).Select(r => r.Record.RecordId));

        var root = Assert.Single(await ClaimAsync(store, T0, queue: ContinueQueue(runId)));
        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(root.JobId, "w1", root.Attempt, new JobOutcome.Success(), T0));
        await PurgeAllAsync(audit, T0 + AuditWindow);

        Assert.Empty(await ListAllAsync(audit, new GovernanceRecordQuery { RunId = runId }));
    }
}
