using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using BackWave.Storage;

namespace BackWave.Conformance;

public abstract partial class ConformanceSuite
{
    // ── §5.17 Signal inbox ──────────────────────────────────────────────────────

    private const string WaitKey = "approve";

    private static readonly DateTimeOffset FarFuture = T0.AddYears(100);

    /// <summary>
    /// Gates a signal inbox clause on <see cref="ConformanceCapabilities.SignalInbox"/>. Fails the clause when
    /// the declaration and the store disagree, in either direction; otherwise writes the "skipped" line when
    /// the capability is not declared.
    /// </summary>
    private bool ProvidesSignalInbox(
        IJobStore store, [NotNullWhen(true)] out ISignalInboxStore? inbox, [CallerMemberName] string clause = "")
    {
        inbox = store as ISignalInboxStore;
        var declared = Capabilities.HasFlag(ConformanceCapabilities.SignalInbox);
        if (declared && inbox is null)
        {
            Assert.Fail(
                $"{clause}: {nameof(Capabilities)} declares {ConformanceCapabilities.SignalInbox}, but the store does "
                + $"not implement {nameof(ISignalInboxStore)}. Implement it, or drop "
                + $"{ConformanceCapabilities.SignalInbox} from {nameof(Capabilities)}.");
        }
        if (inbox is not null && !declared)
        {
            Assert.Fail(
                $"{clause}: the store implements {nameof(ISignalInboxStore)}, but {nameof(Capabilities)} does not "
                + $"declare {ConformanceCapabilities.SignalInbox}. Add {ConformanceCapabilities.SignalInbox} to "
                + $"{nameof(Capabilities)}.");
        }
        return Declares(ConformanceCapabilities.SignalInbox, clause);
    }

