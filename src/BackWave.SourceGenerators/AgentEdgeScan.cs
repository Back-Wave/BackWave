using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace BackWave.SourceGenerators;

internal static class AgentEdgeScan
{
    public const string Completed = "[complete]";
    public const string Failed = "[fail]";
    private const string ForkPrefix = "fan-out#";

    private static readonly HashSet<string> Helpers = new(StringComparer.Ordinal)
    {
        "Next", "Complete", "Fail", "Delay", "Suspend", "Effect", "StartChild", "FanOut",
    };

    public sealed record Node(string Name, MethodDeclarationSyntax? Declaration, bool ReturnsTask, bool IsMoveTarget);

    public static AgentTopologyModel Read(
        IReadOnlyList<Node> nodes, string start, IEnumerable<SyntaxNode> declarations, CancellationToken cancellationToken)
    {
        var names = new HashSet<string>(nodes.Select(n => n.Name), StringComparer.Ordinal);
        var scan = new Scan(names);
        foreach (var node in nodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            scan.ReadNode(node);
        }

        var branches = new HashSet<string>(scan.BranchStarts, StringComparer.Ordinal);
        var joins = new HashSet<string>(StringComparer.Ordinal);
        if (!scan.ReadsAll)
        {
            branches.UnionWith(names.Where(scan.EndsOnly));
            SweepFanOuts(declarations, names, scan.ReadFanOuts, branches, joins, cancellationToken);
        }
        var plain = new HashSet<string>(
            nodes.Where(n => n.Name == start || n.IsMoveTarget || !branches.Contains(n.Name)).Select(n => n.Name), StringComparer.Ordinal);
        plain.UnionWith(joins);
        FollowTheRun(plain, scan, names);
        branches.ExceptWith(plain);
        var forks = scan.Forks.Where(f => !branches.Contains(scan.ForkOwners[f])).ToImmutableArray();
        var edges = scan.Edges
            .Where(e => !branches.Contains(e.From) && (!scan.ForkOwners.ContainsKey(e.From) || forks.Contains(e.From)))
            .Concat(scan.BranchEnds.Where(end => forks.Contains(end.Fork)).Select(end => end.Edge))
            .Distinct()
            .ToImmutableArray();
        return new AgentTopologyModel(new EquatableArray<AgentEdgeModel>(edges), new EquatableArray<string>(forks), scan.ReadsAll);
    }

    private static void FollowTheRun(HashSet<string> plain, Scan scan, HashSet<string> nodes)
    {
        var from = scan.Edges.ToLookup(e => e.From, e => e.To, StringComparer.Ordinal);
        var pending = new Stack<string>(plain);
        while (pending.Count > 0)
        {
            foreach (var to in from[pending.Pop()])
            {
                foreach (var next in scan.Joins.TryGetValue(to, out var joins) ? joins : [to])
                {
                    if (nodes.Contains(next) && plain.Add(next))
                    {
                        pending.Push(next);
                    }
                }
            }
        }
    }

    private static void SweepFanOuts(
        IEnumerable<SyntaxNode> declarations, HashSet<string> nodes, HashSet<ArgumentListSyntax> read, HashSet<string> branches,
        HashSet<string> joins, CancellationToken cancellationToken)
    {
        foreach (var call in declarations.SelectMany(d => d.DescendantNodes()).OfType<InvocationExpressionSyntax>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (call.Expression is not IdentifierNameSyntax { Identifier.ValueText: "FanOut" } || read.Contains(call.ArgumentList))
            {
                continue;
            }
            var then = call.ArgumentList.Arguments.FirstOrDefault(a => a.NameColon?.Name.Identifier.ValueText == "then")
                ?? call.ArgumentList.Arguments.FirstOrDefault();
            foreach (var arg in call.ArgumentList.Arguments)
            {
                foreach (var target in arg.DescendantNodes().OfType<MemberAccessExpressionSyntax>())
                {
                    if (target is { Expression: IdentifierNameSyntax { Identifier.ValueText: "Next" }, Name: IdentifierNameSyntax next } && nodes.Contains(next.Identifier.ValueText))
                    {
                        (arg == then ? joins : branches).Add(next.Identifier.ValueText);
                    }
                }
            }
        }
    }

    public static string Describe(TimeSpan span)
    {
        foreach (var (unit, ticks) in new[]
                 {
                     ("day", TimeSpan.TicksPerDay), ("hour", TimeSpan.TicksPerHour), ("minute", TimeSpan.TicksPerMinute),
                     ("second", TimeSpan.TicksPerSecond), ("millisecond", TimeSpan.TicksPerMillisecond),
                 })
        {
            if (span.Ticks % ticks == 0 && span.Ticks != 0)
            {
                var count = span.Ticks / ticks;
                return count is 1 or -1 ? $"{count} {unit}" : $"{count} {unit}s";
            }
        }
        return span == TimeSpan.Zero ? "0 seconds" : span.ToString("c", CultureInfo.InvariantCulture);
    }

