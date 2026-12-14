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

    /// <summary>One node execution: the slot that runs it.</summary>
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
/// <param name="Epoch">The control epoch its apply moved to.</param>
/// <param name="LiftedAt">When it was lifted, or null while it is active.</param>
/// <param name="LiftedBy">Who lifted it, or null while it is active.</param>
public sealed record AgentControl(
    Guid ControlId, ControlVerb Verb, AgentControlScope Scope, string? Capability, string Actor, string Reason,
    DateTimeOffset CreatedAt, long Epoch, DateTimeOffset? LiftedAt, string? LiftedBy)
{
    internal static AgentControl Of(ControlRow row) => new(
        row.ControlId, row.Verb, AgentControlScope.Of(row), row.Capability, row.Actor, row.Reason, row.CreatedAt, row.Epoch,
        row.LiftedAt, row.LiftedBy);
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
/// <param name="Reasons">One line per control that set the mode or took a capability away, sorted.</param>
public sealed record AgentControlDecision(AgentControlMode Mode, IReadOnlyList<string> Revoked, IReadOnlyList<string> Reasons)
{
    internal static readonly AgentControlDecision Proceed = new(AgentControlMode.Proceed, [], []);
}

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
/// <param name="Parent">The slot the deciding slot continues from, or null.</param>
/// <param name="PassedThrough">
/// When the parent only passed the run through (<see cref="AgentRuns.PassesThrough"/>), the slots before it
/// that the run passed through, back to the node whose output the run goes on from. Empty otherwise.
/// </param>
/// <param name="Deployment">The deployment the run started in.</param>
/// <param name="Definition">The agent definition.</param>
/// <param name="Attributes">The run's scope attributes.</param>
/// <param name="Capabilities">The capabilities the run is indexed under.</param>
/// <param name="StartEpoch">The control epoch at the run's start.</param>
internal sealed record ControlSubject(
    Guid RunId, Guid? Execution, Guid? Parent, IReadOnlyCollection<Guid> PassedThrough, string Deployment, string Definition,
    IReadOnlyDictionary<string, string> Attributes, IReadOnlyCollection<string> Capabilities, long StartEpoch)
{
    /// <summary>
    /// The action, the execution that proposed it, whose governed effect the deciding slot decides, or null.
    /// Every execution control on it applies to every slot that decides its effect.
    /// </summary>
    public Guid? Action { get; init; }

    /// <summary>For a child run, the runs above it, the first run first and its parent last; empty otherwise.</summary>
    public IReadOnlyList<Delegator> Chain { get; init; } = [];

    /// <summary>
    /// The executions that the deciding slot runs again as a rerun, and those that the action's slot runs again.
    /// A rerun takes the place of the execution it runs again, so every execution control on one of them applies
    /// to the deciding slot, whatever its verb.
    /// </summary>
    public IReadOnlyCollection<Guid> Lineage { get; init; } = [];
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
    /// and an execution row applies to it when it names the start slot of the child below that run or the slot
    /// that waits after it.
    /// A drain refuses a start but never a child start, and ends a running run only at the run or execution
    /// level; an execution drain lets that execution run and ends the run at the slot after it, past the slots
    /// that only passed the run through. An execution disable or quarantine holds the run at that
    /// execution and past those slots too, and every execution control on an action applies to each slot that
    /// decides its effect. A capability is revoked by a revoke, by a disable or quarantine of the capability,
    /// and by a drain of the capability for runs that started after it, and an effect checks the capability it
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
        var reasons = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var row in active)
        {
            var (rowMode, rowRevokes) = Effect(point, subject, row);
            if (row.Verb != ControlVerb.Drain)
            {
                foreach (var above in subject.Chain)
                {
                    var (aboveMode, aboveRevokes) = Effect(point, Above(subject, above), row);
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
            reasons.Add($"{row.Verb} {AgentControlScope.Of(row)}{(rowRevokes is null ? "" : $" ({rowRevokes})")} by {row.Actor}: {row.Reason} [{row.ControlId:D}]");
        }
        return mode == AgentControlMode.Proceed && revoked.Count == 0
            ? AgentControlDecision.Proceed
            : new AgentControlDecision(mode, [.. revoked], [.. reasons]);
    }

    /// <summary>
    /// The run <paramref name="above"/> as a subject at the slot that waits on the child below it: the slot after
    /// the start slot, which continues from the start slot. It shares the child's attributes, which hold every pair
    /// of its own with the same value, so an attribute row matches it only when it matches the child too.
    /// </summary>
    private static ControlSubject Above(ControlSubject child, Delegator above) => new(
        above.RunId, LineageIds.Derive(above.Execution, LineageIds.Next), above.Execution, [], above.Deployment, above.Definition, child.Attributes,
        above.Capabilities, above.StartEpoch);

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

    /// <summary>True when an active drain names <paramref name="execution"/>, so it runs and the run ends at the slot after it.</summary>
    public static bool DrainsAfter(Guid execution, IEnumerable<ControlRow> active)
        => active.Any(row => row.Verb == ControlVerb.Drain && IsExecutionOf(execution, row));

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
            ControlLevels.Execution => row.ScopeValue == subject.Execution?.ToString("D") || row.ScopeValue == subject.Parent?.ToString("D")
                || row.ScopeValue == subject.Action?.ToString("D")
                || subject.Lineage.Any(execution => row.ScopeValue == execution.ToString("D"))
                || (row.Verb is ControlVerb.Drain or ControlVerb.Disable or ControlVerb.Quarantine
                    && subject.PassedThrough.Any(slot => row.ScopeValue == slot.ToString("D"))),
            ControlLevels.Run => row.ScopeValue == subject.RunId.ToString("D"),
            ControlLevels.Deployment => row.ScopeValue == subject.Deployment,
            ControlLevels.Definition => row.ScopeValue == subject.Definition,
            ControlLevels.Global => true,
            _ => false,
        },
    };
}
