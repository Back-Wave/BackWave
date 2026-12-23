namespace BackWave.Pro.Agents;

/// <summary>Reads the topology of a compiled graph: a pure function of its positions, routes, points, and groups.</summary>
internal static class GraphTopology
{
    public static AgentTopology Of<TState>(string agent, int version, GraphModel<TState> model)
    {
        var edges = model.Edges.Select(e => new AgentTopologyEdge { From = e.From, To = e.To, Label = e.Label }).ToList();
        var positions = model.Positions
            .Select(p => new AgentTopologyPosition { Id = p.Id, Kind = p.Kind, TypeName = p.TypeName, Group = model.GroupOf.GetValueOrDefault(p.Id) })
            .ToList();

        // A point that a route kind makes without GraphCompilation.NewPoint charts as a choice.
        var known = model.Points.ToDictionary(p => p.Id, StringComparer.Ordinal);
        var groupOf = positions.ToDictionary(p => p.Id, p => p.Group, StringComparer.Ordinal);
        var points = new List<AgentTopologyPoint>();
        foreach (var edge in edges)
        {
            foreach (var end in (ReadOnlySpan<string>)[edge.From, edge.To])
            {
                if (end is AgentTopology.Completed or AgentTopology.Failed || groupOf.ContainsKey(end))
                {
                    continue;
                }
                var point = known.TryGetValue(end, out var made)
                    ? new AgentTopologyPoint { Id = end, Kind = made.Kind, Group = made.Group }
                    : new AgentTopologyPoint { Id = end, Kind = AgentPointKind.Choice, Group = groupOf.GetValueOrDefault(edge.From) };
                groupOf[end] = point.Group;
                points.Add(point);
            }
        }

        var parentOf = model.Groups.ToDictionary(g => g.Group.Id, g => g.Parent, StringComparer.Ordinal);
        // A group is ordered by its first position, or, with none, by its first point. A group that holds neither,
        // such as a fragment of only a delay, is left out.
        var members = positions.Select(p => p.Group).Concat(points.Select(p => p.Group)).ToList();
        var firstAt = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < members.Count; i++)
        {
            for (var group = members[i]; group is not null; group = parentOf[group])
            {
                firstAt.TryAdd(group, i);
            }
        }
        var groups = model.Groups
            .Where(g => firstAt.ContainsKey(g.Group.Id))
            .OrderBy(g => firstAt[g.Group.Id])
            .Select(g => new AgentTopologyGroup { Id = g.Group.Id, Kind = g.Group.Kind, Name = g.Group.Name, Parent = g.Parent })
            .ToList();

        var coverage = model.Positions.Any(p => p.Exit.Undeclared.Count > 0) ? AgentEdgeCoverage.Partial : AgentEdgeCoverage.Complete;
        return new AgentTopology(agent, version, model.Start, positions, points, edges, groups, coverage);
    }
}