    private sealed class Scan(HashSet<string> nodes)
    {
        private string _node = "";

        public List<AgentEdgeModel> Edges { get; } = [];

        public List<(string Fork, AgentEdgeModel Edge)> BranchEnds { get; } = [];

        public List<string> BranchStarts { get; } = [];

        public List<string> Forks { get; } = [];

        public Dictionary<string, IReadOnlyList<string>> Joins { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, string> ForkOwners { get; } = new(StringComparer.Ordinal);

        public HashSet<ArgumentListSyntax> ReadFanOuts { get; } = [];

        public bool ReadsAll { get; private set; } = true;

        public bool EndsOnly(string node) => Edges.All(e => e.From != node || e.To is Completed or Failed);

        public void ReadNode(Node node)
        {
            _node = node.Name;
            var declaration = node.Declaration;
            if (declaration?.DescendantNodes().Any(HidesAHelper) == true)
            {
                ReadsAll = false;
            }
            var wrapped = node.ReturnsTask && declaration?.Modifiers.Any(SyntaxKind.AsyncKeyword) != true;
            if (declaration?.ExpressionBody is { } arrow)
            {
                Result(arrow.Expression, wrapped);
            }
            else if (declaration?.Body is { } body)
            {
                foreach (var returned in body.DescendantNodes(OutsideLambdasAndLocalFunctions).OfType<ReturnStatementSyntax>())
                {
                    Result(returned.Expression, wrapped);
                }
            }
            else
            {
                ReadsAll = false;
            }
        }

        private void Result(ExpressionSyntax? expression, bool wrapped)
        {
            switch (Strip(expression))
            {
                case ConditionalExpressionSyntax conditional:
                    Result(conditional.WhenTrue, wrapped);
                    Result(conditional.WhenFalse, wrapped);
                    return;
                case SwitchExpressionSyntax choice:
                    foreach (var arm in choice.Arms)
                    {
                        Result(arm.Expression, wrapped);
                    }
                    return;
                case ThrowExpressionSyntax:
                    return;
                case { } inner when wrapped:
                    if (Unwrapped(inner) is { } result)
                    {
                        Result(result, wrapped: false);
                        return;
                    }
                    break;
                case InvocationExpressionSyntax call when TryReadHelper(call):
                    return;
            }
            ReadsAll = false;
        }

        private static ExpressionSyntax? Unwrapped(ExpressionSyntax expression) => expression switch
        {
            InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "FromResult" } access, ArgumentList.Arguments: { Count: 1 } args }
                when LastName(access.Expression) is "Task" or "ValueTask" => args[0].Expression,
            ImplicitObjectCreationExpressionSyntax { ArgumentList.Arguments: { Count: 1 } args } => args[0].Expression,
            ObjectCreationExpressionSyntax { ArgumentList.Arguments: { Count: 1 } args } creation when LastName(creation.Type) == "ValueTask" => args[0].Expression,
            _ => null,
        };

