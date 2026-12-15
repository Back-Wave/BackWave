using System.Text.Json;
using BackWave.Jobs;
using BackWave.Storage;

namespace BackWave.Pro.Agents;

/// <summary>
/// How a child run ended, as the node after it reads it: the kind, why, the final state's bytes and serializer, and
/// the full name of the type the child keeps its state as, when known.
/// </summary>
internal sealed record ChildEnd(Guid RunId, ChildEndKind Kind, string Reason, ReadOnlyMemory<byte> State, JsonSerializerOptions? Json, string? StateType);

/// <summary>How a child run ended.</summary>
internal enum ChildEndKind
{
    Completed,
    Failed,
    Cancelled,
}

/// <summary>
/// One run above a child run, as the child's seed records it at its start: the run, its agent, the deployment
/// it started in, the capabilities its agent declared, its control epoch at start, and the <see cref="SlotLineage"/>
/// of the start slot that started the run below it.
/// </summary>
internal sealed record Delegator(
    Guid RunId, string Definition, string Deployment, IReadOnlyList<string> Capabilities, long StartEpoch,
    IReadOnlyList<Guid> Executions, IReadOnlyList<Guid> AfterAWait)
{
    public static Delegator Of(AgentSeed seed, SlotLineage lineage) => new(
        seed.RunId, seed.Definition, seed.Deployment, seed.Capabilities, seed.StartEpoch, [.. lineage.Executions], [.. lineage.AfterAWait]);
}

/// <summary>What a run may do through the runs above it, as pure functions of its chain and the active controls.</summary>
internal static class Delegation
{
    /// <summary>
    /// The capabilities <paramref name="subject"/> may use at dispatch under <paramref name="active"/>: those its
    /// own agent and the agent of every run above it declared, less those the controls take away from it or from
    /// one of those runs. Empty while a cancel or a quarantine applies to it.
    /// </summary>
    public static IReadOnlySet<string> Grants(ControlSubject subject, IEnumerable<ControlRow> active)
    {
        var decision = AgentControlRules.Decide(ControlPoint.Dispatch, subject, active);
        return Ceiling(subject).Where(capability => !EffectRules.ControlsDeny(decision, capability)).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>The capabilities that <paramref name="subject"/>'s agent and the agent of every run above it declared.</summary>
    private static HashSet<string> Ceiling(ControlSubject subject)
        => subject.Chain.Aggregate(subject.Capabilities.ToHashSet(StringComparer.Ordinal), (ceiling, above) =>
        {
            ceiling.IntersectWith(above.Capabilities);
            return ceiling;
        });
}

/// <summary>How a child run ended, as the signal that tells the run above it carries it.</summary>
/// <param name="Outcome">Completed, failed, or cancelled.</param>
/// <param name="Reason">Why it failed or was cancelled; empty when it completed.</param>
/// <param name="State">
/// The address of a copy of the child's final state in the run above it, when it completed. The copy lives as
/// long as that run, so the run reads it after the child is gone.
/// </param>
/// <param name="Definition">The child's agent, whose serializer reads the state; null when the child is gone.</param>
/// <param name="StateType">The full name of the type the child keeps its state as; null when the child is gone.</param>
internal sealed record ChildReport(ChildEndKind Outcome, string Reason, StateAddress? State, string? Definition, string? StateType);

/// <summary>What reporting a child run's end did.</summary>
internal enum ChildReportResult
{
    /// <summary>The run above it has the report, or has ended and takes none.</summary>
    Delivered,

    /// <summary>The child has not ended.</summary>
    NotEnded,

    /// <summary>The run above it holds the most signals it may, so the report waits for a later try.</summary>
    InboxFull,

    /// <summary>No agent run has the id, so it was purged, or it has no run above it.</summary>
    Gone,
}

/// <summary>
/// Tells the run above a child run how the child ended, through the signal its waiting slot waits on. The
/// report reads only the child's committed slots, and a completed child's final state is copied into the run
/// above under that run's key, so every reporter posts the same report, and the post's dedupe key is the child,
/// so the run above takes it once. The run above reads the report and the copy, never the child.
/// </summary>
internal static class ChildReports
{
    /// <summary>The prefix of the wait key and the dedupe key of a child's end.</summary>
    public const string KeyPrefix = "child:";

    /// <summary>The wait key, and the dedupe key, of the end of child run <paramref name="child"/>.</summary>
    public static string WaitKey(Guid child) => KeyPrefix + child.ToString("D");

    /// <summary>The child run whose end <paramref name="waitKey"/> waits on, or null when it waits on a signal or an approval.</summary>
    public static Guid? ChildOf(string waitKey)
        => waitKey.StartsWith(KeyPrefix, StringComparison.Ordinal) && Guid.TryParse(waitKey.AsSpan(KeyPrefix.Length), out var child) ? child : null;

    /// <summary>
    /// The id of the child run that start slot <paramref name="startSlot"/> starts, and that each slot resuming its
    /// work after a hold finds started: pass the <see cref="SlotLineage.Original"/> of the slot that starts it.
    /// </summary>
    public static Guid ChildRunId(Guid startSlot) => LineageIds.Derive(startSlot, "child");

