using BackWave.Storage;

namespace BackWave.Pro.Agents;

/// <summary>
/// What a control applies to: one fixed level (an execution, a run, a deployment, a definition, a
/// capability, or everything) or one app-defined scope attribute pair. A level and an attribute never
/// match each other, even with the same key.
/// </summary>
public sealed record AgentControlScope
{
    private AgentControlScope(ControlScopeKind kind, string key, string value)
    {
        Kind = kind;
        Key = key;
        Value = value;
    }

    /// <summary>Whether this is a fixed level or an attribute pair.</summary>
    public ControlScopeKind Kind { get; }

    /// <summary>The level name, or the attribute key.</summary>
    public string Key { get; }

    /// <summary>The value the level or attribute must have to match.</summary>
    public string Value { get; }

    /// <summary>
    /// One node execution: the slot that runs it, and every slot that stands for it, such as its rerun and the
    /// slots that go on from its output, in a later segment too when the run rolled over after it. The scope stops
    /// at a segment's root once the purge deleted the segment before it, so it no longer reaches past that root
    /// from an execution of the purged segment. Every verb but a drain also reaches each child run that one of those
    /// slots started or waits on, and every run below it. Once the execution ended, a drain, a disable, or a quarantine also reaches the slots that go
    /// on past a delay, a signal wait, or a child wait after it; a cancel or a revoke does not, so the run goes on past
    /// that wait. An execution inside a wait, such as the one <see cref="AgentWait.ExecutionId"/> names, reaches each
    /// later slot of that wait too, so every verb reaches the wait until it ends. A cancel of a fan-out's join also
    /// cancels each branch of that fan-out that has not ended. A drain of a slot of a fan-out branch also reaches the
    /// join that branch feeds: once every branch has ended, the join's node start ends the run. An id that
    /// <see cref="AgentRun.Pending"/> lists may have no job yet, such as a fan-out's branch or join: set
    /// <see cref="AgentControlRequest.RunId"/> to the run when you apply a control to such an id.
    /// </summary>
    /// <param name="executionId">The execution's id, as <see cref="AgentNodeExecution.ExecutionId"/> reports it.</param>
    /// <returns>The scope.</returns>
    public static AgentControlScope Execution(Guid executionId) => Level(ControlLevels.Execution, executionId.ToString("D"));

    /// <summary>One run.</summary>
    /// <param name="runId">The run's id.</param>
    /// <returns>The scope.</returns>
    public static AgentControlScope Run(Guid runId) => Level(ControlLevels.Run, runId.ToString("D"));

    /// <summary>Every run started in one deployment.</summary>
    /// <param name="deployment">The deployment id, as <c>AgentsBuilder.DeploymentId</c> sets it.</param>
    /// <returns>The scope.</returns>
    /// <exception cref="ArgumentException">The value is not 1 to 128 visible ASCII characters.</exception>
    public static AgentControlScope Deployment(string deployment) => Level(ControlLevels.Deployment, RequireValue(deployment));

    /// <summary>Every run of one agent definition.</summary>
    /// <param name="definition">The agent's name.</param>
    /// <returns>The scope.</returns>
    /// <exception cref="ArgumentException">The value is not 1 to 128 visible ASCII characters.</exception>
    public static AgentControlScope Definition(string definition) => Level(ControlLevels.Definition, RequireValue(definition));

    /// <summary>One capability, wherever it is used.</summary>
    /// <param name="capability">The capability's name.</param>
    /// <returns>The scope.</returns>
    /// <exception cref="ArgumentException">The value is not 1 to 128 visible ASCII characters.</exception>
    public static AgentControlScope Capability(string capability) => Level(ControlLevels.Capability, RequireValue(capability));

    /// <summary>Every agent run.</summary>
    public static AgentControlScope Global { get; } = Level(ControlLevels.Global, "*");

    /// <summary>Every run that started with the scope attribute <paramref name="key"/> = <paramref name="value"/>.</summary>
    /// <param name="key">The attribute key.</param>
    /// <param name="value">The attribute value.</param>
    /// <returns>The scope.</returns>
    /// <exception cref="ArgumentException">The pair breaks the <see cref="ScopeAttributes"/> rules.</exception>
    public static AgentControlScope Attribute(string key, string value)
    {
        var pair = ScopeAttributes.Empty.With(key, value);
        return new(ControlScopeKind.Attribute, key, pair[key]);
    }