        private bool TryReadHelper(InvocationExpressionSyntax call)
        {
            var args = call.ArgumentList;
            switch (call.Expression)
            {
                case MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: "Next" }, Name: IdentifierNameSyntax target }
                    when nodes.Contains(target.Identifier.ValueText):
                    Edge(target.Identifier.ValueText, null);
                    return true;
                case IdentifierNameSyntax { Identifier.ValueText: "Complete" }:
                    Edge(Completed, null);
                    return true;
                case IdentifierNameSyntax { Identifier.ValueText: "Fail" }:
                    Edge(Failed, null);
                    return true;
                case IdentifierNameSyntax { Identifier.ValueText: "Delay" }:
                    return Then(Continues(Arg(args, "then", 1)), DelayLabel(Arg(args, "delay", 0) ?? Arg(args, "until", 0)));
                case MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: "Suspend" }, Name: GenericNameSyntax { Identifier.ValueText: "For", TypeArgumentList.Arguments: { Count: 1 } signal } }:
                    Edge(_node, TypeName(signal[0]));
                    if (Arg(args, "timeout", 1) is { } timeout && !NoTimeout(timeout))
                    {
                        Edge(_node, Span(timeout) is { } wait ? $"after {Describe(wait)}" : "timeout");
                    }
                    return true;
                case SimpleNameSyntax { Identifier.ValueText: "Effect" } effect:
                    return Then(ThenTargets(Arg(args, "then", 2)), EffectLabel(effect, Arg(args, "effect", 1) ?? Arg(args, "proposal", 1)));
                case GenericNameSyntax { Identifier.ValueText: "StartChild", TypeArgumentList.Arguments: { Count: 2 } types }:
                    return Then(ThenTargets(Arg(args, "then", 2)), $"child {TypeName(types[0])}");
                case IdentifierNameSyntax { Identifier.ValueText: "FanOut" }:
                    return TryReadFanOut(args);
                default:
                    return false;
            }
        }

        private bool Then(IReadOnlyList<string>? targets, string label)
        {
            if (targets is null)
            {
                return false;
            }
            foreach (var target in targets)
            {
                Edge(target, label);
            }
            return true;
        }

        private bool TryReadFanOut(ArgumentListSyntax args)
        {
            var join = Continues(Arg(args, "then", 0));
            var branches = new List<(string? Name, IReadOnlyList<string> Starts)>();
            var thenIsNamed = args.Arguments.Any(a => a.NameColon?.Name.Identifier.ValueText == "then");
            foreach (var arg in args.Arguments.Where(a => a.NameColon is null).Skip(thenIsNamed ? 0 : 1))
            {
                if (Strip(arg.Expression) is not TupleExpressionSyntax { Arguments: { Count: 2 } branch } || Continues(branch[1].Expression) is not { } starts)
                {
                    return false;
                }
                branches.Add((Constant(branch[0].Expression) as string, starts));
            }
            if (join is null || branches.Count == 0 || args.Arguments.Any(a => a.NameColon is { } named && named.Name.Identifier.ValueText != "then"))
            {
                return false;
            }
            var fork = $"{ForkPrefix}{Forks.Count + 1}";
            Forks.Add(fork);
            Joins[fork] = join;
            ForkOwners[fork] = _node;
            ReadFanOuts.Add(args);
            Edge(fork, null);
            foreach (var (name, starts) in branches)
            {
                foreach (var start in starts)
                {
                    Edges.Add(new AgentEdgeModel(fork, start, name));
                    BranchStarts.Add(start);
                    BranchEnds.AddRange(join.Select(to => (fork, new AgentEdgeModel(start, to, null))));
                }
            }
            return true;
        }

        private void Edge(string to, string? label) => Edges.Add(new AgentEdgeModel(_node, to, label));

        private IReadOnlyList<string>? ThenTargets(ExpressionSyntax? then) => Strip(then) switch
        {
            MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: "Next" }, Name: IdentifierNameSyntax target }
                when nodes.Contains(target.Identifier.ValueText) => [target.Identifier.ValueText],
            LambdaExpressionSyntax { ExpressionBody: { } body } => Continues(body),
            _ => null,
        };

        private IReadOnlyList<string>? Continues(ExpressionSyntax? expression)
        {
            switch (Strip(expression))
            {
                case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: "Next" }, Name: IdentifierNameSyntax target } }
                    when nodes.Contains(target.Identifier.ValueText):
                    return [target.Identifier.ValueText];
                case ConditionalExpressionSyntax conditional:
                    return Continues(conditional.WhenTrue) is { } first && Continues(conditional.WhenFalse) is { } second ? [.. first, .. second] : null;
                case SwitchExpressionSyntax choice:
                    var targets = new List<string>();
                    foreach (var arm in choice.Arms.Where(a => Strip(a.Expression) is not ThrowExpressionSyntax))
                    {
                        if (Continues(arm.Expression) is not { } more)
                        {
                            return null;
                        }
                        targets.AddRange(more);
                    }
                    return targets;
                default:
                    return null;
            }
        }

        private static string DelayLabel(ExpressionSyntax? delay) => Span(delay) is { } span ? $"delay {Describe(span)}" : "delay";

        private static string EffectLabel(SimpleNameSyntax helper, ExpressionSyntax? effect)
        {
            var type = helper is GenericNameSyntax { TypeArgumentList.Arguments: { Count: 1 } named } ? TypeName(named[0])
                : Strip(effect) is ObjectCreationExpressionSyntax creation ? TypeName(creation.Type)
                : null;
            return type is null or "Proposal" ? "propose" : $"propose {type}";
        }

        private static bool HidesAHelper(SyntaxNode node) => node switch
        {
            LocalFunctionStatementSyntax function => Helpers.Contains(function.Identifier.ValueText),
            VariableDeclaratorSyntax variable => Helpers.Contains(variable.Identifier.ValueText),
            ParameterSyntax parameter => Helpers.Contains(parameter.Identifier.ValueText),
            SingleVariableDesignationSyntax designation => Helpers.Contains(designation.Identifier.ValueText),
            ForEachStatementSyntax loop => Helpers.Contains(loop.Identifier.ValueText),
            CatchDeclarationSyntax caught => Helpers.Contains(caught.Identifier.ValueText),
            _ => false,
        };

        private static bool OutsideLambdasAndLocalFunctions(SyntaxNode node) => node is not (ExpressionSyntax or LocalFunctionStatementSyntax);

        private static TimeSpan? Span(ExpressionSyntax? expression)
        {
            try
            {
                return ConstantSpan(expression);
            }
            catch (Exception e) when (e is ArgumentException or OverflowException)
            {
                return null;
            }
        }

        private static TimeSpan? ConstantSpan(ExpressionSyntax? expression)
        {
            switch (Strip(expression))
            {
                case MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Zero" } zero when LastName(zero.Expression) == "TimeSpan":
                    return TimeSpan.Zero;
                case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access, ArgumentList.Arguments: { Count: 1 } args }
                    when LastName(access.Expression) == "TimeSpan" && Number(args[0].Expression) is { } value:
                    return access.Name.Identifier.ValueText switch
                    {
                        "FromDays" => TimeSpan.FromDays(value),
                        "FromHours" => TimeSpan.FromHours(value),
                        "FromMinutes" => TimeSpan.FromMinutes(value),
                        "FromSeconds" => TimeSpan.FromSeconds(value),
                        "FromMilliseconds" => TimeSpan.FromMilliseconds(value),
                        _ => null,
                    };
                case BaseObjectCreationExpressionSyntax { ArgumentList.Arguments: { Count: >= 3 and <= 5 } parts } creation
                    when creation is ImplicitObjectCreationExpressionSyntax || (creation is ObjectCreationExpressionSyntax typed && LastName(typed.Type) == "TimeSpan"):
                    var ints = parts.Select(p => Constant(p.Expression)).OfType<int>().ToList();
                    if (ints.Count != parts.Count)
                    {
                        return null;
                    }
                    return ints.Count switch
                    {
                        3 => new TimeSpan(ints[0], ints[1], ints[2]),
                        4 => new TimeSpan(ints[0], ints[1], ints[2], ints[3]),
                        _ => new TimeSpan(ints[0], ints[1], ints[2], ints[3], ints[4]),
                    };
                default:
                    return null;
            }
        }

        private static double? Number(ExpressionSyntax expression) => Constant(expression) switch
        {
            int i => i,
            long l => l,
            double d => d,
            float f => f,
            _ => null,
        };

        private static object? Constant(ExpressionSyntax expression) => Strip(expression) switch
        {
            LiteralExpressionSyntax literal => literal.Token.Value,
            PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.UnaryMinusExpression, Operand: LiteralExpressionSyntax literal } => literal.Token.Value switch
            {
                int i => -i,
                long l => -l,
                double d => -d,
                float f => -f,
                _ => null,
            },
            _ => null,
        };

        private static string TypeName(TypeSyntax type) => LastName(type) ?? type.ToString();

        private static string? LastName(ExpressionSyntax expression) => expression switch
        {
            SimpleNameSyntax simple => simple.Identifier.ValueText,
            QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
            MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
            AliasQualifiedNameSyntax alias => alias.Name.Identifier.ValueText,
            _ => null,
        };

        private static bool NoTimeout(ExpressionSyntax timeout) => Strip(timeout) switch
        {
            LiteralExpressionSyntax { RawKind: (int)SyntaxKind.NullLiteralExpression or (int)SyntaxKind.DefaultLiteralExpression } => true,
            DefaultExpressionSyntax { Type: NullableTypeSyntax } => true,
            CastExpressionSyntax { Type: NullableTypeSyntax } cast => NoTimeout(cast.Expression),
            _ => false,
        };

        private static ExpressionSyntax? Strip(ExpressionSyntax? expression)
        {
            while (true)
            {
                switch (expression)
                {
                    case ParenthesizedExpressionSyntax parenthesized:
                        expression = parenthesized.Expression;
                        break;
                    case PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression } suppressed:
                        expression = suppressed.Operand;
                        break;
                    default:
                        return expression;
                }
            }
        }

        private static ExpressionSyntax? Arg(ArgumentListSyntax args, string name, int position)
            => args.Arguments.FirstOrDefault(a => a.NameColon?.Name.Identifier.ValueText == name)?.Expression
               ?? (position < args.Arguments.Count && args.Arguments[position].NameColon is null ? args.Arguments[position].Expression : null);
    }
}

internal sealed record AgentEdgeModel(string From, string To, string? Label);

internal sealed record AgentTopologyModel(EquatableArray<AgentEdgeModel> Edges, EquatableArray<string> Forks, bool ReadsAll);
