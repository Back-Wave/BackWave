using System.Text.Json;
using BackWave.Jobs;
using BackWave.Storage;

namespace BackWave.Pro.Agents;

/// <summary>How a child run ended, as the node after it reads it: the kind, why, and the final state's bytes and serializer.</summary>
internal sealed record ChildEnd(Guid RunId, ChildEndKind Kind, string Reason, ReadOnlyMemory<byte> State, JsonSerializerOptions? Json);

/// <summary>How a child run ended.</summary>
internal enum ChildEndKind
{
    Completed,
    Failed,
    Cancelled,
}

/// <summary>
/// One run above a child run, as the child's seed records it at its start: the run, its agent, the deployment
/// it started in, the capabilities its agent declared, and its control epoch at start.
/// </summary>
internal sealed record Delegator(Guid RunId, string Definition, string Deployment, IReadOnlyList<string> Capabilities, long StartEpoch)
{
    public static Delegator Of(AgentSeed seed) => new(seed.RunId, seed.Definition, seed.Deployment, seed.Capabilities, seed.StartEpoch);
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
        return Ceiling(subject).Where(capability => EffectRules.ControlDenials(decision, [capability]).Count == 0).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>The capabilities that <paramref name="subject"/>'s agent and the agent of every run above it declared.</summary>
    public static IReadOnlySet<string> Ceiling(ControlSubject subject)
        => subject.Chain.Aggregate(subject.Capabilities.ToHashSet(StringComparer.Ordinal), (ceiling, above) =>
        {
            ceiling.IntersectWith(above.Capabilities);
            return ceiling;
        });
}

/// <summary>How a child run ended, as the signal that tells the run above it carries it.</summary>
/// <param name="Outcome">Completed, failed, or cancelled.</param>
/// <param name="Reason">Why it failed or was cancelled; empty when it completed.</param>
/// <param name="State">The address of the child's final state in its own run, when it completed.</param>
internal sealed record ChildReport(ChildEndKind Outcome, string Reason, StateAddress? State);

/// <summary>What reporting a child run's end did.</summary>
internal enum ChildReportResult
{
    /// <summary>The run above it has the report, or has ended and takes none.</summary>
    Delivered,

    /// <summary>The child has not ended.</summary>
    NotEnded,

    /// <summary>The run above it holds the most signals it may, so the report waits for a later try.</summary>
    InboxFull,

    /// <summary>No agent run has the id, or it has no run above it.</summary>
    NoParent,
}