    /// <inheritdoc/>
    public override string ToString() => Kind == ControlScopeKind.Level ? $"{Key} {Value}" : $"{Key}={Value}";

    internal static AgentControlScope Of(ControlRow row) => new(row.ScopeKind, row.ScopeKey, row.ScopeValue);

    internal static AgentControlScope Of(NewControl control) => new(control.ScopeKind, control.ScopeKey, control.ScopeValue);

    /// <summary>The run index row that finds every run in this scope, or null for an execution.</summary>
    internal RunAttribute? IndexRow => (Kind, Key) switch
    {
        (ControlScopeKind.Attribute, _) => new RunAttribute(Key, Value),
        (_, ControlLevels.Execution) => null,
        (_, ControlLevels.Run) => new RunAttribute(ReservedKeys.Run, Value),
        (_, ControlLevels.Deployment) => new RunAttribute(ReservedKeys.Deployment, Value),
        (_, ControlLevels.Definition) => new RunAttribute(ReservedKeys.Definition, Value),
        (_, ControlLevels.Capability) => new RunAttribute(ReservedKeys.Capability, Value),
        _ => new RunAttribute(ReservedKeys.All, Value),
    };

    private static AgentControlScope Level(string level, string value) => new(ControlScopeKind.Level, level, value);

    private static string RequireValue(string value) => ScopeAttributes.IsValue(value)
        ? value
        : throw new ArgumentException(
            $"A control scope value must be 1 to {ScopeAttributes.MaxValueLength} visible ASCII characters, with no space; got '{value}'.", nameof(value));
}

/// <summary>A control an operator asks to apply.</summary>
public sealed record AgentControlRequest
{
    /// <summary>The control's id. A new one by default; applying the same request again changes nothing.</summary>
    public Guid ControlId { get; init; } = Guid.NewGuid();

    /// <summary>The verb.</summary>
    public required ControlVerb Verb { get; init; }

    /// <summary>What it applies to.</summary>
    public required AgentControlScope Scope { get; init; }

    /// <summary>
    /// For a revoke, the capability it takes away; null takes away every capability. Must be null for other
    /// verbs, and for any verb at <see cref="AgentControlScope.Capability"/>, which names the capability itself.
    /// </summary>
    public string? Capability { get; init; }

    /// <summary>
    /// For a control at <see cref="AgentControlScope.Execution"/>, the run the execution belongs to, or null.
    /// Required when the execution has no job yet, such as a fan-out's branch or join that
    /// <see cref="AgentRun.Pending"/> lists. That run must exist. The control then reaches the slot that the run
    /// creates later with the execution's id, a quarantine holds the run's governance records, and the control is
    /// kept until the run is purged. A control acts only on the slots of the run it names, so one that names a run
    /// other than the run that lists the execution acts on nothing. When the execution's job exists, null takes the
    /// run from the job, and a value must be that run. Must be null at every other scope. A gate that limits an
    /// operator to some runs must authorize this run when it is set, since an execution with no job has no other
    /// run to check.
    /// </summary>
    public Guid? RunId { get; init; }

    /// <summary>Who applies it.</summary>
    public required string Actor { get; init; }

    /// <summary>Why.</summary>
    public required string Reason { get; init; }
}

/// <summary>A control as stored.</summary>
/// <param name="ControlId">The control's id.</param>
/// <param name="Verb">The verb.</param>
/// <param name="Scope">What it applies to.</param>
/// <param name="Capability">For a revoke, the capability it takes away, or null for every capability.</param>
/// <param name="Actor">Who applied it.</param>
/// <param name="Reason">Why.</param>
/// <param name="CreatedAt">When it was applied.</param>
/// <param name="Epoch">
/// The control epoch its apply moved to. When the hourly cleanup of controls whose run is gone deletes a new control
/// during <see cref="AgentOperator.ApplyControlAsync(AgentControlRequest, CancellationToken)"/>, the control that call
/// returns carries the epoch read after the apply instead, which is later when another control was applied in between.
/// </param>
/// <param name="LiftedAt">When it was lifted, or null while it is active.</param>
/// <param name="LiftedBy">Who lifted it, or null while it is active.</param>
public sealed record AgentControl(
    Guid ControlId, ControlVerb Verb, AgentControlScope Scope, string? Capability, string Actor, string Reason,
    DateTimeOffset CreatedAt, long Epoch, DateTimeOffset? LiftedAt, string? LiftedBy)
{
    internal static AgentControl Of(ControlRow row) => new(
        row.ControlId, row.Verb, AgentControlScope.Of(row), row.Capability, row.Actor, row.Reason, row.CreatedAt, row.Epoch,
        row.LiftedAt, row.LiftedBy);

    internal static AgentControl Of(NewControl control, DateTimeOffset createdAt, long epoch) => new(
        control.ControlId, control.Verb, AgentControlScope.Of(control), control.Capability, control.Actor, control.Reason, createdAt, epoch, null, null);
}

