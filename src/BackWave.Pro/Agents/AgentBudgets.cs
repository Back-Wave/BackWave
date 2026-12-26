using BackWave.Storage;

namespace BackWave.Pro.Agents;

/// <summary>
/// The limits of one agent's runs, set with <see cref="AgentOptions.Limits"/>. A node start checks them, and
/// a run that passed one ends <see cref="AgentRunStatus.Failed"/> there, with a failure reason that starts
/// with <c>LimitExceeded</c>.
/// </summary>
public sealed class AgentLimits
{
    /// <summary>
    /// The most node executions a run may start, at least 1, or null for no limit. A retry of a node is the
    /// same execution; each fan-out branch is one, and so is each rerun of a node. A fan-out that would pass it
    /// starts none of its branches.
    /// </summary>
    public int? MaxNodeExecutions { get; set; }

    /// <summary>
    /// How long a run may go on from its start, more than zero, or null for no limit. It is checked when a
    /// node or a governed step starts, so a run that waits past it fails when it wakes.
    /// </summary>
    public TimeSpan? MaxDuration { get; set; }

    /// <summary>The most a run may set <see cref="NodesPerSegment"/> to.</summary>
    public const int MaxNodesPerSegment = 5_000;

    /// <summary>
    /// How many node executions a run makes in one segment, 1 to <see cref="MaxNodesPerSegment"/>; 1,000 by
    /// default. A run that passes it rolls over into a new segment, a new workflow that carries the run on, so
    /// no one workflow of a long run grows without end. The run keeps its id, and every read by the run id spans
    /// its segments. A run rolls over only between two nodes of its main line: the branches of a fan-out and
    /// their join stay in the segment the fan-out started in, however many nodes they run. Only node executions
    /// count toward it: the slots a run adds without running a node, such as a pause and its lift, a budget hold
    /// and its resume, or a drain wake, do not, so they never start a roll-over.
    /// </summary>
    public int NodesPerSegment { get; set; } = 1_000;

    internal void Validate(string agent)
    {
        if (MaxNodeExecutions < 1)
        {
            throw new InvalidOperationException($"Agent '{agent}': MaxNodeExecutions is {MaxNodeExecutions}, and it is at least 1.");
        }
        if (MaxDuration <= TimeSpan.Zero)
        {
            throw new InvalidOperationException($"Agent '{agent}': MaxDuration is {MaxDuration}, and it is more than zero.");
        }
        if (NodesPerSegment is < 1 or > MaxNodesPerSegment)
        {
            throw new InvalidOperationException($"Agent '{agent}': NodesPerSegment is {NodesPerSegment}, and it is 1 to {MaxNodesPerSegment}.");
        }
    }
}

/// <summary>Where a budget set with <see cref="GovernanceBuilder.Budget"/> applies.</summary>
public sealed record AgentBudgetScope
{
    private AgentBudgetScope(string key, string? value)
    {
        Key = key;
        Value = value;
    }

    /// <summary>Every run of every agent.</summary>
    public static AgentBudgetScope Global { get; } = new(ReservedKeys.All, "*");

    /// <summary>The scope attribute key, or a reserved <c>$</c> key.</summary>
    public string Key { get; }

    /// <summary>The value, or null for one budget per value of <see cref="Key"/>.</summary>
    public string? Value { get; }

    // A scope as a run summary stored it, from a budget line, so it is checked already.
    internal static AgentBudgetScope Stored(string key, string value) => new(key, value);

    /// <summary>The run <paramref name="runId"/> alone: its own budget. Only <see cref="AgentOperator.SetBudgetAsync"/> takes it.</summary>
    /// <param name="runId">The run.</param>
    /// <returns>The scope.</returns>
    public static AgentBudgetScope Run(Guid runId) => new(ReservedKeys.Run, runId.ToString("D"));