    /// <summary>Creates a workflow of one member and leases that member, the slot that then waits.</summary>
    private static async Task<(Guid WorkflowId, JobRecord Slot)> LeaseWaitingSlotAsync(IJobStore store, DateTimeOffset? at = null)
    {
        var workflowId = Guid.NewGuid();
        var slot = WorkflowMember(dueTime: at ?? T0);
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(Workflow(workflowId, [slot]), at ?? T0));
        Assert.Equal(slot.JobId, Assert.Single(await ClaimAsync(store, at ?? T0)).JobId);
        return (workflowId, (await store.GetJobAsync(slot.JobId))!);
    }

    private static WaitRequest WaitFor(Guid workflowId, Guid slotId, DateTimeOffset? deadline = null, string waitKey = WaitKey)
        => new()
        {
            WorkflowId = workflowId,
            SlotId = slotId,
            WaitKey = waitKey,
            Successor = WorkflowMember(dueTime: deadline ?? FarFuture) with { Parents = [slotId] },
            Deadline = deadline,
        };

    private static SignalPost Signal(
        Guid workflowId, string dedupeKey, byte content = 1, string waitKey = WaitKey, DateTimeOffset? expiresAt = null, Guid? runId = null)
        => new()
        {
            RunId = runId ?? workflowId,
            WorkflowId = workflowId,
            SignalId = Guid.NewGuid(),
            WaitKey = waitKey,
            DedupeKey = dedupeKey,
            Payload = new[] { content, (byte)(content + 1) },
            Sender = "alice",
            ExpiresAt = expiresAt,
        };

    /// <summary>
    /// A signal as plain values. The record compares its payload buffers by reference, and a store that reads
    /// the signal back from a database returns new buffers.
    /// </summary>
    private static object Facts(InboxSignal signal)
        => (signal with { PayloadHash = default, Payload = default }, Convert.ToHexString(signal.PayloadHash.Span), Convert.ToHexString(signal.Payload.Span));

    /// <summary>Succeeds the leased <paramref name="slot"/>, so its gated successor becomes due at its own due time.</summary>
    private static async Task SucceedAsync(IJobStore store, JobRecord slot, DateTimeOffset at)
        => Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(slot.JobId, "w1", slot.Attempt, new JobOutcome.Success(), at));

    /// <summary>Ends the held slot, then makes its successor due and leases it, as a lift and a worker would.</summary>
    private static async Task<JobRecord> ResumeAsync(IJobStore store, JobRecord slot, Guid successorId, DateTimeOffset at)
    {
        await SucceedAsync(store, slot, at);
        Assert.Equal(RescheduleResult.Rescheduled, await store.RescheduleAsync(successorId, at, "operator", at));
        return Assert.Single(await ClaimAsync(store, at), j => j.JobId == successorId);
    }

    /// <summary>
    /// Certifies that a signal posted before its slot waits is claimed when the slot decides: no lost wakeup.
    /// The claim records the slot, the disposition, and the instant, appends no successor, and writes no hold.
    /// </summary>
    [Fact]
    public async Task Clause_5_17_SignalInbox_AnEarlySignal_IsClaimedWhenTheSlotDecides()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesSignalInbox(store, out var inbox))
        {
            return;
        }
        var (workflowId, slot) = await LeaseWaitingSlotAsync(store);
        var early = Signal(workflowId, "early");
        Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(early, T0));
        var request = WaitFor(workflowId, slot.JobId);

        var claimed = Assert.IsType<WaitDecision.Claimed>(await inbox.DecideAsync(request, T0.AddSeconds(1)));

        Assert.Equal(early.SignalId, claimed.Signal.SignalId);
        Assert.Equal(early.Payload.ToArray(), claimed.Signal.Payload.ToArray());
        Assert.Equal("alice", claimed.Signal.Sender);
        Assert.Equal(T0, claimed.Signal.ReceivedAt);
        var stored = Assert.Single(await inbox.ListSignalsAsync(workflowId));
        Assert.Equal(slot.JobId, stored.ConsumedBy);
        Assert.Equal(SignalDisposition.Consumed, stored.Disposition);
        Assert.Equal(T0.AddSeconds(1), stored.ConsumedAt);
        Assert.Empty(await inbox.ListHoldsAsync(workflowId));
        Assert.Null(await store.GetJobAsync(request.Successor.JobId));
    }

    /// <summary>
    /// Certifies that a decision is keyed by the slot, not by the call: every later call for the slot reads
    /// the same claim back, even with another signal pending, and another slot claims that other signal. A
    /// hold is read back the same way, with one successor and one hold row however often the slot asks.
    /// </summary>
    [Fact]
    public async Task Clause_5_17_SignalInbox_ADecision_IsKeyedByTheSlot_AndReadBackOnEveryCall()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesSignalInbox(store, out var inbox))
        {
            return;
        }
        var (workflowId, first) = await LeaseWaitingSlotAsync(store);
        var second = WorkflowMember();
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(Workflow(workflowId, [second], isAppend: true), T0));
        Assert.Equal(second.JobId, Assert.Single(await ClaimAsync(store, T0)).JobId);
        var one = Signal(workflowId, "one");
        var two = Signal(workflowId, "two");
        await inbox.PostSignalAsync(one, T0);

        var claimed = Assert.IsType<WaitDecision.Claimed>(await inbox.DecideAsync(WaitFor(workflowId, first.JobId), T0));
        await inbox.PostSignalAsync(two, T0);
        var again = Assert.IsType<WaitDecision.Claimed>(await inbox.DecideAsync(WaitFor(workflowId, first.JobId), T0.AddSeconds(1)));
        var other = Assert.IsType<WaitDecision.Claimed>(await inbox.DecideAsync(WaitFor(workflowId, second.JobId), T0));

        Assert.Equal(one.SignalId, claimed.Signal.SignalId);
        Assert.Equal(one.SignalId, again.Signal.SignalId);
        Assert.Equal(T0, again.Signal.ConsumedAt);
        Assert.Equal(two.SignalId, other.Signal.SignalId);

        var (heldWorkflow, waiting) = await LeaseWaitingSlotAsync(store);
        var request = WaitFor(heldWorkflow, waiting.JobId, T0.AddDays(2));
        var held = Assert.IsType<WaitDecision.Held>(await inbox.DecideAsync(request, T0));
        var heldAgain = Assert.IsType<WaitDecision.Held>(await inbox.DecideAsync(WaitFor(heldWorkflow, waiting.JobId, T0.AddDays(2)), T0.AddSeconds(1)));

        Assert.Equal(request.Successor.JobId, held.Hold.SuccessorJobId);
        Assert.Equal(held.Hold, heldAgain.Hold);
        Assert.Equal(HoldReason.Wait, held.Hold.Reason);
        Assert.Equal(WaitKey, held.Hold.WaitKey);
        Assert.Equal(T0.AddDays(2), held.Hold.Deadline);
        Assert.Equal(T0, held.Hold.DecidedAt);
        Assert.Equal(held.Hold, Assert.Single(await inbox.ListHoldsAsync(heldWorkflow)));
        Assert.Equal(2, (await store.GetWorkflowAsync(heldWorkflow))!.Members.Count);
        var successor = (await store.GetJobAsync(request.Successor.JobId))!;
        Assert.Equal(JobState.AwaitingParent, successor.State);
        Assert.Equal(T0.AddDays(2), successor.DueTime);
    }

    /// <summary>
    /// Certifies dedupe per run: a repeat of a signal, with the same dedupe key, wait key, and payload, is
    /// AlreadyPresent; the same dedupe key with another payload or another wait key is a Conflict; neither
    /// stores a second signal.
    /// </summary>
    [Fact]
    public async Task Clause_5_17_SignalInbox_ARepeatIsAlreadyPresent_AndAChangedPayloadConflicts()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesSignalInbox(store, out var inbox))
        {
            return;
        }
        var (workflowId, _) = await LeaseWaitingSlotAsync(store);
        var original = Signal(workflowId, "reply-1", content: 7);

        Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(original, T0));
        Assert.Equal(SignalPostResult.AlreadyPresent, await inbox.PostSignalAsync(original with { SignalId = Guid.NewGuid() }, T0.AddSeconds(1)));
        Assert.Equal(SignalPostResult.Conflict, await inbox.PostSignalAsync(Signal(workflowId, "reply-1", content: 8), T0));
        Assert.Equal(SignalPostResult.Conflict, await inbox.PostSignalAsync(Signal(workflowId, "reply-1", content: 7, waitKey: "other"), T0));

        var stored = Assert.Single(await inbox.ListSignalsAsync(workflowId));
        Assert.Equal(original.SignalId, stored.SignalId);
        Assert.Equal(new byte[] { 7, 8 }, stored.Payload.ToArray());
    }

    /// <summary>
    /// Certifies the per-run cap of <see cref="StoreBounds.MaxPendingSignalsPerRun"/> unconsumed signals: the
    /// post past it is InboxFull and stores nothing, a repeat of a stored signal is still AlreadyPresent, and
    /// claiming one signal makes room for one more.
    /// </summary>
    [Fact]
    public async Task Clause_5_17_SignalInbox_ThePendingSignalPastTheCap_IsInboxFull()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesSignalInbox(store, out var inbox))
        {
            return;
        }
        var (workflowId, slot) = await LeaseWaitingSlotAsync(store);
        var cap = store.Bounds.MaxPendingSignalsPerRun;
        for (var i = 0; i < cap; i++)
        {
            Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(Signal(workflowId, $"s{i}"), T0));
        }

        Assert.Equal(SignalPostResult.InboxFull, await inbox.PostSignalAsync(Signal(workflowId, "one-too-many"), T0));
        Assert.Equal(SignalPostResult.AlreadyPresent, await inbox.PostSignalAsync(Signal(workflowId, "s0"), T0));
        Assert.Equal(cap, (await inbox.ListSignalsAsync(workflowId)).Count);

        Assert.IsType<WaitDecision.Claimed>(await inbox.DecideAsync(WaitFor(workflowId, slot.JobId), T0));
        Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(Signal(workflowId, "room-again"), T0));
        Assert.Equal(SignalPostResult.InboxFull, await inbox.PostSignalAsync(Signal(workflowId, "full-again"), T0));
    }

    /// <summary>
    /// Certifies that a signal stops counting toward the cap at its expiry: while the expiring signals fill
    /// the inbox a post is InboxFull, and from their expiry on it is stored.
    /// </summary>
    [Fact]
    public async Task Clause_5_17_SignalInbox_AnExpiredSignal_DoesNotCountTowardTheCap()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesSignalInbox(store, out var inbox))
        {
            return;
        }
        var (workflowId, _) = await LeaseWaitingSlotAsync(store);
        var expiry = T0.AddMinutes(5);
        for (var i = 0; i < store.Bounds.MaxPendingSignalsPerRun; i++)
        {
            Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(Signal(workflowId, $"s{i}", expiresAt: expiry), T0));
        }

        Assert.Equal(SignalPostResult.InboxFull, await inbox.PostSignalAsync(Signal(workflowId, "too-early"), expiry.AddTicks(-1)));
        Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(Signal(workflowId, "after-expiry"), expiry));
    }

    /// <summary>
    /// Certifies that dedupe and the cap hold per run, not per workflow: a run whose signals live in two
    /// workflows dedupes a key across both, and the signals of both count toward one cap.
    /// </summary>
    [Fact]
    public async Task Clause_5_17_SignalInbox_DedupeAndTheCap_SpanEveryWorkflowOfTheRun()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesSignalInbox(store, out var inbox))
        {
            return;
        }
        var runId = Guid.NewGuid();
        var (first, _) = await LeaseWaitingSlotAsync(store);
        var (second, _) = await LeaseWaitingSlotAsync(store);
        Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(Signal(first, "reply", runId: runId), T0));

        Assert.Equal(SignalPostResult.AlreadyPresent, await inbox.PostSignalAsync(Signal(second, "reply", runId: runId), T0));
        Assert.Equal(SignalPostResult.Conflict, await inbox.PostSignalAsync(Signal(second, "reply", content: 9, runId: runId), T0));
        Assert.Empty(await inbox.ListSignalsAsync(second));
        for (var i = 1; i < store.Bounds.MaxPendingSignalsPerRun; i++)
        {
            Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(Signal(i % 2 == 0 ? first : second, $"s{i}", runId: runId), T0));
        }
        Assert.Equal(SignalPostResult.InboxFull, await inbox.PostSignalAsync(Signal(second, "one-too-many", runId: runId), T0));
    }

    /// <summary>
    /// Certifies that a run that ended takes no signal and no hold. A post is RunEnded for an unknown workflow,
    /// a workflow whose every member is terminal, and a workflow with the cancel mark. After the cancel mark,
    /// a wait decision is RunEnded too, and appends no successor and writes no hold.
    /// </summary>
    [Fact]
    public async Task Clause_5_17_SignalInbox_AnEndedRun_TakesNoSignalAndNoHold()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesSignalInbox(store, out var inbox))
        {
            return;
        }
        var unknown = Guid.NewGuid();
        Assert.Equal(SignalPostResult.RunEnded, await inbox.PostSignalAsync(Signal(unknown, "x"), T0));

        var (drained, done) = await LeaseWaitingSlotAsync(store);
        await SucceedAsync(store, done, T0);
        Assert.Equal(SignalPostResult.RunEnded, await inbox.PostSignalAsync(Signal(drained, "x"), T0));
        Assert.Empty(await inbox.ListSignalsAsync(drained));

        var (cancelled, slot) = await LeaseWaitingSlotAsync(store);
        Assert.True(await store.MarkWorkflowCancelledAsync(cancelled, T0));
        Assert.Equal(SignalPostResult.RunEnded, await inbox.PostSignalAsync(Signal(cancelled, "x"), T0));
        var request = WaitFor(cancelled, slot.JobId, T0.AddDays(1));

        Assert.IsType<WaitDecision.RunEnded>(await inbox.DecideAsync(request, T0));
        Assert.Empty(await inbox.ListSignalsAsync(cancelled));
        Assert.Empty(await inbox.ListHoldsAsync(cancelled));
        Assert.Null(await store.GetJobAsync(request.Successor.JobId));
    }

    /// <summary>
    /// Certifies the wake: a post on the wait key moves the delayed successor of the wait hold to the post's
    /// instant, so it runs as soon as its slot succeeds, writes no operator audit record, and a post on
    /// another key moves nothing. A repeat of a pending signal is AlreadyPresent and wakes again; a repeat of
    /// a signal that was already consumed is AlreadyPresent and wakes nothing.
    /// </summary>
    [Fact]
    public async Task Clause_5_17_SignalInbox_APost_WakesTheWaitingSuccessor_AndARepeatWakesOnlyWhileItsSignalIsPending()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesSignalInbox(store, out var inbox))
        {
            return;
        }
        var (workflowId, slot) = await LeaseWaitingSlotAsync(store);
        var request = WaitFor(workflowId, slot.JobId, T0.AddDays(2));
        Assert.IsType<WaitDecision.Held>(await inbox.DecideAsync(request, T0));
        await SucceedAsync(store, slot, T0);

        Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(Signal(workflowId, "elsewhere", waitKey: "other"), T0.AddMinutes(1)));
        Assert.Equal(T0.AddDays(2), (await store.GetJobAsync(request.Successor.JobId))!.DueTime);
        Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(Signal(workflowId, "answer"), T0.AddMinutes(2)));
        Assert.Equal(T0.AddMinutes(2), (await store.GetJobAsync(request.Successor.JobId))!.DueTime);
        Assert.Empty(await store.ListAuditRecordsAsync(request.Successor.JobId.ToString()));
        Assert.Equal(RescheduleResult.Rescheduled, await store.RescheduleAsync(request.Successor.JobId, T0.AddDays(2), "operator", T0.AddMinutes(2)));
        Assert.Equal(SignalPostResult.AlreadyPresent, await inbox.PostSignalAsync(Signal(workflowId, "answer"), T0.AddMinutes(3)));
        Assert.Equal(T0.AddMinutes(3), (await store.GetJobAsync(request.Successor.JobId))!.DueTime);
        Assert.Equal(request.Successor.JobId, Assert.Single(await ClaimAsync(store, T0.AddMinutes(3))).JobId);

        var (repeated, consumer) = await LeaseWaitingSlotAsync(store, T0.AddHours(1));
        var reply = Signal(repeated, "reply");
        await inbox.PostSignalAsync(reply, T0.AddHours(1));
        Assert.IsType<WaitDecision.Claimed>(await inbox.DecideAsync(WaitFor(repeated, consumer.JobId), T0.AddHours(1)));
        var next = WorkflowMember(dueTime: T0.AddHours(1)) with { Parents = [consumer.JobId] };
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(Workflow(repeated, [next], isAppend: true), T0.AddHours(1)));
        await SucceedAsync(store, consumer, T0.AddHours(1));
        var waiting = Assert.Single(await ClaimAsync(store, T0.AddHours(1)));
        var later = WaitFor(repeated, waiting.JobId, T0.AddDays(2));
        Assert.IsType<WaitDecision.Held>(await inbox.DecideAsync(later, T0.AddHours(1)));
        await SucceedAsync(store, waiting, T0.AddHours(1));

        Assert.Equal(SignalPostResult.AlreadyPresent, await inbox.PostSignalAsync(reply, T0.AddHours(2)));
        Assert.Equal(T0.AddDays(2), (await store.GetJobAsync(later.Successor.JobId))!.DueTime);
    }

    /// <summary>
    /// Certifies the deadline: before it, a slot with no signal holds; at it, the next slot with no signal
    /// times out, with no successor and no hold; a signal received after the deadline never counts, and one
    /// received exactly at it does.
    /// </summary>
    [Fact]
    public async Task Clause_5_17_SignalInbox_TheDeadline_TimesOutAtItNotBefore_AndCountsOnlySignalsReceivedByIt()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesSignalInbox(store, out var inbox))
        {
            return;
        }
        var deadline = T0.AddSeconds(30);
        var (workflowId, slot) = await LeaseWaitingSlotAsync(store);
        var first = WaitFor(workflowId, slot.JobId, deadline);
        Assert.IsType<WaitDecision.Held>(await inbox.DecideAsync(first, deadline.AddTicks(-1)));
        await SucceedAsync(store, slot, deadline.AddTicks(-1));
        var woken = Assert.Single(await ClaimAsync(store, deadline));
        Assert.Equal(first.Successor.JobId, woken.JobId);
        var second = WaitFor(workflowId, woken.JobId, deadline);

        Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(Signal(workflowId, "late"), deadline.AddTicks(1)));
        Assert.IsType<WaitDecision.TimedOut>(await inbox.DecideAsync(second, deadline.AddTicks(1)));
        Assert.Single(await inbox.ListHoldsAsync(workflowId));
        Assert.Null(await store.GetJobAsync(second.Successor.JobId));
        Assert.Null(Assert.Single(await inbox.ListSignalsAsync(workflowId)).ConsumedBy);

        var (onTime, onTimeSlot) = await LeaseWaitingSlotAsync(store);
        await inbox.PostSignalAsync(Signal(onTime, "on-time"), deadline);
        Assert.IsType<WaitDecision.Claimed>(await inbox.DecideAsync(WaitFor(onTime, onTimeSlot.JobId, deadline), deadline.AddSeconds(1)));
    }

    /// <summary>
    /// Certifies that a timeout is keyed by the slot like a claim: after a slot timed out, a signal that lands
    /// with a receipt time before the deadline, as a post committed late or stamped by a slower clock would,
    /// does not turn the slot's next call into a claim. The signal stays pending.
    /// </summary>
    [Fact]
    public async Task Clause_5_17_SignalInbox_ATimeout_IsReadBackOnEveryCall_EvenAfterAQualifyingSignalLands()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesSignalInbox(store, out var inbox))
        {
            return;
        }
        var deadline = T0.AddSeconds(30);
        var (workflowId, slot) = await LeaseWaitingSlotAsync(store);
        Assert.IsType<WaitDecision.TimedOut>(await inbox.DecideAsync(WaitFor(workflowId, slot.JobId, deadline), deadline.AddSeconds(1)));

        Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(Signal(workflowId, "slow-clock"), deadline.AddSeconds(-1)));

        Assert.IsType<WaitDecision.TimedOut>(await inbox.DecideAsync(WaitFor(workflowId, slot.JobId, deadline), deadline.AddSeconds(2)));
        Assert.Null(Assert.Single(await inbox.ListSignalsAsync(workflowId)).ConsumedBy);
        Assert.Empty(await inbox.ListHoldsAsync(workflowId));
    }

    /// <summary>
    /// Certifies that an expired signal no slot took is absent for dedupe: from its expiry on, a post with its
    /// dedupe key, with any content, is Posted, stores a fresh signal in its place, and wakes the waiting
    /// successor. A signal a slot took stays present after its expiry, so a repeat of it is AlreadyPresent.
    /// </summary>
    [Fact]
    public async Task Clause_5_17_SignalInbox_AnExpiredSignalNoSlotTook_IsAbsentForDedupe()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesSignalInbox(store, out var inbox))
        {
            return;
        }
        var (taken, consumer) = await LeaseWaitingSlotAsync(store);
        var reply = Signal(taken, "reply", expiresAt: T0.AddSeconds(10));
        await inbox.PostSignalAsync(reply, T0);
        Assert.IsType<WaitDecision.Claimed>(await inbox.DecideAsync(WaitFor(taken, consumer.JobId), T0));
        Assert.Equal(SignalPostResult.AlreadyPresent, await inbox.PostSignalAsync(reply with { SignalId = Guid.NewGuid() }, T0.AddSeconds(20)));
        Assert.Single(await inbox.ListSignalsAsync(taken));

        var (workflowId, slot) = await LeaseWaitingSlotAsync(store);
        var expiry = T0.AddSeconds(10);
        Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(Signal(workflowId, "reply", content: 7, expiresAt: expiry), T0));
        var request = WaitFor(workflowId, slot.JobId);
        Assert.IsType<WaitDecision.Held>(await inbox.DecideAsync(request, expiry));
        await SucceedAsync(store, slot, expiry);

        var repost = Signal(workflowId, "reply", content: 8, expiresAt: expiry.AddMinutes(10));
        Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(repost, expiry.AddSeconds(1)));

        var stored = Assert.Single(await inbox.ListSignalsAsync(workflowId));
        Assert.Equal(repost.SignalId, stored.SignalId);
        Assert.Equal(new byte[] { 8, 9 }, stored.Payload.ToArray());
        Assert.Equal(expiry.AddSeconds(1), (await store.GetJobAsync(request.Successor.JobId))!.DueTime);
        Assert.Equal(SignalPostResult.AlreadyPresent, await inbox.PostSignalAsync(repost with { SignalId = Guid.NewGuid() }, expiry.AddSeconds(1)));
    }

    /// <summary>Certifies that a signal is never claimed at or after its expiry, and is claimed before it.</summary>
    [Fact]
    public async Task Clause_5_17_SignalInbox_AnExpiredSignal_IsNeverClaimed()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesSignalInbox(store, out var inbox))
        {
            return;
        }
        var (workflowId, slot) = await LeaseWaitingSlotAsync(store);
        await inbox.PostSignalAsync(Signal(workflowId, "stale", expiresAt: T0.AddMinutes(5)), T0);

        Assert.IsType<WaitDecision.Held>(await inbox.DecideAsync(WaitFor(workflowId, slot.JobId, T0.AddDays(1)), T0.AddMinutes(5)));
        Assert.Null(Assert.Single(await inbox.ListSignalsAsync(workflowId)).ConsumedBy);

        var (fresh, freshSlot) = await LeaseWaitingSlotAsync(store);
        await inbox.PostSignalAsync(Signal(fresh, "fresh", expiresAt: T0.AddMinutes(5)), T0);
        Assert.IsType<WaitDecision.Claimed>(await inbox.DecideAsync(WaitFor(fresh, freshSlot.JobId), T0.AddMinutes(5).AddTicks(-1)));
    }

    /// <summary>
    /// Certifies that only a live slot decides: a slot that is not leased decides nothing and writes nothing,
    /// and a leased slot with a pending cancel ends the run, before and after its deadline. It claims no
    /// signal, writes no hold, and appends no successor.
    /// </summary>
    [Fact]
    public async Task Clause_5_17_SignalInbox_ASlotThatIsNotLeased_DecidesNothing_AndOneWithAPendingCancel_EndsTheRun()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesSignalInbox(store, out var inbox))
        {
            return;
        }
        var workflowId = Guid.NewGuid();
        var idle = WorkflowMember(dueTime: T0.AddDays(1));
        await store.EnqueueWorkflowAsync(Workflow(workflowId, [idle]), T0);
        await inbox.PostSignalAsync(Signal(workflowId, "pending"), T0);
        var notLeased = WaitFor(workflowId, idle.JobId);

        Assert.IsType<WaitDecision.NotLive>(await inbox.DecideAsync(notLeased, T0));
        Assert.Empty(await inbox.ListHoldsAsync(workflowId));
        Assert.Null(await store.GetJobAsync(notLeased.Successor.JobId));
        Assert.Null(Assert.Single(await inbox.ListSignalsAsync(workflowId)).ConsumedBy);

        var (cancelling, slot) = await LeaseWaitingSlotAsync(store);
        await inbox.PostSignalAsync(Signal(cancelling, "pending"), T0);
        Assert.Equal(CancelResult.CancellationRequested, await store.CancelJobAsync(slot.JobId, "operator", T0));
        var cancelled = WaitFor(cancelling, slot.JobId);

        Assert.IsType<WaitDecision.RunEnded>(await inbox.DecideAsync(cancelled, T0));
        Assert.Null(Assert.Single(await inbox.ListSignalsAsync(cancelling)).ConsumedBy);
        Assert.Empty(await inbox.ListHoldsAsync(cancelling));
        Assert.Null(await store.GetJobAsync(cancelled.Successor.JobId));

        var (late, lateSlot) = await LeaseWaitingSlotAsync(store);
        Assert.Equal(CancelResult.CancellationRequested, await store.CancelJobAsync(lateSlot.JobId, "operator", T0));
        Assert.IsType<WaitDecision.RunEnded>(await inbox.DecideAsync(WaitFor(late, lateSlot.JobId, T0.AddSeconds(30)), T0.AddMinutes(1)));
    }

    /// <summary>
    /// Certifies that a waiting run keeps its rows: while the delayed successor waits, a purge ten years out
    /// deletes nothing, and the signals and holds stay. Moving the successor to now works once; after it ran,
    /// a second move is NotReschedulable. The purge after the last member ends deletes the signals and holds.
    /// </summary>
    [Fact]
    public async Task Clause_5_17_SignalInbox_AWaitingRun_KeepsItsRowsUntilItsLastMemberIsPurged()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesSignalInbox(store, out var inbox))
        {
            return;
        }
        var (workflowId, slot) = await LeaseWaitingSlotAsync(store);
        await inbox.PostSignalAsync(Signal(workflowId, "other-key", waitKey: "later"), T0);
        var request = WaitFor(workflowId, slot.JobId);
        Assert.IsType<WaitDecision.Held>(await inbox.DecideAsync(request, T0));
        await SucceedAsync(store, slot, T0);

        Assert.Equal(0, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddYears(10), maxJobs: 32));
        Assert.Single(await inbox.ListSignalsAsync(workflowId));
        Assert.Single(await inbox.ListHoldsAsync(workflowId));

        var release = T0.AddYears(10);
        Assert.Equal(RescheduleResult.Rescheduled, await store.RescheduleAsync(request.Successor.JobId, release, "operator", release));
        var successor = Assert.Single(await ClaimAsync(store, release));
        await SucceedAsync(store, successor, release);
        Assert.Equal(RescheduleResult.NotReschedulable, await store.RescheduleAsync(request.Successor.JobId, release, "operator", release));

        Assert.Equal(2, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, release.AddYears(1), maxJobs: 32));
        Assert.Empty(await inbox.ListSignalsAsync(workflowId));
        Assert.Empty(await inbox.ListHoldsAsync(workflowId));
    }

    /// <summary>
    /// Certifies that a post in a caller transaction commits or rolls back with it: after a rollback there is
    /// no signal and the waiting successor stays delayed; after a commit the signal is stored and the
    /// successor is woken.
    /// </summary>
    [Fact]
    public async Task Clause_5_17_SignalInbox_APostCommitsAndRollsBackWithTheCallersTransaction()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesSignalInbox(store, out var inbox) || !store.SupportsTransactionalEnqueue)
        {
            return;
        }
        var (workflowId, slot) = await LeaseWaitingSlotAsync(store);
        var request = WaitFor(workflowId, slot.JobId, T0.AddDays(2));
        Assert.IsType<WaitDecision.Held>(await inbox.DecideAsync(request, T0));
        await SucceedAsync(store, slot, T0);

        using (var transaction = BeginTransaction(store))
        {
            Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(Signal(workflowId, "rolled-back"), T0.AddMinutes(1), transaction));
            transaction.Rollback();
        }
        Assert.Empty(await inbox.ListSignalsAsync(workflowId));
        Assert.Equal(T0.AddDays(2), (await store.GetJobAsync(request.Successor.JobId))!.DueTime);

        using (var transaction = BeginTransaction(store))
        {
            Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(Signal(workflowId, "committed"), T0.AddMinutes(2), transaction));
            transaction.Commit();
        }
        Assert.Equal("committed", Assert.Single(await inbox.ListSignalsAsync(workflowId)).DedupeKey);
        Assert.Equal(T0.AddMinutes(2), (await store.GetJobAsync(request.Successor.JobId))!.DueTime);
    }

    /// <summary>
    /// Certifies that a repeat in the same caller transaction is AlreadyPresent, as it is outside one, and
    /// that the transaction then commits with one signal stored.
    /// </summary>
    [Fact]
    public async Task Clause_5_17_SignalInbox_ARepeatInTheSameCallersTransaction_IsAlreadyPresent_AndCommits()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesSignalInbox(store, out var inbox) || !store.SupportsTransactionalEnqueue)
        {
            return;
        }
        var (workflowId, _) = await LeaseWaitingSlotAsync(store);
        var signal = Signal(workflowId, "twice");

        using (var transaction = BeginTransaction(store))
        {
            Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(signal, T0, transaction));
            Assert.Equal(SignalPostResult.AlreadyPresent, await inbox.PostSignalAsync(signal with { SignalId = Guid.NewGuid() }, T0, transaction));
            Assert.Null(Record.Exception(transaction.Commit));
        }

        Assert.Equal(signal.SignalId, Assert.Single(await inbox.ListSignalsAsync(workflowId)).SignalId);
    }

    /// <summary>
    /// Certifies that a post still open in a caller transaction never loses the wake of a slot that decides
    /// meanwhile. Either the commit fails and stores no signal, or it succeeds and the slot claimed the
    /// signal or its successor is due by the post's instant. A store that locks the run's inbox row makes the
    /// decision wait for the commit; the In-Memory Store fails the commit instead.
    /// </summary>
    [Fact]
    public async Task Clause_5_17_SignalInbox_APostOpenInACallerTransaction_NeverLosesTheWakeOfARacingDecision()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesSignalInbox(store, out var inbox) || !store.SupportsTransactionalEnqueue)
        {
            return;
        }
        var (workflowId, slot) = await LeaseWaitingSlotAsync(store);
        var request = WaitFor(workflowId, slot.JobId, T0.AddDays(2));
        var postedAt = T0.AddMinutes(1);
        using var transaction = BeginTransaction(store);
        Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(Signal(workflowId, "racing"), postedAt, transaction));

        var decision = Task.Run(async () => await inbox.DecideAsync(request, postedAt));
        // Give the decision time to run against the open post. The outcome below, not this wait, decides
        // which result is valid.
        await Task.WhenAny(decision, Task.Delay(TimeSpan.FromMilliseconds(500)));
        var commitError = Record.Exception(transaction.Commit);
        var decided = await decision;

        var signals = await inbox.ListSignalsAsync(workflowId);
        if (commitError is not null)
        {
            Assert.Empty(signals);
        }
        else if (decided is not WaitDecision.Claimed)
        {
            Assert.IsType<WaitDecision.Held>(decided);
            Assert.True(
                (await store.GetJobAsync(request.Successor.JobId))!.DueTime <= postedAt,
                "The post committed, the racing slot held, and its successor still waits: the wake was lost.");
        }
        Assert.True(commitError is not null || signals.Count == 1, "A committed post stored no signal.");
    }

    /// <summary>
    /// Certifies that slots deciding at the same time claim one pending signal once: at most one slot gets
    /// it, and the stored signal names that slot.
    /// </summary>
    [Fact]
    public async Task Clause_5_17_SignalInbox_ConcurrentDecisions_ClaimASignalOnce()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesSignalInbox(store, out var inbox))
        {
            return;
        }
        var workflowId = Guid.NewGuid();
        var slots = Enumerable.Range(0, 4).Select(_ => WorkflowMember()).ToList();
        await store.EnqueueWorkflowAsync(Workflow(workflowId, slots), T0);
        Assert.Equal(4, (await ClaimAsync(store, T0)).Count);
        await inbox.PostSignalAsync(Signal(workflowId, "only"), T0);

        var decisions = await Task.WhenAll(slots.Select(s => Task.Run(async () => await inbox.DecideAsync(WaitFor(workflowId, s.JobId), T0))));

        var claims = decisions.OfType<WaitDecision.Claimed>().ToList();
        var claim = Assert.Single(claims);
        Assert.Equal(claim.Signal.ConsumedBy, Assert.Single(await inbox.ListSignalsAsync(workflowId)).ConsumedBy);
        Assert.Equal(3, decisions.OfType<WaitDecision.Held>().Count());
    }

    /// <summary>
    /// Certifies the bounds: a payload over <see cref="StoreBounds.MaxSignalPayloadBytes"/> and a dedupe or
    /// wait key over <see cref="InboxSignal.MaxKeyLength"/> characters are rejected and store nothing, and a
    /// payload and keys at the bounds are stored.
    /// </summary>
    [Fact]
    public async Task Clause_5_17_SignalInbox_APayloadOrKeyOverItsBound_IsRejected()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesSignalInbox(store, out var inbox))
        {
            return;
        }
        var (workflowId, _) = await LeaseWaitingSlotAsync(store);
        var max = store.Bounds.MaxSignalPayloadBytes;
        var longKey = new string('k', InboxSignal.MaxKeyLength);

        await Assert.ThrowsAnyAsync<ArgumentException>(async () =>
            await inbox.PostSignalAsync(Signal(workflowId, "big") with { Payload = BlobContent(max + 1) }, T0));
        await Assert.ThrowsAnyAsync<ArgumentException>(async () =>
            await inbox.PostSignalAsync(Signal(workflowId, longKey + "k"), T0));
        await Assert.ThrowsAnyAsync<ArgumentException>(async () =>
            await inbox.PostSignalAsync(Signal(workflowId, "key", waitKey: longKey + "k"), T0));
        Assert.Empty(await inbox.ListSignalsAsync(workflowId));

        Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(
            Signal(workflowId, longKey, waitKey: longKey) with { Payload = BlobContent(max, seed: 9) }, T0));
        Assert.Equal(BlobContent(max, seed: 9), Assert.Single(await inbox.ListSignalsAsync(workflowId)).Payload.ToArray());
    }

    /// <summary>A control hold of <paramref name="slotId"/> asked by its <paramref name="attempt"/>, by default its first lease.</summary>
    private static ControlHoldRequest HoldFor(Guid workflowId, Guid slotId, Guid controlId, HoldReason reason = HoldReason.Paused, int attempt = 1)
        => new()
        {
            WorkflowId = workflowId,
            SlotId = slotId,
            Attempt = attempt,
            Successor = WorkflowMember(dueTime: FarFuture) with { Parents = [slotId] },
            Reason = reason,
            ControlId = controlId,
        };

    /// <summary>
    /// Certifies a control hold: it appends the successor and writes one hold with the control and the
    /// reason, and no wait key or deadline. It is keyed by the slot: a later hold or decision of the slot,
    /// for another control too, reads the same hold back and writes nothing. A wait reason is rejected.
    /// </summary>
    [Fact]
    public async Task Clause_5_17_SignalInbox_AControlHold_AppendsItsSuccessor_AndIsReadBackOnEveryCall()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesSignalInbox(store, out var inbox))
        {
            return;
        }
        var (workflowId, slot) = await LeaseWaitingSlotAsync(store);
        var request = HoldFor(workflowId, slot.JobId, Guid.NewGuid(), HoldReason.Quarantined);
        await Assert.ThrowsAnyAsync<ArgumentException>(async () => await inbox.HoldAsync(request with { Reason = HoldReason.Wait }, T0));

        var held = Assert.IsType<WaitDecision.Held>(await inbox.HoldAsync(request, T0)).Hold;
        var again = Assert.IsType<WaitDecision.Held>(await inbox.HoldAsync(HoldFor(workflowId, slot.JobId, Guid.NewGuid()), T0.AddSeconds(1))).Hold;
        var decided = Assert.IsType<WaitDecision.Held>(await inbox.DecideAsync(WaitFor(workflowId, slot.JobId), T0.AddSeconds(2))).Hold;

        Assert.Equal(
            (workflowId, slot.JobId, request.Successor.JobId, HoldReason.Quarantined, (Guid?)request.ControlId, (string?)null, (DateTimeOffset?)null, T0),
            (held.WorkflowId, held.DecidingSlotId, held.SuccessorJobId, held.Reason, held.ControlId, held.WaitKey, held.Deadline, held.DecidedAt));
        Assert.Equal(held, again);
        Assert.Equal(held, decided);
        Assert.Equal(held, Assert.Single(await inbox.ListHoldsAsync(workflowId)));
        var successor = (await store.GetJobAsync(request.Successor.JobId))!;
        Assert.Equal((JobState.AwaitingParent, FarFuture), (successor.State, successor.DueTime));
        Assert.Equal(2, (await store.GetWorkflowAsync(workflowId))!.Members.Count);
    }

    /// <summary>
    /// Certifies that a hold whose successor an earlier attempt of the slot appended already moves that
    /// successor to the hold's due time, so no worker takes it once the slot ends: a control hold to far in the
    /// future, where the scan of its control finds it, and a wait hold to its deadline.
    /// </summary>
    [Fact]
    public async Task Clause_5_17_SignalInbox_AHold_MovesTheSuccessorAnEarlierAttemptAppended_ToTheHoldsDueTime()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesSignalInbox(store, out var inbox))
        {
            return;
        }
        var (held, holder) = await LeaseWaitingSlotAsync(store);
        var hold = HoldFor(held, holder.JobId, Guid.NewGuid());
        var (waiting, waiter) = await LeaseWaitingSlotAsync(store);
        var wait = WaitFor(waiting, waiter.JobId, deadline: T0.AddHours(1));
        foreach (var (workflowId, successor) in new[] { (held, hold.Successor), (waiting, wait.Successor) })
        {
            Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(
                new WorkflowDefinition { WorkflowId = workflowId, Members = [successor with { DueTime = T0 }], IsAppend = true }, T0));
        }

        Assert.IsType<WaitDecision.Held>(await inbox.HoldAsync(hold, T0.AddSeconds(1)));
        Assert.IsType<WaitDecision.Held>(await inbox.DecideAsync(wait, T0.AddSeconds(1)));
        await SucceedAsync(store, holder, T0.AddSeconds(2));
        await SucceedAsync(store, waiter, T0.AddSeconds(2));

        Assert.Empty(await ClaimAsync(store, T0.AddMinutes(1)));
        var paused = (await store.GetJobAsync(hold.Successor.JobId))!;
        Assert.Equal((JobState.Scheduled, FarFuture), (paused.State, paused.DueTime));
        Assert.Equal(T0.AddHours(1), (await store.GetJobAsync(wait.Successor.JobId))!.DueTime);
        Assert.Equal(holder.JobId, Assert.Single(await inbox.FindControlHoldsAsync(hold.ControlId, T0.AddMinutes(1), null, 10)).DecidingSlotId);
    }

    /// <summary>
    /// Certifies that a control hold of a slot that claimed a signal or timed out before still holds, and passes
    /// the claim or the timeout on to its successor: the slot reads the hold back, and the successor, once it
    /// runs, decides the same claim or timeout, not a later signal or one received by the deadline.
    /// </summary>
    [Fact]
    public async Task Clause_5_17_SignalInbox_AControlHold_PassesTheSlotsEarlierClaimOrTimeoutToItsSuccessor()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesSignalInbox(store, out var inbox))
        {
            return;
        }
        var (claimed, claimer) = await LeaseWaitingSlotAsync(store);
        var answer = Signal(claimed, "answer");
        await inbox.PostSignalAsync(answer, T0);
        Assert.IsType<WaitDecision.Claimed>(await inbox.DecideAsync(WaitFor(claimed, claimer.JobId), T0));
        var afterClaim = HoldFor(claimed, claimer.JobId, Guid.NewGuid());

        var held = Assert.IsType<WaitDecision.Held>(await inbox.HoldAsync(afterClaim, T0.AddSeconds(1))).Hold;
        Assert.Equal((claimer.JobId, afterClaim.Successor.JobId, (Guid?)afterClaim.ControlId), (held.DecidingSlotId, held.SuccessorJobId, held.ControlId));
        Assert.Equal(held, Assert.IsType<WaitDecision.Held>(await inbox.DecideAsync(WaitFor(claimed, claimer.JobId), T0.AddSeconds(2))).Hold);
        var passed = Assert.Single(await inbox.ListSignalsAsync(claimed));
        Assert.Equal(
            (answer.SignalId, (Guid?)afterClaim.Successor.JobId, (SignalDisposition?)SignalDisposition.Consumed, (DateTimeOffset?)T0),
            (passed.SignalId, passed.ConsumedBy, passed.Disposition, passed.ConsumedAt));
        await inbox.PostSignalAsync(Signal(claimed, "later"), T0.AddSeconds(3));
        var successor = await ResumeAsync(store, claimer, afterClaim.Successor.JobId, T0.AddSeconds(4));
        Assert.Equal(answer.SignalId, Assert.IsType<WaitDecision.Claimed>(await inbox.DecideAsync(WaitFor(claimed, successor.JobId), T0.AddSeconds(5))).Signal.SignalId);
        Assert.Null((await inbox.ListSignalsAsync(claimed)).Single(s => s.DedupeKey == "later").ConsumedBy);

        var (timing, timer) = await LeaseWaitingSlotAsync(store);
        Assert.IsType<WaitDecision.TimedOut>(await inbox.DecideAsync(WaitFor(timing, timer.JobId, deadline: T0), T0));
        await inbox.PostSignalAsync(Signal(timing, "on time"), T0);
        var afterTimeout = HoldFor(timing, timer.JobId, Guid.NewGuid());

        var timeoutHeld = Assert.IsType<WaitDecision.Held>(await inbox.HoldAsync(afterTimeout, T0.AddSeconds(1))).Hold;
        Assert.Equal(timeoutHeld, Assert.IsType<WaitDecision.Held>(await inbox.DecideAsync(WaitFor(timing, timer.JobId, deadline: T0), T0.AddSeconds(2))).Hold);
        var resumed = await ResumeAsync(store, timer, afterTimeout.Successor.JobId, T0.AddSeconds(3));
        Assert.IsType<WaitDecision.TimedOut>(await inbox.DecideAsync(WaitFor(timing, resumed.JobId, deadline: T0), T0.AddSeconds(4)));
        Assert.Null(Assert.Single(await inbox.ListSignalsAsync(timing)).ConsumedBy);
    }

    /// <summary>
    /// Certifies that only a live slot holds: a slot that is not leased holds nothing, also when it claimed a
    /// signal before, which stays its claim, and a leased slot with a pending cancel ends the run. A slot leased
    /// by another attempt, or by the asking attempt past its lease, holds nothing either, and its retry keeps the
    /// signal it claimed. None of them writes a hold or appends a successor.
    /// </summary>
    [Fact]
    public async Task Clause_5_17_SignalInbox_AControlHold_HoldsOnlyALiveSlot()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesSignalInbox(store, out var inbox))
        {
            return;
        }
        var (raced, stale) = await LeaseWaitingSlotAsync(store);
        var lapsed = T0 + Lease + TimeSpan.FromSeconds(1);
        Assert.Equal(1, await store.ExpireLeasesAsync(lapsed, maxJobs: 32, DefaultQueues, TwoAttempts));
        var retryAt = lapsed.AddMinutes(1);
        var retry = Assert.Single(await ClaimAsync(store, retryAt));
        await inbox.PostSignalAsync(Signal(raced, "answer"), retryAt);
        Assert.IsType<WaitDecision.Claimed>(await inbox.DecideAsync(WaitFor(raced, retry.JobId), retryAt));
        var fromTheStaleAttempt = HoldFor(raced, stale.JobId, Guid.NewGuid(), attempt: stale.Attempt);
        var pastTheLease = HoldFor(raced, retry.JobId, Guid.NewGuid(), attempt: retry.Attempt);

        Assert.IsType<WaitDecision.NotLive>(await inbox.HoldAsync(fromTheStaleAttempt, retryAt.AddSeconds(1)));
        Assert.IsType<WaitDecision.NotLive>(await inbox.HoldAsync(pastTheLease, retry.LeaseExpiry!.Value));
        Assert.Empty(await inbox.ListHoldsAsync(raced));
        Assert.Null(await store.GetJobAsync(fromTheStaleAttempt.Successor.JobId));
        Assert.Null(await store.GetJobAsync(pastTheLease.Successor.JobId));
        Assert.Equal(retry.JobId, Assert.Single(await inbox.ListSignalsAsync(raced)).ConsumedBy);
        var (claimed, claimer) = await LeaseWaitingSlotAsync(store);
        await inbox.PostSignalAsync(Signal(claimed, "answer"), T0);
        Assert.IsType<WaitDecision.Claimed>(await inbox.DecideAsync(WaitFor(claimed, claimer.JobId), T0));
        await SucceedAsync(store, claimer, T0);
        var afterEnd = HoldFor(claimed, claimer.JobId, Guid.NewGuid());

        Assert.IsType<WaitDecision.NotLive>(await inbox.HoldAsync(afterEnd, T0.AddSeconds(1)));
        Assert.Empty(await inbox.ListHoldsAsync(claimed));
        Assert.Null(await store.GetJobAsync(afterEnd.Successor.JobId));
        Assert.Equal(claimer.JobId, Assert.Single(await inbox.ListSignalsAsync(claimed)).ConsumedBy);

        var idleWorkflow = Guid.NewGuid();
        var idle = WorkflowMember(dueTime: T0.AddDays(1));
        await store.EnqueueWorkflowAsync(Workflow(idleWorkflow, [idle]), T0);
        var notLeased = HoldFor(idleWorkflow, idle.JobId, Guid.NewGuid());
        Assert.IsType<WaitDecision.NotLive>(await inbox.HoldAsync(notLeased, T0));
        Assert.Empty(await inbox.ListHoldsAsync(idleWorkflow));
        Assert.Null(await store.GetJobAsync(notLeased.Successor.JobId));

        var (cancelling, slot) = await LeaseWaitingSlotAsync(store);
        Assert.Equal(CancelResult.CancellationRequested, await store.CancelJobAsync(slot.JobId, "operator", T0));
        var cancelled = HoldFor(cancelling, slot.JobId, Guid.NewGuid());
        Assert.IsType<WaitDecision.RunEnded>(await inbox.HoldAsync(cancelled, T0));
        Assert.Empty(await inbox.ListHoldsAsync(cancelling));
        Assert.Null(await store.GetJobAsync(cancelled.Successor.JobId));
    }

    /// <summary>
    /// Certifies that a post never wakes a control hold or a budget hold: signals on any key leave its successor
    /// where the hold put it, and stay pending in the inbox, while a wait hold of another run on the same key is
    /// woken.
    /// </summary>
    [Theory]
    [InlineData(HoldReason.Quarantined)]
    [InlineData(HoldReason.BudgetExhausted)]
    public async Task Clause_5_17_SignalInbox_APost_NeverWakesAControlHold(HoldReason reason)
    {
        var store = await CreateStoreAsync();
        if (!ProvidesSignalInbox(store, out var inbox))
        {
            return;
        }
        var (workflowId, slot) = await LeaseWaitingSlotAsync(store);
        var hold = HoldFor(workflowId, slot.JobId, Guid.NewGuid(), reason);
        Assert.Equal(reason, Assert.IsType<WaitDecision.Held>(await inbox.HoldAsync(hold, T0)).Hold.Reason);
        await SucceedAsync(store, slot, T0);
        var (waiting, waiter) = await LeaseWaitingSlotAsync(store);
        var wait = WaitFor(waiting, waiter.JobId);
        Assert.IsType<WaitDecision.Held>(await inbox.DecideAsync(wait, T0));
        await SucceedAsync(store, waiter, T0);

        Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(Signal(workflowId, "one"), T0.AddMinutes(1)));
        Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(Signal(workflowId, "two", waitKey: "other"), T0.AddMinutes(2)));
        Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(Signal(waiting, "three"), T0.AddMinutes(3)));

        Assert.Equal(FarFuture, (await store.GetJobAsync(hold.Successor.JobId))!.DueTime);
        Assert.All(await inbox.ListSignalsAsync(workflowId), s => Assert.Null(s.ConsumedBy));
        Assert.Equal(T0.AddMinutes(3), (await store.GetJobAsync(wait.Successor.JobId))!.DueTime);
    }

    /// <summary>
    /// Certifies the scan a lift or a release runs: across workflows it finds exactly the holds its control
    /// wrote whose successor still waits past the given instant, every one once across pages of one, in
    /// the store's order of the deciding slot's id, and no hold of another control or of a wait. A successor due by then,
    /// or one that ran, is not found.
    /// </summary>
    [Fact]
    public async Task Clause_5_17_SignalInbox_ControlHolds_AreFoundByTheirControl_WhileTheirSuccessorWaits()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesSignalInbox(store, out var inbox))
        {
            return;
        }
        var (control, other) = (Guid.NewGuid(), Guid.NewGuid());
        var held = new List<ControlHoldRequest>();
        foreach (var holdBy in new[] { control, control, control, control, other })
        {
            var (workflowId, slot) = await LeaseWaitingSlotAsync(store);
            var request = HoldFor(workflowId, slot.JobId, holdBy);
            Assert.IsType<WaitDecision.Held>(await inbox.HoldAsync(request, T0));
            await SucceedAsync(store, slot, T0);
            held.Add(request);
        }
        var (waiting, waiter) = await LeaseWaitingSlotAsync(store);
        Assert.IsType<WaitDecision.Held>(await inbox.DecideAsync(WaitFor(waiting, waiter.JobId), T0));
        var released = held[1].Successor.JobId;
        Assert.Equal(RescheduleResult.Rescheduled, await store.RescheduleAsync(released, T0.AddMinutes(1), "operator", T0.AddMinutes(1)));
        var ran = held[2].Successor.JobId;
        Assert.Equal(RescheduleResult.Rescheduled, await store.RescheduleAsync(ran, T0, "operator", T0));
        Assert.Equal(ran, Assert.Single(await ClaimAsync(store, T0)).JobId);

        var found = new List<RunHold>();
        Guid? after = null;
        for (var pages = 0; pages < 4 && await inbox.FindControlHoldsAsync(control, T0.AddMinutes(1), after, 1) is { Count: > 0 } page; pages++)
        {
            found.Add(Assert.Single(page));
            after = page[^1].DecidingSlotId;
        }

        var onePage = await inbox.FindControlHoldsAsync(control, T0.AddMinutes(1), null, 10);
        Assert.Equal(new[] { held[0].SlotId, held[3].SlotId }.Order(), found.Select(h => h.DecidingSlotId).Order());
        Assert.Equal(onePage, found);
        Assert.Equal(3, (await inbox.FindControlHoldsAsync(control, T0, null, 10)).Count);
        Assert.Empty(await inbox.FindControlHoldsAsync(Guid.NewGuid(), T0, null, 10));
    }

    /// <summary>
    /// Certifies that a held run keeps its rows: while the held successor waits, a purge ten years out deletes
    /// nothing, and the workflow, its members, its signals, and its hold stay.
    /// </summary>
    [Fact]
    public async Task Clause_5_17_SignalInbox_AHeldRun_KeepsEveryRowThroughAPurge()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesSignalInbox(store, out var inbox))
        {
            return;
        }
        var (workflowId, slot) = await LeaseWaitingSlotAsync(store);
        Assert.IsType<WaitDecision.Held>(await inbox.HoldAsync(HoldFor(workflowId, slot.JobId, Guid.NewGuid()), T0));
        await SucceedAsync(store, slot, T0);
        await inbox.PostSignalAsync(Signal(workflowId, "pending"), T0);

        Assert.Equal(0, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddYears(10), maxJobs: 32));

        Assert.Equal(2, (await store.GetWorkflowAsync(workflowId))!.Members.Count);
        Assert.Single(await inbox.ListSignalsAsync(workflowId));
        Assert.Single(await inbox.ListHoldsAsync(workflowId));
    }

    /// <summary>
    /// Certifies a denial: the denied signal stays claimed by the slot, as Denied with the claim instant, and
    /// the slot's next decision claims the next signal and reads it back. A second denial is Denied and writes
    /// nothing. A slot that denied its only signal holds on its next decision or control hold, and a repeat of
    /// the denied signal is AlreadyPresent and wakes nothing.
    /// </summary>
    [Fact]
    public async Task Clause_5_17_SignalInbox_ADeniedSignal_StaysClaimed_AndTheSlotDecidesAgain()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesSignalInbox(store, out var inbox))
        {
            return;
        }
        var (workflowId, slot) = await LeaseWaitingSlotAsync(store);
        var refused = Signal(workflowId, "refused");
        var accepted = Signal(workflowId, "accepted", content: 5);
        await inbox.PostSignalAsync(refused, T0);
        await inbox.PostSignalAsync(accepted, T0);
        Assert.Equal(refused.SignalId, Assert.IsType<WaitDecision.Claimed>(await inbox.DecideAsync(WaitFor(workflowId, slot.JobId), T0.AddSeconds(1))).Signal.SignalId);

        Assert.Equal(SignalDenyResult.Denied, await inbox.DenySignalAsync(workflowId, slot.JobId, refused.SignalId, T0.AddSeconds(2)));

        var denied = (await inbox.ListSignalsAsync(workflowId)).Single(s => s.SignalId == refused.SignalId);
        Assert.Equal(slot.JobId, denied.ConsumedBy);
        Assert.Equal(SignalDisposition.Denied, denied.Disposition);
        Assert.Equal(T0.AddSeconds(1), denied.ConsumedAt);
        var next = Assert.IsType<WaitDecision.Claimed>(await inbox.DecideAsync(WaitFor(workflowId, slot.JobId), T0.AddSeconds(3)));
        Assert.Equal(accepted.SignalId, next.Signal.SignalId);
        Assert.Equal(SignalDisposition.Consumed, next.Signal.Disposition);
        Assert.Equal(accepted.SignalId, Assert.IsType<WaitDecision.Claimed>(await inbox.DecideAsync(WaitFor(workflowId, slot.JobId), T0.AddSeconds(4))).Signal.SignalId);
        Assert.Equal(SignalDenyResult.Denied, await inbox.DenySignalAsync(workflowId, slot.JobId, refused.SignalId, T0.AddSeconds(5)));
        Assert.Equal(Facts(denied), Facts((await inbox.ListSignalsAsync(workflowId)).Single(s => s.SignalId == refused.SignalId)));

        var (waiting, waiter) = await LeaseWaitingSlotAsync(store);
        var lone = Signal(waiting, "lone");
        await inbox.PostSignalAsync(lone, T0);
        Assert.IsType<WaitDecision.Claimed>(await inbox.DecideAsync(WaitFor(waiting, waiter.JobId), T0));
        Assert.Equal(SignalDenyResult.Denied, await inbox.DenySignalAsync(waiting, waiter.JobId, lone.SignalId, T0));
        var request = WaitFor(waiting, waiter.JobId, T0.AddDays(2));
        Assert.IsType<WaitDecision.Held>(await inbox.DecideAsync(request, T0));
        await SucceedAsync(store, waiter, T0);
        Assert.Equal(SignalPostResult.AlreadyPresent, await inbox.PostSignalAsync(lone, T0.AddMinutes(1)));
        Assert.Equal(T0.AddDays(2), (await store.GetJobAsync(request.Successor.JobId))!.DueTime);

        var (paused, pausing) = await LeaseWaitingSlotAsync(store);
        var only = Signal(paused, "only");
        await inbox.PostSignalAsync(only, T0);
        Assert.IsType<WaitDecision.Claimed>(await inbox.DecideAsync(WaitFor(paused, pausing.JobId), T0));
        Assert.Equal(SignalDenyResult.Denied, await inbox.DenySignalAsync(paused, pausing.JobId, only.SignalId, T0));
        var hold = HoldFor(paused, pausing.JobId, Guid.NewGuid());
        Assert.Equal(hold.ControlId, Assert.IsType<WaitDecision.Held>(await inbox.HoldAsync(hold, T0)).Hold.ControlId);
        Assert.NotNull(await store.GetJobAsync(hold.Successor.JobId));
    }

    /// <summary>
    /// Certifies that only a live slot denies, and only its own consumed claim: a pending signal, another
    /// slot's claim, and an unknown signal are NotClaimed, and a slot that is not leased gets NotLive. None
    /// changes a signal.
    /// </summary>
    [Fact]
    public async Task Clause_5_17_SignalInbox_ADenial_NeedsALiveSlotAndItsOwnClaim()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesSignalInbox(store, out var inbox))
        {
            return;
        }
        var (workflowId, first) = await LeaseWaitingSlotAsync(store);
        var second = WorkflowMember();
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(Workflow(workflowId, [second], isAppend: true), T0));
        Assert.Equal(second.JobId, Assert.Single(await ClaimAsync(store, T0)).JobId);
        var one = Signal(workflowId, "one");
        var two = Signal(workflowId, "two");
        await inbox.PostSignalAsync(one, T0);
        await inbox.PostSignalAsync(two, T0);
        Assert.IsType<WaitDecision.Claimed>(await inbox.DecideAsync(WaitFor(workflowId, first.JobId), T0));
        var before = await inbox.ListSignalsAsync(workflowId);

        Assert.Equal(SignalDenyResult.NotClaimed, await inbox.DenySignalAsync(workflowId, second.JobId, one.SignalId, T0));
        Assert.Equal(SignalDenyResult.NotClaimed, await inbox.DenySignalAsync(workflowId, first.JobId, two.SignalId, T0));
        Assert.Equal(SignalDenyResult.NotClaimed, await inbox.DenySignalAsync(workflowId, first.JobId, Guid.NewGuid(), T0));
        await SucceedAsync(store, first, T0);
        Assert.Equal(SignalDenyResult.NotLive, await inbox.DenySignalAsync(workflowId, first.JobId, one.SignalId, T0));

        Assert.Equal(before.Select(Facts), (await inbox.ListSignalsAsync(workflowId)).Select(Facts));
    }

    /// <summary>
    /// Certifies that a denied signal does not count toward the cap of
    /// <see cref="StoreBounds.MaxPendingSignalsPerRun"/>: after a denial the run takes a full cap of new signals,
    /// and only the post past it is InboxFull.
    /// </summary>
    [Fact]
    public async Task Clause_5_17_SignalInbox_ADeniedSignal_DoesNotCountTowardTheCap()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesSignalInbox(store, out var inbox))
        {
            return;
        }
        var (workflowId, slot) = await LeaseWaitingSlotAsync(store);
        var refused = Signal(workflowId, "refused");
        await inbox.PostSignalAsync(refused, T0);
        Assert.IsType<WaitDecision.Claimed>(await inbox.DecideAsync(WaitFor(workflowId, slot.JobId), T0));
        Assert.Equal(SignalDenyResult.Denied, await inbox.DenySignalAsync(workflowId, slot.JobId, refused.SignalId, T0));

        for (var i = 0; i < store.Bounds.MaxPendingSignalsPerRun; i++)
        {
            Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(Signal(workflowId, $"s{i}"), T0));
        }

        Assert.Equal(SignalPostResult.InboxFull, await inbox.PostSignalAsync(Signal(workflowId, "one-too-many"), T0));
    }

    /// <summary>
    /// Certifies that no other slot claims a denied signal: a second waiting slot of the run passes over it,
    /// claims the next signal, and holds when no other signal is left. The denied signal stays with its denier.
    /// </summary>
    [Fact]
    public async Task Clause_5_17_SignalInbox_ADeniedSignal_IsNeverClaimedByAnotherSlot()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesSignalInbox(store, out var inbox))
        {
            return;
        }
        var (workflowId, denier) = await LeaseWaitingSlotAsync(store);
        var refused = Signal(workflowId, "refused");
        await inbox.PostSignalAsync(refused, T0);
        Assert.IsType<WaitDecision.Claimed>(await inbox.DecideAsync(WaitFor(workflowId, denier.JobId), T0));
        Assert.Equal(SignalDenyResult.Denied, await inbox.DenySignalAsync(workflowId, denier.JobId, refused.SignalId, T0));
        var accepted = Signal(workflowId, "accepted");
        await inbox.PostSignalAsync(accepted, T0.AddSeconds(1));
        var (second, third) = (WorkflowMember(), WorkflowMember());
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(Workflow(workflowId, [second, third], isAppend: true), T0));
        Assert.Equal(2, (await ClaimAsync(store, T0)).Count);

        Assert.Equal(accepted.SignalId, Assert.IsType<WaitDecision.Claimed>(await inbox.DecideAsync(WaitFor(workflowId, second.JobId), T0.AddSeconds(2))).Signal.SignalId);
        Assert.IsType<WaitDecision.Held>(await inbox.DecideAsync(WaitFor(workflowId, third.JobId), T0.AddSeconds(3)));

        var stored = (await inbox.ListSignalsAsync(workflowId)).Single(s => s.SignalId == refused.SignalId);
        Assert.Equal((denier.JobId, SignalDisposition.Denied), (stored.ConsumedBy, stored.Disposition));
    }

    /// <summary>
    /// Certifies that a control hold of a slot that denied one signal and then claimed another passes only the
    /// consumed claim to its successor: the denied signal stays with its denier, and the successor, once it
    /// runs, decides the consumed claim.
    /// </summary>
    [Fact]
    public async Task Clause_5_17_SignalInbox_AHoldAfterADenial_PassesTheConsumedClaim_NotTheDeniedOne()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesSignalInbox(store, out var inbox))
        {
            return;
        }
        var (workflowId, slot) = await LeaseWaitingSlotAsync(store);
        var refused = Signal(workflowId, "refused");
        var accepted = Signal(workflowId, "accepted");
        await inbox.PostSignalAsync(refused, T0);
        await inbox.PostSignalAsync(accepted, T0);
        Assert.Equal(refused.SignalId, Assert.IsType<WaitDecision.Claimed>(await inbox.DecideAsync(WaitFor(workflowId, slot.JobId), T0)).Signal.SignalId);
        Assert.Equal(SignalDenyResult.Denied, await inbox.DenySignalAsync(workflowId, slot.JobId, refused.SignalId, T0));
        Assert.Equal(accepted.SignalId, Assert.IsType<WaitDecision.Claimed>(await inbox.DecideAsync(WaitFor(workflowId, slot.JobId), T0)).Signal.SignalId);
        var hold = HoldFor(workflowId, slot.JobId, Guid.NewGuid());

        Assert.IsType<WaitDecision.Held>(await inbox.HoldAsync(hold, T0.AddSeconds(1)));

        var signals = await inbox.ListSignalsAsync(workflowId);
        var denied = signals.Single(s => s.SignalId == refused.SignalId);
        Assert.Equal(((Guid?)slot.JobId, (SignalDisposition?)SignalDisposition.Denied), (denied.ConsumedBy, denied.Disposition));
        var passed = signals.Single(s => s.SignalId == accepted.SignalId);
        Assert.Equal(((Guid?)hold.Successor.JobId, (SignalDisposition?)SignalDisposition.Consumed), (passed.ConsumedBy, passed.Disposition));
        var successor = await ResumeAsync(store, slot, hold.Successor.JobId, T0.AddSeconds(2));
        Assert.Equal(accepted.SignalId, Assert.IsType<WaitDecision.Claimed>(await inbox.DecideAsync(WaitFor(workflowId, successor.JobId), T0.AddSeconds(3))).Signal.SignalId);
    }

    /// <summary>
    /// Certifies that a denial in a caller transaction commits or rolls back with it: after a rollback the
    /// claim is Consumed and the slot's next decision reads it back; after a commit it is Denied.
    /// </summary>
    [Fact]
    public async Task Clause_5_17_SignalInbox_ADenialCommitsAndRollsBackWithTheCallersTransaction()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesSignalInbox(store, out var inbox) || !store.SupportsTransactionalEnqueue)
        {
            return;
        }
        var (workflowId, slot) = await LeaseWaitingSlotAsync(store);
        var signal = Signal(workflowId, "checked");
        await inbox.PostSignalAsync(signal, T0);
        Assert.IsType<WaitDecision.Claimed>(await inbox.DecideAsync(WaitFor(workflowId, slot.JobId), T0));

        using (var transaction = BeginTransaction(store))
        {
            Assert.Equal(SignalDenyResult.Denied, await inbox.DenySignalAsync(workflowId, slot.JobId, signal.SignalId, T0, transaction));
            transaction.Rollback();
        }
        Assert.Equal(SignalDisposition.Consumed, Assert.Single(await inbox.ListSignalsAsync(workflowId)).Disposition);
        Assert.Equal(signal.SignalId, Assert.IsType<WaitDecision.Claimed>(await inbox.DecideAsync(WaitFor(workflowId, slot.JobId), T0)).Signal.SignalId);

        using (var transaction = BeginTransaction(store))
        {
            Assert.Equal(SignalDenyResult.Denied, await inbox.DenySignalAsync(workflowId, slot.JobId, signal.SignalId, T0, transaction));
            transaction.Commit();
        }
        Assert.Equal(SignalDisposition.Denied, Assert.Single(await inbox.ListSignalsAsync(workflowId)).Disposition);
    }

    /// <summary>
    /// Certifies that a control hold in a caller transaction commits or rolls back with it: after a rollback
    /// there is no hold and no successor, the slot keeps the signal it claimed, and the slot holds again; after
    /// a commit the hold and its successor are stored, and the claim is the successor's.
    /// </summary>
    [Fact]
    public async Task Clause_5_17_SignalInbox_AControlHoldCommitsAndRollsBackWithTheCallersTransaction()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesSignalInbox(store, out var inbox) || !store.SupportsTransactionalEnqueue)
        {
            return;
        }
        var (workflowId, slot) = await LeaseWaitingSlotAsync(store);
        await inbox.PostSignalAsync(Signal(workflowId, "answer"), T0);
        Assert.IsType<WaitDecision.Claimed>(await inbox.DecideAsync(WaitFor(workflowId, slot.JobId), T0));
        var rolledBack = HoldFor(workflowId, slot.JobId, Guid.NewGuid());
        using (var transaction = BeginTransaction(store))
        {
            Assert.IsType<WaitDecision.Held>(await inbox.HoldAsync(rolledBack, T0, transaction));
            transaction.Rollback();
        }
        Assert.Empty(await inbox.ListHoldsAsync(workflowId));
        Assert.Null(await store.GetJobAsync(rolledBack.Successor.JobId));
        Assert.Equal(slot.JobId, Assert.Single(await inbox.ListSignalsAsync(workflowId)).ConsumedBy);

        var committed = HoldFor(workflowId, slot.JobId, Guid.NewGuid());
        using (var transaction = BeginTransaction(store))
        {
            Assert.IsType<WaitDecision.Held>(await inbox.HoldAsync(committed, T0, transaction));
            transaction.Commit();
        }
        Assert.Equal(committed.ControlId, Assert.Single(await inbox.ListHoldsAsync(workflowId)).ControlId);
        Assert.NotNull(await store.GetJobAsync(committed.Successor.JobId));
        Assert.Equal(committed.Successor.JobId, Assert.Single(await inbox.ListSignalsAsync(workflowId)).ConsumedBy);
    }

    /// <summary>
    /// Certifies that an expiry of a run's wait key ends only that key's unclaimed signals of that run up to the
    /// call's sequence, in every workflow of the run, at the call's instant: a claimed or denied signal, a signal
    /// posted past the sequence, another key, another run, and a signal that expired before stay as they are, and
    /// the successor of a held wait on the key does not move. A slot that decides on the key afterwards takes the
    /// signal past the sequence, a post with an expired signal's dedupe key is stored, a second expiry expires
    /// nothing, and a bad key throws.
    /// </summary>
    [Fact]
    public async Task Clause_5_17_SignalInbox_AnExpiry_EndsOnlyTheUnclaimedSignalsOfItsRunOnItsKey()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesSignalInbox(store, out var inbox))
        {
            return;
        }
        var runId = Guid.NewGuid();
        var (first, slot) = await LeaseWaitingSlotAsync(store);
        var (second, waiting) = await LeaseWaitingSlotAsync(store);
        var held = Assert.IsType<WaitDecision.Held>(await inbox.DecideAsync(WaitFor(second, waiting.JobId), T0)).Hold;
        var denied = Signal(first, "denied", runId: runId);
        var taken = Signal(first, "taken", runId: runId);
        var pending = Signal(first, "pending", runId: runId, expiresAt: FarFuture);
        var elsewhere = Signal(second, "elsewhere", runId: runId);
        var otherKey = Signal(first, "other-key", waitKey: "other", runId: runId);
        var otherRun = Signal(second, "other-run");
        var lapsed = Signal(first, "lapsed", runId: runId, expiresAt: T0.AddSeconds(1));
        foreach (var signal in new[] { denied, taken, pending, elsewhere, otherKey, otherRun, lapsed })
        {
            Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(signal, T0));
        }
        Assert.Equal(denied.SignalId, Assert.IsType<WaitDecision.Claimed>(await inbox.DecideAsync(WaitFor(first, slot.JobId), T0)).Signal.SignalId);
        Assert.Equal(SignalDenyResult.Denied, await inbox.DenySignalAsync(first, slot.JobId, denied.SignalId, T0));
        Assert.Equal(taken.SignalId, Assert.IsType<WaitDecision.Claimed>(await inbox.DecideAsync(WaitFor(first, slot.JobId), T0)).Signal.SignalId);
        var through = (await inbox.ListSignalsAsync(first)).Concat(await inbox.ListSignalsAsync(second)).Max(s => s.Sequence);
        var later = Signal(first, "later", runId: runId);
        Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(later, T0));
        var heldDue = (await store.GetJobAsync(held.SuccessorJobId))!.DueTime;
        var at = T0.AddSeconds(5);

        Assert.Equal(2, await inbox.ExpireSignalsAsync(runId, WaitKey, through, at));

        var signals = (await inbox.ListSignalsAsync(first)).Concat(await inbox.ListSignalsAsync(second)).ToDictionary(s => s.SignalId);
        Assert.Equal(
            ((Guid?)slot.JobId, (SignalDisposition?)SignalDisposition.Consumed, (DateTimeOffset?)null),
            (signals[taken.SignalId].ConsumedBy, signals[taken.SignalId].Disposition, signals[taken.SignalId].ExpiresAt));
        Assert.Equal(
            ((Guid?)slot.JobId, (SignalDisposition?)SignalDisposition.Denied, (DateTimeOffset?)null),
            (signals[denied.SignalId].ConsumedBy, signals[denied.SignalId].Disposition, signals[denied.SignalId].ExpiresAt));
        Assert.Equal(
            new DateTimeOffset?[] { at, at, null, null, T0.AddSeconds(1), null },
            new[] { pending, elsewhere, otherKey, otherRun, lapsed, later }.Select(s => signals[s.SignalId].ExpiresAt));
        Assert.Equal(heldDue, (await store.GetJobAsync(held.SuccessorJobId))!.DueTime);
        Assert.Equal(0, await inbox.ExpireSignalsAsync(runId, WaitKey, through, at.AddSeconds(1)));
        var next = WorkflowMember();
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(Workflow(first, [next], isAppend: true), at));
        Assert.Equal(next.JobId, Assert.Single(await ClaimAsync(store, at)).JobId);
        Assert.Equal(later.SignalId, Assert.IsType<WaitDecision.Claimed>(await inbox.DecideAsync(WaitFor(first, next.JobId), at)).Signal.SignalId);
        Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(Signal(first, "pending", content: 7, runId: runId), at));
        await Assert.ThrowsAnyAsync<ArgumentException>(async () => await inbox.ExpireSignalsAsync(runId, "", through, at));
        await Assert.ThrowsAnyAsync<ArgumentException>(
            async () => await inbox.ExpireSignalsAsync(runId, new string('k', InboxSignal.MaxKeyLength + 1), through, at));
    }

    /// <summary>
    /// Certifies that an expiry in a caller transaction commits or rolls back with it: after a rollback the
    /// signal has no expiry and is counted again by the next expiry; after a commit it expired at the call's instant.
    /// </summary>
    [Fact]
    public async Task Clause_5_17_SignalInbox_AnExpiryCommitsAndRollsBackWithTheCallersTransaction()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesSignalInbox(store, out var inbox) || !store.SupportsTransactionalEnqueue)
        {
            return;
        }
        var (workflowId, _) = await LeaseWaitingSlotAsync(store);
        await inbox.PostSignalAsync(Signal(workflowId, "answer"), T0);
        var at = T0.AddSeconds(5);

        using (var transaction = BeginTransaction(store))
        {
            Assert.Equal(1, await inbox.ExpireSignalsAsync(workflowId, WaitKey, long.MaxValue, at, transaction));
            transaction.Rollback();
        }
        Assert.Null(Assert.Single(await inbox.ListSignalsAsync(workflowId)).ExpiresAt);

        using (var transaction = BeginTransaction(store))
        {
            Assert.Equal(1, await inbox.ExpireSignalsAsync(workflowId, WaitKey, long.MaxValue, at, transaction));
            transaction.Commit();
        }
        Assert.Equal(at, Assert.Single(await inbox.ListSignalsAsync(workflowId)).ExpiresAt);
    }

    /// <summary>
    /// Certifies that a run's signals on a wait key are listed from every workflow of the run, in sequence order,
    /// and that no signal on another key, or of another run, is listed, also from a workflow the run shares.
    /// </summary>
    [Fact]
    public async Task Clause_5_17_SignalInbox_ARunsSignalsOnAKey_AreListedFromEveryWorkflowOfTheRun_InSequenceOrder()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesSignalInbox(store, out var inbox))
        {
            return;
        }
        var runId = Guid.NewGuid();
        var (first, _) = await LeaseWaitingSlotAsync(store);
        var (second, _) = await LeaseWaitingSlotAsync(store);
        var posts = new[]
        {
            Signal(second, "one", runId: runId),
            Signal(first, "two", runId: runId),
            Signal(second, "other-run"),
            Signal(first, "other-key", waitKey: "other", runId: runId),
            Signal(second, "three", runId: runId),
        };
        foreach (var signal in posts)
        {
            Assert.Equal(SignalPostResult.Posted, await inbox.PostSignalAsync(signal, T0));
        }

        var listed = await inbox.ListRunSignalsAsync(runId, WaitKey);

        Assert.Equal(new[] { posts[0], posts[1], posts[4] }.Select(s => s.SignalId), listed.Select(s => s.SignalId));
        Assert.Equal(listed.Select(s => s.Sequence).Order(), listed.Select(s => s.Sequence));
        Assert.Equal([posts[3].SignalId], (await inbox.ListRunSignalsAsync(runId, "other")).Select(s => s.SignalId));
        Assert.Empty(await inbox.ListRunSignalsAsync(Guid.NewGuid(), WaitKey));
        await Assert.ThrowsAnyAsync<ArgumentException>(async () => await inbox.ListRunSignalsAsync(runId, ""));
        await Assert.ThrowsAnyAsync<ArgumentException>(
            async () => await inbox.ListRunSignalsAsync(runId, new string('k', InboxSignal.MaxKeyLength + 1)));
    }
}