/// <summary>What the controls make a run do at one point, from the least to the most restrictive.</summary>
public enum AgentControlMode
{
    /// <summary>Go on.</summary>
    Proceed,

    /// <summary>Refuse the start, or end the run as drained.</summary>
    Drain,

    /// <summary>Refuse the start, or pause the run until the disable is lifted.</summary>
    Disable,

    /// <summary>Refuse the start, or freeze the run until the quarantine is released.</summary>
    Quarantine,

    /// <summary>Refuse the start, or end the run as cancelled.</summary>
    Cancel,
}

/// <summary>What the active controls decide for a run at one point.</summary>
/// <param name="Mode">The most restrictive mode of every matching control.</param>
/// <param name="Revoked">The capabilities the run may not use, sorted. <c>*</c> stands for every capability.</param>
/// <param name="Reasons">
/// One line per control that set the mode or took a capability away, sorted. Each line ends with the control's id
/// in brackets; read the id from <see cref="Matches"/> instead of the line.
/// </param>
public sealed record AgentControlDecision(AgentControlMode Mode, IReadOnlyList<string> Revoked, IReadOnlyList<string> Reasons)
{
    internal static readonly AgentControlDecision Proceed = new(AgentControlMode.Proceed, [], []);

    /// <summary>
    /// One match per line of <see cref="Reasons"/>, in the same order: the control that line names and what it does
    /// to the run. Pick the control that holds a run as the match whose <see cref="AgentControlMatch.Mode"/> equals
    /// <see cref="Mode"/>. Empty when no control applies.
    /// </summary>
    public IReadOnlyList<AgentControlMatch> Matches { get; init; } = [];
}

/// <summary>One active control that applies to a run, and what it alone makes the run do, as <see cref="AgentControlDecision.Matches"/> lists it.</summary>
/// <param name="ControlId">The control's id: pass it to <see cref="AgentOperator.EndControlAsync"/> to end it.</param>
/// <param name="Verb">The control's verb.</param>
/// <param name="Scope">What the control applies to.</param>
/// <param name="Mode">
/// What this control alone makes the run do at this point, also when it applies to a run above a child run:
/// <see cref="AgentControlMode.Proceed"/> for a control that only takes a capability away.
/// </param>
/// <param name="Revokes">
/// The capability this control takes from the run, <c>*</c> for every capability, or null when it takes none. For a
/// disable or a quarantine at capability scope it is the scope's capability.
/// </param>
/// <param name="Actor">Who applied the control.</param>
/// <param name="Reason">Why it was applied.</param>
public sealed record AgentControlMatch(
    Guid ControlId, ControlVerb Verb, AgentControlScope Scope, AgentControlMode Mode, string? Revokes, string Actor, string Reason);

/// <summary>Where a control decision is made.</summary>
internal enum ControlPoint
{
    RunStart,
    ChildStart,
    SignalAccept,
    NodeStart,
    Dispatch,
}