    /// <summary>Every run of the agent named <paramref name="agent"/>, shared by them all.</summary>
    /// <param name="agent">The agent's name.</param>
    /// <returns>The scope.</returns>
    public static AgentBudgetScope Definition(string agent)
    {
        if (!ScopeAttributes.IsValue(agent))
        {
            throw new ArgumentException($"The agent name '{agent}' is not valid. It is 1 to {ScopeAttributes.MaxValueLength} visible ASCII characters.", nameof(agent));
        }
        return new(ReservedKeys.Definition, agent);
    }

    /// <summary>Every run that started with scope attribute <paramref name="key"/>=<paramref name="value"/>, shared by them all.</summary>
    /// <param name="key">The scope attribute key, for example <c>tenant</c>.</param>
    /// <param name="value">Its value, for example <c>acme</c>.</param>
    /// <returns>The scope.</returns>
    public static AgentBudgetScope Attribute(string key, string value)
    {
        ScopeAttributes.RequireKey(key);
        ScopeAttributes.RequireValue(key, value);
        return new(key, value);
    }

    /// <summary>
    /// One budget for each value of scope attribute <paramref name="key"/>, created with these terms when a run with
    /// that value first spends. An <see cref="Attribute"/> budget of the same key, value, and unit takes its place.
    /// </summary>
    /// <param name="key">The scope attribute key, for example <c>tenant</c>.</param>
    /// <returns>The scope.</returns>
    public static AgentBudgetScope EachValueOf(string key)
    {
        ScopeAttributes.RequireKey(key);
        return new(key, null);
    }
}

/// <summary>New terms of one budget, as <see cref="AgentOperator.SetBudgetAsync"/> writes them.</summary>
public sealed record AgentBudgetRequest
{
    /// <summary>The change's id, the caller's, so a retry records one <see cref="GovernanceRecordKind.BudgetEvent"/>. Defaults to a new one.</summary>
    public Guid ChangeId { get; init; } = Guid.NewGuid();

    /// <summary>The budget's scope: a run, an agent, a scope attribute value, or everything.</summary>
    public required AgentBudgetScope Scope { get; init; }

    /// <summary>What it counts.</summary>
    public required string Unit { get; init; }

    /// <summary>Hard or Soft.</summary>
    public required BudgetMode Mode { get; init; }

    /// <summary>The most it may spend, 0 or more.</summary>
    public required long Limit { get; init; }

    /// <summary>Who changes it.</summary>
    public required string Actor { get; init; }

    /// <summary>Why, or null.</summary>
    public string? Reason { get; init; }
}

/// <summary>What <see cref="AgentOperator.SetBudgetAsync"/> did.</summary>
public enum AgentBudgetSetResult
{
    /// <summary>The budget was created.</summary>
    Created,

    /// <summary>The budget's mode or limit changed, and the runs it held resume.</summary>
    Changed,

    /// <summary>The budget has these terms already. Nothing changed.</summary>
    Unchanged,

    /// <summary>The scope is a run that does not exist. Nothing changed.</summary>
    NotFound,

    /// <summary>
    /// No budget the host sets with <see cref="GovernanceBuilder.Budget"/> has this scope and unit, so no run
    /// would draw on it. Nothing changed.
    /// </summary>
    Undeclared,
}

/// <summary>A budget one agent's every run gets for itself.</summary>
internal sealed record RunBudget(string Unit, BudgetMode Mode, long Limit);

/// <summary>A budget a host sets at a scope above the run.</summary>
internal sealed record ScopedBudget(AgentBudgetScope Scope, string Unit, BudgetMode Mode, long Limit);

internal sealed record BudgetLine(AgentBudgetScope Scope, NewBudget Terms);

/// <summary>The governed step a budget holds a run at: effect <paramref name="Effect"/> asks the budget of <paramref name="Scope"/> in <paramref name="Unit"/> to reserve <paramref name="Bound"/>, null when its parameters no longer parse.</summary>
internal sealed record BudgetHold(string Effect, AgentBudgetScope Scope, string Unit, long? Bound);