    /// <summary>The child run that a slot doing <paramref name="work"/>, with <paramref name="lineage"/>, starts or waits on, or null.</summary>
    public static Guid? StartedOrAwaited(SlotWork work, SlotLineage lineage) => work switch
    {
        SlotWork.StartChild => ChildRunId(lineage.Original),
        SlotWork.Wait wait => ChildOf(wait.WaitKey),
        _ => null,
    };

    /// <summary>The report of a child run that is gone before any report of its end reached the run above it.</summary>
    public static readonly ChildReport Purged = new(ChildEndKind.Failed, "The child run was purged.", null, null, null);

    /// <summary>
    /// How a child run whose committed slots read <paramref name="status"/> ended, or null while it has not, with
    /// no state: <see cref="PostAsync"/> adds the address of the copy.
    /// </summary>
    public static ChildReport? Of(RunProjection status, RegisteredAgent agent)
    {
        var (kind, reason) = status.Status switch
        {
            AgentRunStatus.Completed => (ChildEndKind.Completed, ""),
            AgentRunStatus.Failed => (ChildEndKind.Failed, status.FailureReason ?? "The child run failed."),
            AgentRunStatus.Cancelled => (ChildEndKind.Cancelled, "The child run was cancelled."),
            AgentRunStatus.Drained => (ChildEndKind.Cancelled, "The child run was drained."),
            _ => ((ChildEndKind?)null, ""),
        };
        return kind is { } ended ? new ChildReport(ended, reason, null, agent.Definition.Name, agent.StateType.FullName) : null;
    }