/// <summary>The facts of a run that controls match on.</summary>
/// <param name="RunId">The run.</param>
/// <param name="Execution">The slot deciding, or null before the run has one.</param>
/// <param name="Executions">The node executions the deciding slot stands for (<see cref="SlotLineage.Executions"/>); empty before the run has a slot.</param>
/// <param name="AfterAWait">The executions the deciding slot continues past a delay, a signal wait, or a child wait (<see cref="SlotLineage.AfterAWait"/>).</param>
/// <param name="Deployment">The deployment the run started in.</param>
/// <param name="Definition">The agent definition.</param>
/// <param name="Attributes">The run's scope attributes.</param>
/// <param name="Capabilities">The capabilities the run is indexed under.</param>
/// <param name="StartEpoch">The control epoch at the run's start.</param>
internal sealed record ControlSubject(
    Guid RunId, Guid? Execution, IReadOnlySet<Guid> Executions, IReadOnlySet<Guid> AfterAWait, string Deployment, string Definition,
    IReadOnlyDictionary<string, string> Attributes, IReadOnlyCollection<string> Capabilities, long StartEpoch)
{
    /// <summary>For a child run, the runs above it, the first run first and its parent last; empty otherwise.</summary>
    public IReadOnlyList<Delegator> Chain { get; init; } = [];

    /// <summary>
    /// For a run above a child run, the run below it, whose start or wait this subject stands for: an execution row
    /// whose <see cref="ControlRow.ChildRunId"/> names it matches. Null otherwise.
    /// </summary>
    public Guid? Below { get; init; }

    /// <summary>
    /// For a slot of a fan-out branch, the executions that active execution cancels name and that stand for the join
    /// the branch feeds (<see cref="AgentControlRules.CancelsBranch"/>); empty otherwise. An execution cancel of one of
    /// them applies to the branch.
    /// </summary>
    public IReadOnlySet<Guid> Joins { get; init; } = new HashSet<Guid>();

    /// <summary>
    /// For a slot that does the work of a fan-out's join, the executions that active execution drains name and that run a
    /// branch that feeds the join (<see cref="AgentControlRules.DrainsAtJoin"/>); empty otherwise. An execution drain of
    /// one of them applies to the join.
    /// </summary>
    public IReadOnlySet<Guid> Branches { get; init; } = new HashSet<Guid>();
}

/// <summary>The level names a <see cref="ControlScopeKind.Level"/> control row stores.</summary>
internal static class ControlLevels
{
    public const string Execution = "execution";

    public const string Run = "run";

    public const string Deployment = "deployment";

    public const string Definition = "definition";

    public const string Capability = "capability";

    public const string Global = "global";
}

/// <summary>The control decision, as a pure function of the point, the run, the action, and the active rows.</summary>
internal static class AgentControlRules
{
    /// <summary>The capability name that stands for every capability in a revoked set.</summary>
    public const string Every = "*";