/// <summary>What one dispatch of an effect may spend, and what it did, in one unit.</summary>
internal sealed record EffectSpend(string Unit, Func<object, long?> Bound, Func<object, long?> Actual)
{
    /// <summary>
    /// The most a dispatch of <paramref name="effect"/> can spend, or, when the selector throws or reads a
    /// negative value, no bound and why, so the effect is denied.
    /// </summary>
    public (long? Bound, string? Unreadable) BoundOf(object effect)
    {
        long? bound;
        try
        {
            bound = Bound(effect);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return (null, $"Its bound selector threw {exception.GetType().Name}: {exception.Message}");
        }
        return bound < 0 ? (null, $"Its bound selector read {bound} {Unit}, and a bound is 0 or more.") : (bound, null);
    }

    /// <summary>
    /// What a dispatch that returned <paramref name="result"/> spent, or, when the selector throws or reads a
    /// negative value, no actual and why, so the dispatch is charged its bound.
    /// </summary>
    public (long? Actual, string? Unreadable) Read(object result)
    {
        long? actual;
        try
        {
            actual = Actual(result);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return (null, $"Its actual selector threw {exception.GetType().Name}: {exception.Message}");
        }
        return actual < 0 ? (null, $"Its actual selector read {actual} {Unit}, and an actual is 0 or more.") : (actual, null);
    }
}

/// <summary>What a run has done so far, as <see cref="IAgentClient.GetRunAsync"/> reads it.</summary>
/// <param name="NodeExecutions">The node executions the run started, a retry not counted again.</param>
/// <param name="Spend">
/// What the run's governed effects charged, by unit. The spend of a child run below it counts here too, in each
/// unit the run has a budget of, its own or one its own spend created.
/// </param>
public sealed record AgentRunTotals(int NodeExecutions, IReadOnlyDictionary<string, long> Spend);

/// <summary>The decisions about budgets and limits, as pure functions of committed data.</summary>
internal static class BudgetRules
{
    public const string ExhaustedCode = "budget-exhausted";

    public const string NoBoundCode = "budget-no-bound";

    public const string BoundUnreadableCode = "budget-bound-unreadable";

    public const string ActualUnreadableCode = "actual-unreadable";

    private const int MaxUnitLength = 64;

    private static readonly Guid HoldNamespace = Guid.Parse("6f1c3c0e-5b0a-4d0e-9a51-0b7d3f1e2a30");

    /// <summary>The key of the budget of <paramref name="scopeValue"/> at <paramref name="scopeKey"/> that counts <paramref name="unit"/>.</summary>
    public static string Key(string scopeKey, string scopeValue, string unit) => $"{scopeKey}={scopeValue}/{unit}";

    /// <summary>The key of <paramref name="runId"/>'s own budget of <paramref name="unit"/>, which also holds the run's spend total.</summary>
    public static string RunKey(Guid runId, string unit) => Key(ReservedKeys.Run, runId.ToString("D"), unit);

    /// <summary>The id a run held by the budget <paramref name="budgetKey"/> holds under, which a change of the budget resumes.</summary>
    public static Guid HoldId(string budgetKey) => LineageIds.Derive(HoldNamespace, budgetKey);

    /// <summary>True when <paramref name="unit"/> is 1 to 64 visible ASCII characters without a <c>/</c>.</summary>
    public static bool IsUnit(string? unit)
        => unit is { Length: > 0 and <= MaxUnitLength } && unit.All(c => c is >= '!' and <= '~' and not '/');

    /// <summary>The terms of the budget <paramref name="budget"/> gives the run <paramref name="runId"/>, which its start creates in <paramref name="segment"/>.</summary>
    public static NewBudget Own(Guid runId, Guid segment, RunBudget budget) => new()
    {
        BudgetKey = RunKey(runId, budget.Unit),
        Mode = budget.Mode,
        Unit = budget.Unit,
        Limit = budget.Limit,
        WorkflowId = segment,
    };

