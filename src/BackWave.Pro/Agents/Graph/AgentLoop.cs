using System.Runtime.CompilerServices;

namespace BackWave.Pro.Agents;

/// <summary>
/// The body of a <see cref="AgentChain{TState, TChain}.Repeat"/> loop: a chain that runs once per pass, then its
/// exit test. Every construct of a chain works in it, though the body starts with a position. <see cref="MaxIterations"/> caps the passes, and is required.
/// <see cref="Until"/> ends the loop early, and <see cref="Every"/> waits before each pass after the first. Call
/// each of the three at most once, after the body's steps.
/// </summary>
/// <typeparam name="TState">The agent's state type.</typeparam>
/// <example>
/// <code>
/// .Repeat(loop =&gt; loop
///     .Then&lt;SearchNode&gt;()
///     .Then&lt;EvaluateNode&gt;()
///     .Until(s =&gt; s.IsSufficient)
///     .MaxIterations(10))
/// </code>
/// </example>
public sealed class AgentLoop<TState> : AgentChain<TState, AgentLoop<TState>>
{
    private string? _lastSetting;

    internal AgentLoop()
    {
    }

    internal Func<TState, bool>? Condition { get; private set; }

    internal string ConditionLabel { get; private set; } = "until";

    internal int? Passes { get; private set; }

    internal TimeSpan? Interval { get; private set; }

    internal List<string> SetTwice { get; } = [];

    internal List<string> StepsAfterSettings { get; } = [];

    /// <summary>
    /// Ends the loop after a pass when <paramref name="condition"/> holds over the state that pass committed, and
    /// the run goes on after the loop. Without it, the loop runs <see cref="MaxIterations"/> passes.
    /// </summary>
    /// <param name="condition">
    /// A pure function of the state: it reads only the state it is given and returns the same answer for the same
    /// state. It reads a fresh copy of the state the run commits, like a branch condition, and a condition that
    /// throws fails the run at once. Under <c>BackWaveHarness</c>, each time it runs, it runs twice, over two fresh
    /// copies, and two different answers fail the run.
    /// The BackWave analyzer checks it as a route, as <see cref="AgentRouteAttribute"/> describes, so the build
    /// fails when it captures a value, reads a source of change, writes, blocks, or calls code that the analyzer
    /// cannot see is pure.
    /// </param>
    /// <param name="label">
    /// The exit's name on its edge in the agent's topology chart, as written, before the loop's cap, as in
    /// <c>approved, or pass 3</c>. Null for the text of <paramref name="condition"/>, with each run of white space as
    /// one space, so reindenting the code does not change the chart. Pass a short name when the condition is long,
    /// or to keep the chart fixed.
    /// </param>
    /// <param name="conditionText">The text of <paramref name="condition"/>. The compiler fills it; do not pass it.</param>
    /// <returns>This loop.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="condition"/> is null.</exception>
    /// <example>
    /// <code>
    /// .Repeat(poll =&gt; poll
    ///     .Then&lt;CheckShipmentNode&gt;()
    ///     .Until(s =&gt; s.Status == "delivered")
    ///     .MaxIterations(24))
    /// </code>
    /// </example>
    public AgentLoop<TState> Until(
        [AgentRoute] Func<TState, bool> condition, string? label = null, [CallerArgumentExpression(nameof(condition))] string? conditionText = null)
    {
        ArgumentNullException.ThrowIfNull(condition);
        Set(nameof(Until), Condition is not null);
        Condition = condition;
        ConditionLabel = !string.IsNullOrWhiteSpace(label) ? label : GraphRoutes.OneLine(conditionText) is { Length: > 0 } text ? text : "until";
        return this;
    }

    /// <summary>
    /// Caps the loop at <paramref name="passes"/> passes: after the last one, the loop ends and the run goes on after
    /// it. A loop cap is control flow, and it never fails the run. The agent's <c>MaxNodeExecutions</c> limit is a
    /// guard rail that fails the run, and it counts every node execution of every pass.
    /// </summary>
    /// <param name="passes">The most passes the loop runs, 1 or more.</param>
    /// <returns>This loop.</returns>
    /// <example>
    /// <code>
    /// .Repeat(loop =&gt; loop
    ///     .Then&lt;SearchNode&gt;()
    ///     .Until(s =&gt; s.IsSufficient)
    ///     .MaxIterations(3))
    /// // The graph decides what "not sufficient after 3 passes" means.
    /// .Branch(branch =&gt; branch
    ///     .When(s =&gt; !s.IsSufficient).Then&lt;ReportGapsNode&gt;())
    /// </code>
    /// </example>
    public AgentLoop<TState> MaxIterations(int passes)
    {
        Set(nameof(MaxIterations), Passes is not null);
        Passes = passes;
        return this;
    }

    /// <summary>
    /// Waits <paramref name="interval"/> before each pass after the first. The run reads Waiting meanwhile and
    /// holds no worker. The wait counts from the end of the pass before it, and the loop decides to go again before
    /// it waits, over the state that pass committed.
    /// </summary>
    /// <param name="interval">How long to wait between passes, more than zero.</param>
    /// <returns>This loop.</returns>
    /// <example>
    /// <code>
    /// .Repeat(poll =&gt; poll
    ///     .Then&lt;CheckShipmentNode&gt;()
    ///     .Until(s =&gt; s.Status == "delivered")
    ///     .MaxIterations(24)
    ///     .Every(TimeSpan.FromHours(1)))
    /// </code>
    /// </example>
    public AgentLoop<TState> Every(TimeSpan interval)
    {
        Set(nameof(Every), Interval is not null);
        Interval = interval;
        return this;
    }

    private void Set(string setting, bool already)
    {
        if (already)
        {
            SetTwice.Add(setting);
        }
        _lastSetting = setting;
    }

    private protected override void Add(GraphConstruct<TState> construct)
    {
        if (_lastSetting is not null)
        {
            StepsAfterSettings.Add($"{construct.Name} after its {_lastSetting}");
        }
        base.Add(construct);
    }
}
