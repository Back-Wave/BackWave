using System.Text;
using System.Text.RegularExpressions;

namespace BackWave.Pro.Agents;

/// <summary>
/// Writes an <see cref="AgentTopology"/> as a Mermaid <c>stateDiagram-v2</c> chart. A group is a composite state,
/// and Mermaid draws no edge between states of two composites, so an edge that leaves a group goes to the group's
/// end inside it and on from the group outside it, and an edge that enters a group goes to the group outside it
/// and from the group's start inside it. Each part of an edge up to the group around its target keeps its label.
/// </summary>
internal static partial class TopologyChart
{
    // Mermaid keywords that a state id cannot be, compared without case, and root, Mermaid's id for the chart itself.
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "root", "state", "note", "class", "classDef", "style", "default", "click", "scale", "direction", "end", "as", "hide", "href", "accTitle", "accDescr",
        "stateDiagram",
    };

    public static string Write(AgentTopology topology)
    {
        var chart = new Chart(topology);
        chart.Enter(topology.Start);
        foreach (var edge in topology.Edges)
        {
            chart.Add(edge);
        }

        var text = new StringBuilder()
            .Append("%% agent ").Append(GraphRoutes.OneLine(topology.Agent)).Append(", version ").Append(topology.Version).Append('\n')
            .Append("%% positions: ").Append(GraphRoutes.OneLine(string.Join(", ", topology.Positions.Select(p => p.Id)))).Append('\n')
            .Append("stateDiagram-v2\n")
            .Append("    direction LR\n");
        switch (topology.EdgeCoverage)
        {
            case AgentEdgeCoverage.None:
                text.Append("    %% The agent routes in code, so the chart shows no edges.\n");
                break;
            case AgentEdgeCoverage.Partial when topology.Groups.Any(g => g.Kind == AgentGroupKind.Include):
                text.Append("    %% An included agent class routes in code, so the chart shows no edges between its nodes.\n");
                break;
            case AgentEdgeCoverage.Partial:
                text.Append("    %% Partial: a node builds a result in code the topology does not read, so the chart can miss an edge from it.\n");
                break;
        }
        chart.WriteScope(text, null, 1);
        return text.ToString();
    }

    /// <summary>
    /// <paramref name="label"/> with each character that Mermaid reads as syntax written as an entity code, such as
    /// <c>#59;</c> for <c>;</c>, so any label parses and shows as written. An <c>&amp;</c> is one too, so an entity in a
    /// label, such as <c>&amp;lt;</c>, shows as written and not as the character it names. Mermaid reads
    /// <c>direction LR</c> as a statement anywhere in a line, so the white space in such a phrase is entity codes too.
    /// </summary>
    public static string Escape(string label)
    {
        var escaped = new StringBuilder(label.Length);
        foreach (var rune in label.EnumerateRunes())
        {
            if (Rune.IsControl(rune) || rune.Value is '#' or ';' or ':' or '"' or '{' or '}' or '<' or '%' or '[' or ']' or '\\' or '&')
            {
                escaped.Append('#').Append(rune.Value).Append(';');
            }
            else
            {
                escaped.Append(rune.ToString());
            }
        }
        return DirectionPhrase().Replace(
            escaped.ToString(), m => m.Groups[1].Value + string.Concat(m.Groups[2].Value.Select(c => $"#{(int)c};")) + m.Groups[3].Value);
    }

    [GeneratedRegex(@"(direction)(\s+)(tb|bt|lr|rl)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DirectionPhrase();

    private sealed class Chart
    {
        private readonly AgentTopology _topology;
        private readonly Dictionary<string, string?> _parentOf;
        private readonly Dictionary<string, string?> _groupOf = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _ids = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _groupIds = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Scope> _scopes = new(StringComparer.Ordinal);
        private readonly Scope _root = new();

        public Chart(AgentTopology topology)
        {
            _topology = topology;
            _parentOf = topology.Groups.ToDictionary(g => g.Id, g => g.Parent, StringComparer.Ordinal);
            foreach (var group in topology.Groups)
            {
                _scopes[group.Id] = new Scope();
            }
            foreach (var position in topology.Positions)
            {
                _groupOf[position.Id] = position.Group;
            }
            foreach (var point in topology.Points)
            {
                _groupOf[point.Id] = point.Group;
            }
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // A group can have the id of a position, as a step "search" beside a fragment used as "search" does.
            foreach (var position in topology.Positions)
            {
                _ids[position.Id] = Unique(position.Id, taken);
            }
            foreach (var group in topology.Groups)
            {
                _groupIds[group.Id] = Unique(group.Id, taken);
            }
            foreach (var point in topology.Points)
            {
                _ids[point.Id] = Unique(point.Id, taken);
            }
        }

        /// <summary>Adds the start of the chart, the edge from the outermost start to <paramref name="start"/>.</summary>
        public void Enter(string start)
        {
            var into = Chain(start);
            ScopeOf(into, 0).Entries.Add($"[*] --> {Target(start, into, 0)}");
        }

        /// <summary>Adds <paramref name="edge"/>, in parts when it crosses the side of a group.</summary>
        public void Add(AgentTopologyEdge edge)
        {
            var label = edge.To == AgentTopology.Failed ? (edge.Label is null ? "fail" : $"{edge.Label}, fail") : edge.Label;
            var from = Chain(edge.From);
            var to = edge.To is AgentTopology.Completed or AgentTopology.Failed ? [] : Chain(edge.To);
            var shared = 0;
            while (shared < from.Count && shared < to.Count && from[shared] == to[shared])
            {
                shared++;
            }

            var source = _ids[edge.From];
            for (var depth = from.Count; depth > shared; depth--)
            {
                ScopeOf(from, depth).Edges.Add($"{source} --> [*]{Label(label)}");
                source = _groupIds[from[depth - 1]];
            }
            var target = edge.To is AgentTopology.Completed or AgentTopology.Failed ? "[*]" : Target(edge.To, to, shared);
            ScopeOf(from, shared).Edges.Add($"{source} --> {target}{Label(label)}");
        }

        /// <summary>
        /// Writes the states and edges of the group <paramref name="scope"/>, or of the chart when it is null.
        /// <paramref name="depth"/> is its indent: one more than the number of groups around its states.
        /// </summary>
        public void WriteScope(StringBuilder text, string? scope, int depth)
        {
            var indent = new string(' ', depth * 4);
            var lines = scope is null ? _root : _scopes[scope];
            var written = new HashSet<string>(StringComparer.Ordinal);
            foreach (var position in _topology.Positions)
            {
                var chain = Chain(position.Id);
                if (chain.Count < depth - 1 || (depth > 1 && chain[depth - 2] != scope))
                {
                    continue;
                }
                if (chain.Count == depth - 1)
                {
                    text.Append(indent).Append($"state \"{Escape(WithoutGroupPrefix(position.Id, position.Group) + Shows(position))}\" as {_ids[position.Id]}\n");
                }
                else if (written.Add(chain[depth - 1]))
                {
                    WriteGroup(text, _topology.Groups.First(g => g.Id == chain[depth - 1]), depth);
                }
            }
            foreach (var group in _topology.Groups.Where(g => g.Parent == scope && written.Add(g.Id)))
            {
                WriteGroup(text, group, depth);
            }
            foreach (var point in _topology.Points.Where(p => p.Group == scope))
            {
                text.Append(indent).Append($"state {_ids[point.Id]} {(point.Kind == AgentPointKind.Fork ? "<<fork>>" : "<<choice>>")}\n");
            }
            // Mermaid keeps the shape of a state's first mention, so each state is declared before any edge names it.
            foreach (var edge in lines.Entries.Distinct().Concat(lines.Edges.Distinct()))
            {
                text.Append(indent).Append(edge).Append('\n');
            }
        }

        private void WriteGroup(StringBuilder text, AgentTopologyGroup group, int depth)
        {
            var indent = new string(' ', depth * 4);
            var local = WithoutGroupPrefix(group.Id, group.Parent);
            var shows = group.Kind switch
            {
                AgentGroupKind.Include => $" (include {group.Name})",
                AgentGroupKind.Loop => " (loop)",
                _ => local == group.Name ? " (fragment)" : $" (fragment {group.Name})",
            };
            text.Append(indent).Append($"state \"{Escape(local + shows)}\" as {_groupIds[group.Id]} {{\n");
            WriteScope(text, group.Id, depth + 1);
            text.Append(indent).Append("}\n");
        }

        /// <summary>
        /// The target of an edge that enters <paramref name="id"/> from the group at <paramref name="shared"/> of
        /// <paramref name="chain"/>: <paramref name="id"/> itself, or the outermost group around it inside that one,
        /// with an entry in each group between.
        /// </summary>
        private string Target(string id, List<string> chain, int shared)
        {
            for (var depth = chain.Count; depth > shared; depth--)
            {
                _scopes[chain[depth - 1]].Entries.Add($"[*] --> {(depth == chain.Count ? _ids[id] : _groupIds[chain[depth]])}");
            }
            return chain.Count > shared ? _groupIds[chain[shared]] : _ids[id];
        }

        /// <summary>The groups around <paramref name="id"/>, outermost first.</summary>
        private List<string> Chain(string id)
        {
            var chain = new List<string>();
            for (var group = _groupOf.GetValueOrDefault(id); group is not null; group = _parentOf[group])
            {
                chain.Add(group);
            }
            chain.Reverse();
            return chain;
        }

        private Scope ScopeOf(List<string> chain, int depth) => depth == 0 ? _root : _scopes[chain[depth - 1]];

        private static string Label(string? label) => label is null ? "" : $" : {Escape(label)}";

        private string WithoutGroupPrefix(string id, string? group)
        {
            for (; group is not null; group = _parentOf[group])
            {
                if (id.StartsWith(group + PositionIds.Separator, StringComparison.Ordinal))
                {
                    return id[(group.Length + 1)..];
                }
            }
            return id;
        }

        private static string Shows(AgentTopologyPosition position) => position.Kind switch
        {
            AgentPositionKind.Wait => $" (wait for {position.TypeName})",
            AgentPositionKind.Propose => $" (propose {position.TypeName})",
            AgentPositionKind.Child => $" (child {position.TypeName})",
            AgentPositionKind.Join => " (join)",
            AgentPositionKind.Route => " (route)",
            _ => "",
        };

        private static string Unique(string id, HashSet<string> taken)
        {
            var name = new string([.. id.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_')]);
            if (name.Length == 0 || !char.IsAsciiLetter(name[0]))
            {
                name = "s_" + name;
            }
            // Mermaid names the [*] start and end of the chart, and of each group, by the group's id and _start or _end.
            if (Reserved.Contains(name) || name.EndsWith("_start", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith("_end", StringComparison.OrdinalIgnoreCase))
            {
                name += "_";
            }
            var unique = name;
            for (var n = 2; !taken.Add(unique); n++)
            {
                unique = $"{name}_{n}";
            }
            return unique;
        }
    }

    /// <summary>The lines of one group of the chart, or of the chart outside every group.</summary>
    private sealed class Scope
    {
        public List<string> Entries { get; } = [];

        public List<string> Edges { get; } = [];
    }
}