    /// <summary>
    /// Reports how child run <paramref name="child"/> ended to the run above it, when it has ended. A completed
    /// child's final state is first copied into the run above.
    /// </summary>
    public static async ValueTask<ChildReportResult> PostAsync(
        IJobStore store, AgentCatalog catalog, Guid child, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (await RunSegments.ReadAsync(store, child, cancellationToken).ConfigureAwait(false) is not { Seed.Chain.Count: > 0 } run)
        {
            return ChildReportResult.Gone;
        }
        var seed = run.Seed;
        var agent = catalog.Find(seed.Definition);
        var status = AgentRuns.Project(seed, agent.Definition.StartNode, run.RootId, run.Slots, clock.GetUtcNow(), []);
        if (Of(status, agent) is not { } report)
        {
            return ChildReportResult.NotEnded;
        }
        var parent = seed.Chain[^1].RunId;
        if (report.Outcome == ChildEndKind.Completed)
        {
            var blobs = (IStateBlobStore)store;
            var state = await AgentSlotRunner.ReadStateAsync(blobs, seed, run.Current, status.State, cancellationToken).ConfigureAwait(false);
            var segment = await RunSegments.CurrentAsync(store, parent, cancellationToken).ConfigureAwait(false);
            if (await store.GetWorkflowAsync(segment, cancellationToken).ConfigureAwait(false) is not { } above
                || AgentRuns.Root(above) is not (_, var parentSeed))
            {
                return ChildReportResult.Delivered;
            }
            var copy = StateAddress.Of(parentSeed.RunKey, state.Span);
            if (await blobs.PutStateBlobAsync(segment, copy.Bytes, state, cancellationToken: cancellationToken).ConfigureAwait(false)
                is StateBlobPutResult.WorkflowNotFound)
            {
                return ChildReportResult.Delivered;
            }
            report = report with { State = copy };
        }
        return await DeliverAsync(store, parent, child, report, clock, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Posts <paramref name="report"/> of child run <paramref name="child"/> to the segment run <paramref name="parent"/> goes on in.</summary>
    public static async ValueTask<ChildReportResult> DeliverAsync(
        IJobStore store, Guid parent, Guid child, ChildReport report, TimeProvider clock, CancellationToken cancellationToken)
    {
        var segment = await RunSegments.CurrentAsync(store, parent, cancellationToken).ConfigureAwait(false);
        var now = clock.GetUtcNow();
        var posted = await ((ISignalInboxStore)store).PostSignalAsync(
            new SignalPost
            {
                RunId = parent,
                WorkflowId = segment,
                SignalId = LineageIds.Derive(child, "end"),
                WaitKey = WaitKey(child),
                DedupeKey = WaitKey(child),
                Payload = JsonSerializer.SerializeToUtf8Bytes(report, AgentJson.Default.ChildReport),
            },
            now, cancellationToken: cancellationToken).ConfigureAwait(false);
        return posted switch
        {
            SignalPostResult.InboxFull => ChildReportResult.InboxFull,
            SignalPostResult.Posted or SignalPostResult.AlreadyPresent or SignalPostResult.Conflict or SignalPostResult.RunEnded => ChildReportResult.Delivered,
            _ => throw new InvalidOperationException($"Reporting the end of child run {child} to run {parent} returned {posted}."),
        };
    }

    /// <summary>
    /// How child run <paramref name="child"/> ended, from the report the waiting slot of run <paramref name="seed"/>
    /// took, with the copy of the child's final state read from that run and checked against its run key.
    /// </summary>
    public static async ValueTask<ChildEnd> ReadAsync(
        IStateBlobStore blobs, AgentCatalog catalog, AgentSeed seed, Guid workflowId, Guid child, ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken)
    {
        var report = JsonSerializer.Deserialize(payload.Span, AgentJson.Default.ChildReport)!;
        var state = report.State is { } address
            ? await AgentSlotRunner.ReadStateAsync(blobs, seed, workflowId, address, cancellationToken).ConfigureAwait(false)
            : ReadOnlyMemory<byte>.Empty;
        var json = report.Definition is { } definition ? catalog.Find(definition).Json : null;
        return new ChildEnd(child, report.Outcome, report.Reason, state, json, report.StateType);
    }
}

/// <summary>
/// The payload of an <c>agent-child-watch</c> job: one check of child run <paramref name="Child"/>, which run
/// <paramref name="Parent"/> waits on. A child whose node completes, fails, or ends at a control reports its own
/// end, and a cancel sweep reports the end of each run it cancels. The watch reports every other end: a slot that
/// kept failing until its attempts ran out, a slot an operator cancelled, a report the parent's full inbox turned
/// away, and a child purged before any report, which reaches the parent as failed. Until the parent has the
/// report or has ended, each check enqueues the next, 30 seconds after the first and doubling to at most 5
/// minutes. A probe is one extra check soon after a child slot's attempt failed or found its run ended; it
/// enqueues no next check.
/// </summary>
/// <param name="Child">The child run.</param>
/// <param name="Parent">The run that waits on it.</param>
/// <param name="Check">How many checks came before this one.</param>
/// <param name="Probe">True for a probe.</param>
internal sealed record AgentChildWatch(Guid Child, Guid Parent, int Check, bool Probe = false)
{
    public const string WireName = "agent-child-watch";

    /// <summary>Why an operator never cancels or moves a child watch, as the cancel refusal shows it.</summary>
    public const string OperatorRefusal =
        "An agent child watch is never cancelled or moved on its own: it wakes a parent run when its child run ends. " +
        "To end either run, apply a Cancel control with AgentOperator.ApplyControlAsync, which asks the Cancel gate " +
        "and records the change in the governance audit trail.";

    private static readonly TimeSpan FirstInterval = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan MaxInterval = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan ProbeDelay = TimeSpan.FromSeconds(5);

    /// <summary>The first check of <paramref name="child"/>, with an id derived from the child, so a retry of its start enqueues it once.</summary>
    public static NewJob First(Guid child, Guid parent, string queue, DateTimeOffset now)
        => new(LineageIds.Derive(child, "watch"), WireName, Payload(new AgentChildWatch(child, parent, 0)), queue, now + Interval(0));

    /// <summary>
    /// The probe of <paramref name="child"/> after attempt <paramref name="attempt"/> of its slot <paramref name="slot"/>,
    /// with an id derived from both, due a few seconds after <paramref name="now"/>, when the attempt's outcome is committed.
    /// </summary>
    public static NewJob ProbeAfter(Guid child, Guid parent, Guid slot, int attempt, string queue, DateTimeOffset now)
        => new(LineageIds.Derive(slot, $"watch:{attempt}"), WireName, Payload(new AgentChildWatch(child, parent, 0, Probe: true)), queue, now + ProbeDelay);

    /// <summary>How long after the check before it check <paramref name="check"/> runs: 30 seconds, doubling each check, at most 5 minutes.</summary>
    public static TimeSpan Interval(int check) => check >= 4 ? MaxInterval : FirstInterval * (1 << check);

    public static byte[] Payload(AgentChildWatch watch) => JsonSerializer.SerializeToUtf8Bytes(watch, AgentJson.Default.AgentChildWatch);

    public async Task RunAsync(JobContext context, AgentCatalog catalog, CancellationToken cancellationToken)
    {
        var store = context.Store ?? throw new InvalidOperationException("A child watch runs only on a handler-execution context.");
        var clock = context.Clock ?? TimeProvider.System;
        var result = await ChildReports.PostAsync(store, catalog, Child, clock, cancellationToken).ConfigureAwait(false);
        if (result == ChildReportResult.Gone)
        {
            result = await ChildReports.DeliverAsync(store, Parent, Child, ChildReports.Purged, clock, cancellationToken).ConfigureAwait(false);
        }
        if (result == ChildReportResult.Delivered || Probe
            || await store.GetWorkflowAsync(await RunSegments.CurrentAsync(store, Parent, cancellationToken).ConfigureAwait(false), cancellationToken)
                .ConfigureAwait(false) is not { Status: WorkflowStatus.Running })
        {
            return;
        }
        var now = clock.GetUtcNow();
        var next = this with { Check = Check + 1 };
        await store.EnqueueAsync(
            new NewJob(LineageIds.Derive(context.JobId, LineageIds.Next), WireName, Payload(next), catalog.Queue, now + Interval(next.Check)), now,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }
}