    public static IReadOnlyList<NewBudget> Lines(
        AgentSeed seed, Guid segment, string unit, IReadOnlyList<RunBudget> runBudgets, IReadOnlyList<ScopedBudget> scoped,
        IReadOnlyList<Guid> ancestors)
        => [.. Draws(seed, segment, unit, runBudgets, scoped, ancestors).Select(line => line.Terms).OrderBy(terms => terms.BudgetKey, StringComparer.Ordinal)];

    public static IReadOnlyList<BudgetLine> Draws(
        AgentSeed seed, Guid segment, string unit, IReadOnlyList<RunBudget> runBudgets, IReadOnlyList<ScopedBudget> scoped,
        IReadOnlyList<Guid> ancestors)
    {
        var own = new BudgetLine(
            AgentBudgetScope.Run(seed.RunId),
            runBudgets.FirstOrDefault(b => b.Unit == unit) is { } budget
                ? Own(seed.RunId, segment, budget)
                : new() { BudgetKey = RunKey(seed.RunId, unit), Mode = BudgetMode.Soft, Unit = unit, WorkflowId = segment });
        var above = ancestors.Reverse().Distinct().Select(ancestor => new BudgetLine(
            AgentBudgetScope.Run(ancestor),
            new() { BudgetKey = RunKey(ancestor, unit), Mode = BudgetMode.Soft, Unit = unit, WorkflowId = ancestor }));
        var matching = new Dictionary<string, BudgetLine>(StringComparer.Ordinal);
        foreach (var host in scoped.Where(b => b.Unit == unit).OrderBy(b => b.Scope.Value is null))
        {
            var scope = host.Scope switch
            {
                { Key: ReservedKeys.All } => host.Scope,
                { Key: ReservedKeys.Definition, Value: var name } => name == seed.Definition ? host.Scope : null,
                { Value: null, Key: var key } => seed.Attributes.GetValueOrDefault(key) is { } value ? AgentBudgetScope.Attribute(key, value) : null,
                { Key: var key, Value: var exact } => seed.Attributes.GetValueOrDefault(key) == exact ? host.Scope : null,
            };
            if (scope is not null)
            {
                var key = Key(scope.Key, scope.Value!, unit);
                matching.TryAdd(key, new BudgetLine(scope, new() { BudgetKey = key, Mode = host.Mode, Unit = unit, Limit = host.Limit }));
            }
        }
        return
        [
            own,
            .. above,
            .. matching.Values
                .OrderBy(line => line.Scope.Key switch { ReservedKeys.Definition => 0, ReservedKeys.All => 2, _ => 1 })
                .ThenBy(line => line.Scope.Key, StringComparer.Ordinal),
        ];
    }

    /// <summary>
    /// The governed step that slot <paramref name="held"/>, whose parent is <paramref name="parent"/>, waits at for a
    /// budget, in a run of <paramref name="seed"/>: its effect, the budget whose hold it committed, and the bound the
    /// effect asks that budget to reserve. Null when the slot committed no budget hold, its step is not a governed one
    /// whose effect spends, or no budget the run draws on has the hold's id. The run page and the run summary both read
    /// a hold here, so the two always name the same budget.
    /// </summary>
    public static BudgetHold? HoldOf(AgentCatalog catalog, AgentSeed seed, RunSlot held, RunSlot? parent)
    {
        var agent = catalog.Find(seed.Definition);
        if (held.Output is not SlotOutput.Paused { Reason: HoldReason.BudgetExhausted } paused
            || AgentSlots.WorkOf(held, parent, null, seed, agent.Definition.StartNode) is not SlotWork.Govern govern
            || catalog.Governance.Find(govern.Effect) is not { Spend: { } spend } registration)
        {
            return null;
        }
        var line = Draws(seed, held.Job.WorkflowId!.Value, spend.Unit, agent.RunBudgets, catalog.Governance.Budgets, [.. seed.Chain.Select(above => above.RunId)])
            .FirstOrDefault(line => HoldId(line.Terms.BudgetKey) == paused.ControlId);
        var bound = registration.Parse(govern.Parameters, agent) is EffectParse.Parsed parsed ? spend.BoundOf(parsed.Effect).Bound : null;
        return line is null ? null : new BudgetHold(govern.Effect, line.Scope, spend.Unit, bound);
    }

