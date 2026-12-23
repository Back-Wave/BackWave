using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BackWave.Pro.Agents;

/// <summary>
/// <c>Parallel(...)</c>: the route of the position before it fans out to one position per branch, each branch
/// completes with its step's state, and the join position reads every branch's outcome and routes on.
/// </summary>
internal sealed class ParallelConstruct<TState>(AgentParallelBuilder<TState> block) : GraphConstruct<TState>
{
    public override string Name => "Parallel";

    public override GraphRoute<TState> Compile(GraphRoute<TState> next, GraphCompilation<TState> graph)
    {
        if (block.Branches.Count == 0 || block.Joins.Count == 0)
        {
            return next;
        }
        var join = block.Joins[0].Position(next, graph);
        var end = new GraphRoute<TState>.BranchEnd(join);
        return new GraphRoute<TState>.Fork(graph.NewPoint(AgentPointKind.Fork), [.. block.Branches.Select(branch => branch.Position(end, graph))], join);
    }

    public override void Check(List<string> problems)
    {
        var max = NodeResult<TState>.FanOut.MaxBranches;
        if (block.Branches.Count == 0)
        {
            problems.Add("A Parallel block has no branches. Add one with Branch<TStep>() before its Join.");
        }
        else if (block.Branches.Count > max)
        {
            problems.Add($"A Parallel block has {block.Branches.Count} branches, and a block runs 1 to {max}. " +
                "Do the work of several branches in one branch's step, or move the rest into a second Parallel block.");
        }
        if (block.Joins.Count == 0)
        {
            problems.Add("A Parallel block has no Join. End it with Join<TJoin>(), which reads every branch's outcome.");
        }
        else if (block.Joins.Count > 1)
        {
            problems.Add($"A Parallel block has {block.Joins.Count} joins: {string.Join(", ", block.Joins.Select(j => j.Call))}. Keep one.");
        }
        problems.AddRange(block.BranchesAfterJoin.Select(branch =>
            $"A Parallel block has {branch} after its Join. Move it before the Join, which runs once every branch has ended."));
    }
}

/// <summary>A parallel block's <c>Join&lt;TJoin&gt;()</c>: a position that runs <typeparamref name="TJoin"/> over every branch's outcome, then routes.</summary>
internal sealed class JoinConstruct<TState, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TJoin>(PositionCall call)
    : PositionConstruct<TState>(call)
    where TJoin : class, IAgentJoin<TState>
{
    public override string Position(GraphRoute<TState> next, GraphCompilation<TState> graph)
    {
        var id = graph.Qualify(Call.Id);
        graph.Registrations.Add(static services => services.TryAddScoped<TJoin>());
        graph.Positions.Add(new GraphPosition<TState>(id, typeof(TJoin), Call.ToString(), next, Run)
        {
            Rename = Call.Rename,
            Kind = AgentPositionKind.Join,
            TypeName = PositionIds.TypeName(typeof(TJoin)),
        });
        return id;

        async ValueTask<NodeResult<TState>> Run(IServiceProvider services, TState state, AgentContext context)
        {
            var join = services.GetService(typeof(TJoin)) as TJoin ?? throw new InvalidOperationException(
                $"Join {typeof(TJoin).Name} of position '{id}' is not registered. Add its agent with UseAgents(a => a.Add<TAgent>(...)).");
            if (context.Branches<TState>() is not { } branches)
            {
                return new NodeResult<TState>.Fail(
                    $"Position '{id}' is the join of a Parallel block, and the run reached it without the block's fan-out, so it has no branch outcomes to read.");
            }
            var returned = await join.JoinAsync(state, branches, context).ConfigureAwait(false);
            return returned is null
                ? new NodeResult<TState>.Fail($"Join {typeof(TJoin).Name} of position '{id}' returned null. A join returns the new state.")
                : GraphRoutes.After(id, next, returned, context);
        }
    }
}