    /// <summary>
    /// What <paramref name="active"/> decide for <paramref name="subject"/> at <paramref name="point"/>. The
    /// mode is the most restrictive of every row that applies there: Cancel, then Quarantine, Disable, Drain,
    /// and Proceed. A row other than a drain that applies to a run above a child run applies to the child too,
    /// and an execution row applies to it when it names a slot that the start slot of the child below that run
    /// stands for, or a slot that starts or waits on that child (<see cref="ControlRow.ChildRunId"/>). An execution
    /// cancel of a slot that stands for a fan-out's join applies to the branches of that fan-out too
    /// (<see cref="ControlSubject.Joins"/>), so a run that reads cancelled runs no branch. A drain
    /// refuses a start but never a child start, and ends a running run only at the run or execution level. An execution control applies to every slot that stands for the execution it names
    /// (<see cref="SlotLineage.Executions"/>), except that an execution drain lets the slot it names run. An execution
    /// drain of a slot of a fan-out branch applies to the join that branch feeds too (<see cref="ControlSubject.Branches"/>),
    /// so the run ends at the join. A drain,
    /// a disable, or a quarantine applies past a delay, a signal wait, or a child wait too (<see cref="SlotLineage.AfterAWait"/>);
    /// a cancel or a revoke does not, so an execution cancel or revoke of a node that ended leaves the run going on
    /// once it waited after that node. A capability is revoked by a revoke, by a disable or quarantine of the
    /// capability, and by a drain of the capability for runs that started after it, and an effect checks the capability it
    /// needs against that set. A revoke never changes the mode. The order and repeats of the rows change nothing.
    /// </summary>
    /// <param name="point">Where the decision is made.</param>
    /// <param name="subject">The run.</param>
    /// <param name="active">The active control rows.</param>
    /// <returns>The mode, the revoked capabilities, and the reasons.</returns>
    public static AgentControlDecision Decide(ControlPoint point, ControlSubject subject, IEnumerable<ControlRow> active)
    {
        var mode = AgentControlMode.Proceed;
        var revoked = new SortedSet<string>(StringComparer.Ordinal);
        var matches = new SortedDictionary<string, AgentControlMatch>(StringComparer.Ordinal);
        foreach (var row in active)
        {
            var (rowMode, rowRevokes) = Effect(point, subject, row);
            if (row.Verb != ControlVerb.Drain)
            {
                foreach (var (above, below) in subject.Chain.Zip([.. subject.Chain.Skip(1).Select(a => a.RunId), subject.RunId]))
                {
                    var (aboveMode, aboveRevokes) = Effect(point, Above(subject, above, below), row);
                    rowMode = aboveMode > rowMode ? aboveMode : rowMode;
                    rowRevokes ??= aboveRevokes;
                }
            }
            if (rowMode == AgentControlMode.Proceed && rowRevokes is null)
            {
                continue;
            }
            mode = rowMode > mode ? rowMode : mode;
            if (rowRevokes is not null)
            {
                revoked.Add(rowRevokes);
            }
            var scope = AgentControlScope.Of(row);
            matches[$"{row.Verb} {scope}{(rowRevokes is null ? "" : $" ({rowRevokes})")} by {row.Actor}: {row.Reason} [{row.ControlId:D}]"]
                = new AgentControlMatch(row.ControlId, row.Verb, scope, rowMode, rowRevokes, row.Actor, row.Reason);
        }
        return mode == AgentControlMode.Proceed && revoked.Count == 0
            ? AgentControlDecision.Proceed
            : new AgentControlDecision(mode, [.. revoked], [.. matches.Keys]) { Matches = [.. matches.Values] };
    }

    /// <summary>
    /// The run <paramref name="above"/> as a subject at the slots that start or wait on run <paramref name="below"/>,
    /// the run below it. It shares the child's attributes, which hold every pair of its own with the same value, so an
    /// attribute row matches it only when it matches the child too.
    /// </summary>
    private static ControlSubject Above(ControlSubject child, Delegator above, Guid below)
        => new(
            above.RunId, null, new HashSet<Guid>(above.Executions), new HashSet<Guid>(above.AfterAWait), above.Deployment, above.Definition,
            child.Attributes, above.Capabilities, above.StartEpoch)
        {
            Below = below,
        };

    /// <summary>The mode one row sets for the subject at the point, and the capability it revokes, if any.</summary>
    private static (AgentControlMode Mode, string? Revokes) Effect(ControlPoint point, ControlSubject subject, ControlRow row)
    {
        if (row is { ScopeKind: ControlScopeKind.Level, ScopeKey: ControlLevels.Capability })
        {
            return row.Verb switch
            {
                ControlVerb.Cancel => (subject.Capabilities.Contains(row.ScopeValue) ? AgentControlMode.Cancel : AgentControlMode.Proceed, null),
                ControlVerb.Drain => (AgentControlMode.Proceed, subject.StartEpoch >= row.Epoch ? row.ScopeValue : null),
                _ => (AgentControlMode.Proceed, row.ScopeValue),
            };
        }
        if (!Matches(subject, row) || (row.Verb == ControlVerb.Drain && IsExecutionOf(subject.Execution, row)))
        {
            return (AgentControlMode.Proceed, null);
        }
        return row.Verb switch
        {
            ControlVerb.Cancel => (AgentControlMode.Cancel, null),
            ControlVerb.Quarantine => (AgentControlMode.Quarantine, null),
            ControlVerb.Disable => (AgentControlMode.Disable, null),
            ControlVerb.Drain => (DrainApplies(point, row) ? AgentControlMode.Drain : AgentControlMode.Proceed, null),
            ControlVerb.Revoke => (AgentControlMode.Proceed, row.Capability ?? Every),
            _ => (AgentControlMode.Proceed, null),
        };
    }