    /// <summary>
    /// True when a budget the host sets in <paramref name="scoped"/> has <paramref name="scope"/> and
    /// <paramref name="unit"/>, or is the per-value template of the scope's key, so a run draws on that budget.
    /// </summary>
    public static bool IsDeclared(IReadOnlyList<ScopedBudget> scoped, AgentBudgetScope scope, string unit)
        => scoped.Any(b => b.Unit == unit && b.Scope.Key == scope.Key && (b.Scope.Value is null || b.Scope.Value == scope.Value));

    /// <summary>The verdict a governed step records instead of an Allow that budget <paramref name="denied"/> refused.</summary>
    public static PolicyVerdict Refused(PolicyVerdict allowed, string effect, BudgetReserveResult.Denied denied)
        => denied.Reason == BudgetDenial.NoBound
            ? new(GovernanceDecision.Deny, NoBoundCode, $"Budget {denied.BudgetKey} is Hard, and effect '{effect}' declares no bound for this call.",
                null, null, [.. allowed.Trace, $"deny {NoBoundCode}: {denied.BudgetKey}"])
            : new(GovernanceDecision.Held, ExhaustedCode, $"Budget {denied.BudgetKey} has too little left for effect '{effect}'.",
                null, HoldId(denied.BudgetKey), [.. allowed.Trace, $"hold {ExhaustedCode}: {denied.BudgetKey}"]);

    /// <summary>The problem that denies an effect whose bound selector failed for <paramref name="reason"/>, before any policy or approval is asked.</summary>
    public static EffectProblem BoundUnreadable(string effect, string reason)
        => new(BoundUnreadableCode, $"Effect '{effect}' has no bound to reserve. {reason}");

    /// <summary>True when every budget of <paramref name="lines"/> would take one more reservation of <paramref name="bound"/>, given the <paramref name="stored"/> rows.</summary>
    public static bool Fits(IReadOnlyList<NewBudget> lines, IReadOnlyList<BudgetRow> stored, long? bound)
        => lines.All(line => (stored.FirstOrDefault(r => r.BudgetKey == line.BudgetKey)
                ?? new BudgetRow { BudgetKey = line.BudgetKey, Mode = line.Mode, Unit = line.Unit, Limit = line.Limit, Consumed = 0, Reserved = 0 })
            .Denial(bound) is null);

    /// <summary>
    /// Why a slot that starts <paramref name="work"/> after <paramref name="nodesBefore"/> node executions at
    /// <paramref name="now"/> ends its run, or null when no limit of <paramref name="limits"/> is passed.
    /// </summary>
    public static string? Exceeded(AgentLimits limits, SlotWork work, int nodesBefore, DateTimeOffset startedAt, DateTimeOffset now)
    {
        if (work is SlotWork.NoOp)
        {
            return null;
        }
        if (limits.MaxDuration is { } maxDuration && now - startedAt > maxDuration)
        {
            return $"LimitExceeded: the run has gone on for {now - startedAt}, past its MaxDuration of {maxDuration}.";
        }
        var starting = work switch
        {
            SlotWork.RunNode or SlotWork.Wait or SlotWork.StartChild => 1,
            SlotWork.Fork fork => fork.Branches.Count,
            _ => 0,
        };
        return limits.MaxNodeExecutions is { } max && starting > 0 && nodesBefore + starting > max
            ? $"LimitExceeded: the run has started {nodesBefore} node executions, and {starting} more would pass its MaxNodeExecutions of {max}."
            : null;
    }
}