/// <summary>
/// Tells the run above a child run how the child ended, through the signal its waiting slot waits on. The
/// report reads only the child's committed slots, so every reporter posts the same report, and the post's
/// dedupe key is the child, so the run above takes it once.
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

    /// <summary>The id of the child run that slot <paramref name="startSlot"/> starts.</summary>
    public static Guid ChildRunId(Guid startSlot) => LineageIds.Derive(startSlot, "child");

    /// <summary>How a child run whose committed slots read <paramref name="status"/> ended, or null while it has not.</summary>
    public static ChildReport? Of(RunProjection status) => status.Status switch
    {
        AgentRunStatus.Completed => new ChildReport(ChildEndKind.Completed, "", status.State),
        AgentRunStatus.Failed => new ChildReport(ChildEndKind.Failed, status.FailureReason ?? "The child run failed.", null),
        AgentRunStatus.Cancelled => new ChildReport(ChildEndKind.Cancelled, "The child run was cancelled.", null),
        AgentRunStatus.Drained => new ChildReport(ChildEndKind.Cancelled, "The child run was drained.", null),
        _ => null,
    };

    /// <summary>Reports how child run <paramref name="child"/> ended to the run above it, when it has ended.</summary>
    public static async ValueTask<ChildReportResult> PostAsync(
        IJobStore store, AgentCatalog catalog, Guid child, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (await store.GetWorkflowAsync(child, cancellationToken).ConfigureAwait(false) is not { } graph
            || AgentRuns.Root(graph) is not (var root, var seed)
            || seed.Chain.Count == 0)
        {
            return ChildReportResult.NoParent;
        }
        var slots = await AgentClient.SlotsAsync(store, graph, cancellationToken).ConfigureAwait(false);
        var startNode = catalog.Find(seed.Definition).Definition.StartNode;
        if (Of(AgentRuns.Project(seed, startNode, root.JobId, slots, clock.GetUtcNow(), [])) is not { } report)
        {
            return ChildReportResult.NotEnded;
        }
        var parent = seed.Chain[^1].RunId;
        var now = clock.GetUtcNow();
        var posted = await ((ISignalInboxStore)store).PostSignalAsync(
            new SignalPost
            {
                RunId = parent,
                WorkflowId = parent,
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
    /// How child run <paramref name="child"/> ended, from the report the waiting slot took, with the child's final
    /// state read from the child's own run and checked against its run key.
    /// </summary>
    public static async ValueTask<ChildEnd> ReadAsync(
        IJobStore store, AgentCatalog catalog, Guid child, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        var report = JsonSerializer.Deserialize(payload.Span, AgentJson.Default.ChildReport)!;
        if (report.State is not { } address)
        {
            return new ChildEnd(child, report.Outcome, report.Reason, ReadOnlyMemory<byte>.Empty, null);
        }
        var graph = await store.GetWorkflowAsync(child, cancellationToken).ConfigureAwait(false);
        var (_, seed) = (graph is null ? null : AgentRuns.Root(graph))
            ?? throw new InvalidOperationException($"Child run {child} no longer exists, so its final state cannot be read.");
        var state = await AgentSlotRunner.ReadStateAsync((IStateBlobStore)store, seed, child, address, cancellationToken).ConfigureAwait(false);
        return new ChildEnd(child, report.Outcome, report.Reason, state, catalog.Find(seed.Definition).Json);
    }
}

/// <summary>
/// The payload of an <c>agent-child-watch</c> job: one check of a child run that a run above it waits on. A
/// child whose node completes, fails, or ends at a control reports its own end, and a cancel sweep reports
/// the end of each run it cancels. The watch reports every other end: a slot that kept failing until its
/// attempts ran out, a slot an operator cancelled, and a report the parent's full inbox turned away. Until the
/// child has ended and the run above it has the report, each check enqueues the next, at a growing interval.
/// </summary>
/// <param name="Child">The child run.</param>
/// <param name="Check">How many checks came before this one.</param>
internal sealed record AgentChildWatch(Guid Child, int Check)
{
    public const string WireName = "agent-child-watch";

    private static readonly TimeSpan FirstInterval = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan MaxInterval = TimeSpan.FromHours(1);

    /// <summary>The first check of <paramref name="child"/>, with an id derived from the child, so a retry of its start enqueues it once.</summary>
    public static NewJob First(Guid child, string queue, DateTimeOffset now)
        => new(LineageIds.Derive(child, "watch"), WireName, Payload(new AgentChildWatch(child, 0)), queue, now + Interval(0));

    /// <summary>How long after the check before it check <paramref name="check"/> runs: 30 seconds, doubling each check, at most an hour.</summary>
    public static TimeSpan Interval(int check) => check >= 7 ? MaxInterval : FirstInterval * (1 << check);

    public static byte[] Payload(AgentChildWatch watch) => JsonSerializer.SerializeToUtf8Bytes(watch, AgentJson.Default.AgentChildWatch);

    public async Task RunAsync(JobContext context, AgentCatalog catalog, CancellationToken cancellationToken)
    {
        var store = context.Store ?? throw new InvalidOperationException("A child watch runs only on a handler-execution context.");
        var clock = context.Clock ?? TimeProvider.System;
        if (await ChildReports.PostAsync(store, catalog, Child, clock, cancellationToken).ConfigureAwait(false)
            is ChildReportResult.Delivered or ChildReportResult.NoParent)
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