    /// <summary>
    /// The hold the active controls put <paramref name="subject"/> under at <paramref name="point"/>: Paused
    /// when the mode is Disable and Quarantined when it is Quarantine, by the oldest active control that sets
    /// that mode. Null when the mode does not hold. A capability disable or quarantine never holds.
    /// </summary>
    public static (HoldReason Reason, Guid ControlId)? HoldOf(ControlPoint point, ControlSubject subject, IReadOnlyCollection<ControlRow> active)
    {
        var mode = Decide(point, subject, active).Mode;
        if (mode is not (AgentControlMode.Disable or AgentControlMode.Quarantine))
        {
            return null;
        }
        var holding = active.Where(row => Decide(point, subject, [row]).Mode == mode).MinBy(row => (row.Epoch, row.ControlId))!;
        return (mode == AgentControlMode.Quarantine ? HoldReason.Quarantined : HoldReason.Paused, holding.ControlId);
    }

    private static bool DrainApplies(ControlPoint point, ControlRow row) => point switch
    {
        ControlPoint.RunStart => true,
        ControlPoint.NodeStart => row is { ScopeKind: ControlScopeKind.Level, ScopeKey: ControlLevels.Run or ControlLevels.Execution },
        _ => false,
    };

    /// <summary>
    /// True when an execution cancel of the slot with lineage <paramref name="named"/> applies to the slot with lineage
    /// <paramref name="branch"/>: that slot runs a fan-out branch, and the named slot stands for the join it feeds.
    /// </summary>
    public static bool CancelsBranch(SlotLineage named, SlotLineage branch)
        => AgentRuns.JoinOf(branch) is { } join && named.Executions.Contains(join);

    /// <summary>
    /// True when an execution drain of the slot with lineage <paramref name="named"/> applies to the slot with lineage
    /// <paramref name="slot"/>: the named slot runs a fan-out branch, and the slot does the work of the join it feeds.
    /// </summary>
    public static bool DrainsAtJoin(SlotLineage named, SlotLineage slot)
        => AgentRuns.JoinOf(named) is { } join && AgentRuns.JoinWorkOf(slot) == join;

    /// <summary>
    /// True when an active drain names <paramref name="execution"/> of run <paramref name="runId"/>, so it runs and the
    /// run ends at the slot after it.
    /// </summary>
    public static bool DrainsAfter(Guid execution, Guid runId, IEnumerable<ControlRow> active)
        => active.Any(row => row.Verb == ControlVerb.Drain && ActsOnRun(row, runId) && IsExecutionOf(execution, row));

    /// <summary>
    /// False when execution row <paramref name="row"/> names a run other than <paramref name="runId"/>: an execution
    /// control acts only on the run it names, also on a slot that the run creates after the apply.
    /// </summary>
    public static bool ActsOnRun(ControlRow row, Guid runId) => row.RunId is not { } named || named == runId;

    /// <summary>
    /// True when <paramref name="row"/> names the deciding slot itself. A drain lets that execution finish,
    /// so it ends the run only at the slot that continues from it.
    /// </summary>
    private static bool IsExecutionOf(Guid? execution, ControlRow row)
        => row is { ScopeKind: ControlScopeKind.Level, ScopeKey: ControlLevels.Execution } && row.ScopeValue == execution?.ToString("D");

    private static bool Matches(ControlSubject subject, ControlRow row) => row.ScopeKind switch
    {
        ControlScopeKind.Attribute => subject.Attributes.TryGetValue(row.ScopeKey, out var value) && value == row.ScopeValue,
        _ => row.ScopeKey switch
        {
            ControlLevels.Execution => (row.ChildRunId is { } child && child == subject.Below)
                || (ActsOnRun(row, subject.RunId) && Guid.TryParse(row.ScopeValue, out var execution)
                    && (subject.Executions.Contains(execution)
                        || (row.Verb == ControlVerb.Cancel && subject.Joins.Contains(execution))
                        || (row.Verb == ControlVerb.Drain && subject.Branches.Contains(execution))
                        || (row.Verb is ControlVerb.Drain or ControlVerb.Disable or ControlVerb.Quarantine && subject.AfterAWait.Contains(execution)))),
            ControlLevels.Run => row.ScopeValue == subject.RunId.ToString("D"),
            ControlLevels.Deployment => row.ScopeValue == subject.Deployment,
            ControlLevels.Definition => row.ScopeValue == subject.Definition,
            ControlLevels.Global => true,
            _ => false,
        },
    };
}
