namespace BackWave.Pro.Agents;

public abstract partial class AgentChain<TState, TChain>
{
    /// <summary>
    /// Adds a parallel block. The route of the position before it starts every branch at once, each over the
    /// state that position committed. Each branch runs one step, and when every branch has ended, the join reads
    /// how each one ended and returns the state the rest of this chain goes on with. The block runs the same
    /// slots as a fan-out that an agent class returns: one that starts the branches, one per branch, and one for
    /// the join.
    /// </summary>
    /// <remarks>
    /// A block has 1 to 15 branches (<see cref="NodeResult{TState}.FanOut.MaxBranches"/>) and one join, after its
    /// branches. A branch runs one step in this version: for branch work of several steps, do them in one step's
    /// code, or write the work as an agent of its own and run it as a child run, outside the block. A branch that
    /// fails or is cancelled does not fail the run. The join reads it as failed or skipped, and decides. A graph
    /// that starts with a parallel block starts at a routing position named <c>start</c>, which runs no step.
    /// </remarks>
    /// <param name="parallel">Adds the branches, then the join.</param>
    /// <returns>This chain.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="parallel"/> is null.</exception>
    /// <example>
    /// <code>
    /// AgentGraph&lt;ResearchState&gt;.Create("research")
    ///     .Then&lt;PlanNode&gt;()
    ///     .Parallel(parallel =&gt; parallel
    ///         .Branch&lt;SearchWebNode&gt;()        // position and branch "search-web"
    ///         .Branch&lt;SearchDocumentsNode&gt;()
    ///         .Branch&lt;SearchDatabaseNode&gt;()
    ///         .Join&lt;MergeFindingsNode&gt;())     // position "merge-findings"
    ///     .Then&lt;EvaluateNode&gt;()
    ///     .Then&lt;GenerateReportNode&gt;()
    ///     .Build();
    /// </code>
    /// </example>
    public TChain Parallel(Action<AgentParallelBuilder<TState>> parallel)
    {
        ArgumentNullException.ThrowIfNull(parallel);
        var builder = new AgentParallelBuilder<TState>();
        parallel(builder);
        Add(new ParallelConstruct<TState>(builder));
        return (TChain)this;
    }
}
