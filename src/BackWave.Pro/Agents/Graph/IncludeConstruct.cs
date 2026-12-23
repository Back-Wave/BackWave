using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BackWave.Pro.Agents;

/// <summary>
/// <c>Include&lt;TAgent&gt;(prefix)</c>: one position per node of an agent class, under <paramref name="prefix"/>, entered at
/// the class's start node. Each position runs the class's own node and re-targets its result into the include, and
/// the class's <c>Complete</c> takes the route after the include.
/// </summary>
internal sealed class IncludeConstruct<TState, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TAgent>(string prefix)
    : GraphConstruct<TState>
    where TAgent : class, IAgent<TState>
{
    // Null while TAgent's own Definition is still being built: a graph that includes itself, or one of two graphs that include each other.
    private readonly AgentDefinition? _definition = TAgent.Definition;

    private string Construct => $"Include<{typeof(TAgent).Name}>(\"{prefix}\")";

    public override string Name => "Include";

    public override GraphRoute<TState> Compile(GraphRoute<TState> next, GraphCompilation<TState> graph)
    {
        if (_definition is not AgentDefinition<TState> { IsGraph: false } included)
        {
            return next;
        }
        return graph.Scoped(prefix, Construct, AgentGroupKind.Include, PositionIds.TypeName(typeof(TAgent)), () =>
        {
            var ids = included.Nodes.Keys.ToDictionary(node => node, graph.InScope, StringComparer.Ordinal);
            var exit = new GraphRoute<TState>.Included([.. ids.Values], next);
            graph.Registrations.Add(static services => services.TryAddScoped<TAgent>());
            graph.Positions.AddRange(included.Nodes.Select(node => new GraphPosition<TState>(
                ids[node.Key], typeof(TAgent), $"node {node.Key} of {Construct}", exit, Retargeting(node.Value, ids[node.Key], included.Name, ids, exit))
            {
                Kind = AgentPositionKind.Node,
                TypeName = PositionIds.TypeName(typeof(TAgent)),
            }));
            foreach (var (from, to) in included.Moved)
            {
                graph.Moved.TryAdd(graph.InScope(from), ids[to]);
            }
            graph.Capabilities.AddRange(included.Capabilities);
            return new GraphRoute<TState>.To(ids[included.StartNode]);
        });
    }

    public override void Check(List<string> problems)
    {
        if (!PositionIds.IsValid(prefix))
        {
            problems.Add($"The prefix '{prefix}' of {Construct} is not valid. {PositionIds.Rule} Pass a valid one: .Include<{typeof(TAgent).Name}>(\"...\").");
        }
        if (_definition is null)
        {
            problems.Add($"{Construct} includes {typeof(TAgent).Name}, whose Definition is not built yet, as in a graph that includes itself. " +
                "Include takes an agent class. Write the graph's steps as an AgentFragment and add it with Use(fragment), or start the graph as a child run.");
        }
        else if (_definition.IsGraph)
        {
            problems.Add($"{Construct} includes a graph agent, and Include takes an agent class. " +
                "Write the graph's steps as an AgentFragment and add it with Use(fragment), or start the graph as a child run.");
        }
        else if (_definition is not AgentDefinition<TState>)
        {
            problems.Add($"{Construct} includes agent {typeof(TAgent).Name}, which keeps its state as {_definition.StateType.Name}, not {typeof(TState).Name}. " +
                $"Include an agent class over {typeof(TState).Name}, or start {typeof(TAgent).Name} as a child run.");
        }
        else
        {
            problems.AddRange(_definition.DeclaredNodeNames.Where(node => !PositionIds.IsValid(node)).Select(node =>
                $"Node '{node}' of {Construct} is not a valid position id. {PositionIds.Rule} " +
                $"Rename node {node} of {typeof(TAgent).Name}, or start {typeof(TAgent).Name} as a child run."));
        }
    }

    /// <summary>The node delegate of the position <paramref name="id"/>: the class's <paramref name="node"/>, re-targeted into the include.</summary>
    private static AgentNode<TState> Retargeting(
        AgentNode<TState> node, string id, string agent, IReadOnlyDictionary<string, string> ids, GraphRoute<TState> exit)
        => async (services, state, context) => Retarget(await node(services, state, context).ConfigureAwait(false), id, agent, ids, exit, context);

    /// <summary>
    /// The result of the included node at <paramref name="id"/>, inside the graph. <paramref name="ids"/> maps each
    /// node of the class to its position. A route to a node, a delay's, a proposal's, a child start's, and a
    /// fan-out's join go to the node's position and carry the cursor the node ran with, and a fan-out's branches go
    /// to theirs with none. A complete takes <paramref name="exit"/>, unless the node runs as a fan-out branch, whose
    /// complete ends the branch. A suspend and a fail stay as they are. A route to a node <paramref name="agent"/>
    /// lacks is refused, as the class alone refuses it, so it cannot reach a position outside the include.
    /// </summary>
    private static NodeResult<TState> Retarget(
        NodeResult<TState> result, string id, string agent, IReadOnlyDictionary<string, string> ids, GraphRoute<TState> exit, AgentContext context)
    {
        return result switch
        {
            NodeResult<TState>.Continue next => Into(next, context.Cursor),
            NodeResult<TState>.Delay delay => delay.For is { } span
                ? new NodeResult<TState>.Delay(span, Into(delay.Then, context.Cursor))
                : new NodeResult<TState>.Delay(delay.Until!.Value, Into(delay.Then, context.Cursor)),
            NodeResult<TState>.Effect effect => effect.With(Into(effect.Then, context.Cursor)),
            NodeResult<TState>.StartChild child => child.With(Into(child.Then, context.Cursor)),
            NodeResult<TState>.FanOut fanOut => new NodeResult<TState>.FanOut(
                fanOut.Branches.Select(branch => (branch.Key, Into(branch.Value, RouteCursor.Empty))), Into(fanOut.Then, context.Cursor)),
            NodeResult<TState>.Complete complete when context.Branch is null => GraphRoutes.After(id, exit, complete.State, context),
            _ => result,
        };

        NodeResult<TState>.Continue Into(NodeResult<TState>.Continue next, RouteCursor cursor)
            => new(
                ids.TryGetValue(next.Node, out var position)
                    ? position
                    : throw new InvalidNodeResultException($"It routes to '{next.Node}', which is not a node of agent '{agent}'."),
                new Committed<TState>(next.State, next.Serialized)) { Cursor = cursor };
    }
}
