using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace BackWave.SourceGenerators;

/// <summary>
/// Emits, for every [Agent] partial class, its IAgent implementation: the static definition with one
/// delegate per [AgentNode] method, a typed Next.&lt;Node&gt;(state) per node, FanOut, Delay,
/// Suspend.For&lt;TSignal&gt;, Effect(state, effect, then), StartChild(state, child, then), Complete(state), and
/// Fail(reason). Nodes resolve the agent from the attempt's service provider. For every [AgentSignal] partial record, emits its
/// IAgentSignal name, and for every [Effect] partial record, its IEffectContract name and required
/// capabilities. No reflection.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class AgentGenerator : IIncrementalGenerator
{
    private const string AgentAttributeName = "BackWave.Pro.Agents.AgentAttribute";
    private const string NodeAttributeName = "BackWave.Pro.Agents.AgentNodeAttribute";
    private const string SignalAttributeName = "BackWave.Pro.Agents.AgentSignalAttribute";
    private const string EffectAttributeName = "BackWave.Pro.Agents.EffectAttribute";
    private const int MaxSignalNameLength = 128;
    private const int MaxEffectNameLength = 128;
    private const string AgentsNamespace = "BackWave.Pro.Agents";

    private static readonly string[] ReservedSignalPrefixes = ["child:", "approval:"];

    private static readonly ImmutableHashSet<string> ReservedNames =
        ImmutableHashSet.Create("Next", "Complete", "Fail", "FanOut", "Delay", "Suspend", "Effect", "StartChild", "Definition", "Resolve");

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var agents = context.SyntaxProvider.ForAttributeWithMetadataName(
            AgentAttributeName,
            predicate: static (node, _) => node is ClassDeclarationSyntax or RecordDeclarationSyntax,
            transform: static (ctx, cancellationToken) => Parse(ctx, cancellationToken));

        context.RegisterSourceOutput(agents, static (spc, result) =>
        {
            foreach (var diagnostic in result.Diagnostics)
            {
                spc.ReportDiagnostic(diagnostic.ToDiagnostic());
            }
            if (result.Model is { } model)
            {
                spc.AddSource(model.HintName, Emit(model));
            }
        });

        var orphanNodes = context.SyntaxProvider.ForAttributeWithMetadataName(
            NodeAttributeName,
            predicate: static (_, _) => true,
            transform: static (ctx, _) => ctx.TargetSymbol.ContainingType.GetAttributes()
                .Any(a => a.AttributeClass?.ToDisplayString() == AgentAttributeName)
                ? null
                : DiagnosticInfo.Create(
                    AgentDiagnostics.NodeWithoutAgent,
                    LocationInfo.CreateFrom(ctx.TargetNode.GetLocation()),
                    ctx.TargetSymbol.Name))
            .Where(static diagnostic => diagnostic is not null);
        context.RegisterSourceOutput(orphanNodes, static (spc, diagnostic) => spc.ReportDiagnostic(diagnostic!.ToDiagnostic()));

        var signals = context.SyntaxProvider.ForAttributeWithMetadataName(
            SignalAttributeName,
            predicate: static (node, _) => node is ClassDeclarationSyntax or RecordDeclarationSyntax,
            transform: static (ctx, _) => ParseSignal(ctx));
        context.RegisterSourceOutput(signals, static (spc, result) =>
        {
            if (result.Diagnostic is { } diagnostic)
            {
                spc.ReportDiagnostic(diagnostic.ToDiagnostic());
            }
            if (result.Model is { } model)
            {
                spc.AddSource(model.HintName, EmitSignal(model));
            }
        });

        var effects = context.SyntaxProvider.ForAttributeWithMetadataName(
            EffectAttributeName,
            predicate: static (node, _) => node is ClassDeclarationSyntax or RecordDeclarationSyntax,
            transform: static (ctx, _) => ParseEffect(ctx));
        context.RegisterSourceOutput(effects, static (spc, result) =>
        {
            if (result.Diagnostic is { } diagnostic)
            {
                spc.ReportDiagnostic(diagnostic.ToDiagnostic());
            }
            if (result.Model is { } model)
            {
                spc.AddSource(model.HintName, EmitEffect(model));
            }
        });

        var signalModels = signals.Select(static (result, _) => result.Model).Where(static model => model is not null).Collect();
        context.RegisterSourceOutput(signalModels, static (spc, models) =>
        {
            foreach (var shared in models.GroupBy(model => model!.Name, StringComparer.Ordinal).Where(group => group.Count() > 1))
            {
                foreach (var model in shared)
                {
                    var others = string.Join(", ", shared.Where(other => other != model).Select(other => $"'{other!.TypeName}'"));
                    spc.ReportDiagnostic(DiagnosticInfo.Create(AgentDiagnostics.SharedSignalName, model!.Location, model.TypeName, model.Name, others)
                        .ToDiagnostic());
                }
            }
        });
    }

    private static SignalParseResult ParseSignal(GeneratorAttributeSyntaxContext context)
    {
        var type = (INamedTypeSymbol)context.TargetSymbol;
        var declaration = (TypeDeclarationSyntax)context.TargetNode;
        var attribute = context.Attributes[0];
        var name = attribute.ConstructorArguments.Length == 1 ? attribute.ConstructorArguments[0].Value as string : null;

        string? problem = null;
        if (declaration is not RecordDeclarationSyntax || type.IsValueType)
        {
            problem = "must be a record class";
        }
        else if (!declaration.Modifiers.Any(SyntaxKind.PartialKeyword))
        {
            problem = "must be partial, so the generator can add its signal name";
        }
        else if (type.IsGenericType || type.ContainingType is not null || type.IsAbstract)
        {
            problem = "must be a non-generic, non-nested, non-abstract record";
        }
        else if (string.IsNullOrEmpty(name) || name!.Length > MaxSignalNameLength)
        {
            problem = $"needs a signal name of 1 to {MaxSignalNameLength} characters, its stable identity in storage";
        }
        else if (ReservedSignalPrefixes.FirstOrDefault(prefix => name.StartsWith(prefix, StringComparison.Ordinal)) is { } reserved)
        {
            problem = $"needs a signal name that does not start with '{reserved}', which BackWave Agents reserves for its own signals";
        }
        if (problem is not null)
        {
            return new SignalParseResult(null, DiagnosticInfo.Create(
                AgentDiagnostics.InvalidAgentSignal, LocationInfo.CreateFrom(declaration.GetLocation()), type.Name, problem));
        }
        var ns = type.ContainingNamespace.IsGlobalNamespace ? null : type.ContainingNamespace.ToDisplayString();
        return new SignalParseResult(new SignalModel(ns, type.Name, name!, LocationInfo.CreateFrom(declaration.GetLocation())), null);
    }

    private static string EmitSignal(SignalModel model)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        if (model.Namespace is not null)
        {
            sb.AppendLine($"namespace {model.Namespace};");
        }
        sb.AppendLine();
        sb.AppendLine($"partial record {model.TypeName} : global::BackWave.Pro.Agents.IAgentSignal");
        sb.AppendLine("{");
        sb.AppendLine($"    static string global::BackWave.Pro.Agents.IAgentSignal.SignalName => {Literal(model.Name)};");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static EffectParseResult ParseEffect(GeneratorAttributeSyntaxContext context)
    {
        var type = (INamedTypeSymbol)context.TargetSymbol;
        var declaration = (TypeDeclarationSyntax)context.TargetNode;
        var attribute = context.Attributes[0];
        var name = attribute.ConstructorArguments.Length == 1 ? attribute.ConstructorArguments[0].Value as string : null;
        var requires = Strings(attribute, "Requires");
        var results = type.AllInterfaces.Where(i => i.ConstructedFrom.Name == "IEffect" && i.TypeArguments.Length == 1
            && i.ContainingNamespace?.ToDisplayString() == AgentsNamespace).ToList();

        string? problem = null;
        if (declaration is not RecordDeclarationSyntax || type.IsValueType)
        {
            problem = "must be a record class";
        }
        else if (!declaration.Modifiers.Any(SyntaxKind.PartialKeyword))
        {
            problem = "must be partial, so the generator can add its effect contract";
        }
        else if (type.IsGenericType || type.ContainingType is not null || type.IsAbstract)
        {
            problem = "must be a non-generic, non-nested, non-abstract record";
        }
        else if (results.Count != 1)
        {
            problem = $"must implement IEffect<TResult> once, for the result its dispatch returns; it implements it {results.Count} times";
        }
        else if (string.IsNullOrEmpty(name) || name!.Length > MaxEffectNameLength)
        {
            problem = $"needs an effect name of 1 to {MaxEffectNameLength} characters, its stable identity";
        }
        else if (requires.FirstOrDefault(capability => !IsCapability(capability)) is { } bad)
        {
            problem = $"requires capability '{bad}', which is not 1 to {MaxEffectNameLength} visible ASCII characters with no space";
        }
        if (problem is not null)
        {
            return new EffectParseResult(null, DiagnosticInfo.Create(
                AgentDiagnostics.InvalidEffect, LocationInfo.CreateFrom(declaration.GetLocation()), type.Name, problem));
        }
        var ns = type.ContainingNamespace.IsGlobalNamespace ? null : type.ContainingNamespace.ToDisplayString();
        return new EffectParseResult(new EffectModel(ns, type.Name, name!, requires), null);
    }

    private static string EmitEffect(EffectModel model)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        if (model.Namespace is not null)
        {
            sb.AppendLine($"namespace {model.Namespace};");
        }
        sb.AppendLine();
        sb.AppendLine($"partial record {model.TypeName} : global::BackWave.Pro.Agents.IEffectContract");
        sb.AppendLine("{");
        sb.AppendLine($"    static string global::BackWave.Pro.Agents.IEffectContract.EffectName => {Literal(model.Name)};");
        sb.AppendLine();
        sb.AppendLine("    static global::System.Collections.Generic.IReadOnlyList<string> global::BackWave.Pro.Agents.IEffectContract.RequiredCapabilities");
        sb.AppendLine($"        => {StringArray(model.Requires)};");
        sb.AppendLine("}");
        return sb.ToString();
    }

    /// <summary>The string array value of the attribute's named argument, empty when it is not set or is null.</summary>
    private static EquatableArray<string> Strings(AttributeData attribute, string argument)
    {
        var value = attribute.NamedArguments.FirstOrDefault(a => a.Key == argument).Value;
        return value is { Kind: TypedConstantKind.Array, IsNull: false }
            ? new EquatableArray<string>(value.Values.Select(v => v.Value as string ?? "").ToImmutableArray())
            : default;
    }

    /// <summary>True when <paramref name="value"/> can index a run: 1 to 128 visible ASCII characters with no space.</summary>
    private static bool IsCapability(string value)
        => value.Length is > 0 and <= MaxEffectNameLength && value.All(c => c is > ' ' and <= '~');

    private static string StringArray(EquatableArray<string> values)
        => values.Count == 0 ? "global::System.Array.Empty<string>()" : $"new string[] {{ {string.Join(", ", values.Select(Literal))} }}";

    private static AgentParseResult Parse(GeneratorAttributeSyntaxContext context, CancellationToken cancellationToken)
    {
        var type = (INamedTypeSymbol)context.TargetSymbol;
        var classLocation = LocationInfo.CreateFrom(context.TargetNode.GetLocation());
        var attribute = context.Attributes[0];
        var name = attribute.ConstructorArguments.Length == 1 ? attribute.ConstructorArguments[0].Value as string : null;
        var version = attribute.NamedArguments.FirstOrDefault(a => a.Key == "Version").Value.Value as int? ?? 1;
        var takesPartial = context.TargetNode is ClassDeclarationSyntax declaration && declaration.Modifiers.Any(SyntaxKind.PartialKeyword)
            && !type.IsGenericType && type.ContainingType is null && !type.IsStatic;
        var capabilities = Strings(attribute, "Requires");

        string? classProblem = null;
        if (context.TargetNode is RecordDeclarationSyntax)
        {
            classProblem = "must be a class, not a record";
        }
        else if (!((ClassDeclarationSyntax)context.TargetNode).Modifiers.Any(SyntaxKind.PartialKeyword))
        {
            classProblem = "must be partial, so the generator can add its definition";
        }
        else if (type.IsGenericType || type.ContainingType is not null || type.IsStatic || type.IsAbstract)
        {
            classProblem = "must be a non-generic, non-nested, non-static, non-abstract class";
        }
        else if (string.IsNullOrWhiteSpace(name))
        {
            classProblem = "needs a non-empty agent name, its stable identity in storage";
        }
        else if (version < 1)
        {
            classProblem = "needs a Version of 1 or more";
        }
        else if (capabilities.FirstOrDefault(capability => !IsCapability(capability)) is { } bad)
        {
            classProblem = $"requires capability '{bad}', which is not 1 to {MaxEffectNameLength} visible ASCII characters with no space";
        }
        if (classProblem is not null && !takesPartial)
        {
            return new AgentParseResult(null, Single(DiagnosticInfo.Create(AgentDiagnostics.InvalidAgentClass, classLocation, type.Name, classProblem)));
        }

        var diagnostics = new List<DiagnosticInfo>();
        var nodes = new List<AgentNodeModel>();
        var methods = new List<IMethodSymbol>();
        var routes = new List<string>();
        var taken = new List<string>();
        string? stateFqn = null;
        string? returnedState = null;
        var starts = new List<string>();
        var moves = new List<(string From, string Node, LocationInfo? Location)>();
        foreach (var member in type.GetMembers())
        {
            var location = LocationInfo.CreateFrom(member.Locations.FirstOrDefault() ?? Location.None);
            var nodeAttribute = member.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == NodeAttributeName);
            var kind = nodeAttribute is null ? "Member" : "[AgentNode] method";
            if (ReservedNames.Contains(member.Name))
            {
                diagnostics.Add(DiagnosticInfo.Create(AgentDiagnostics.InvalidAgentMember, location, kind, member.Name,
                    $"has a name the generator uses for its own members. Rename it from '{member.Name}'"));
                taken.Add(member.Name);
                continue;
            }
            if (nodeAttribute is null || member is not IMethodSymbol method)
            {
                continue;
            }
            if (!routes.Contains(method.Name))
            {
                routes.Add(method.Name);
            }
            returnedState ??= ReturnShape(method.ReturnType).State?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            var (node, problem) = ParseNode(method);
            if (node is not null && stateFqn is not null && node.StateFqn != stateFqn)
            {
                problem = $"takes state '{node.StateFqn}', but the agent's other nodes take '{stateFqn}'. Every node takes the same state type";
            }
            if (node is not null && nodes.Any(n => n.Name == node.Name))
            {
                problem = "has the name of another node. Node names are unique, so a node cannot be overloaded";
            }
            if (problem is not null)
            {
                diagnostics.Add(DiagnosticInfo.Create(AgentDiagnostics.InvalidAgentMember, location, kind, method.Name, problem));
                continue;
            }
            stateFqn = node!.StateFqn;
            var movedFrom = Strings(nodeAttribute, "MovedFrom").Distinct().ToImmutableArray();
            nodes.Add(node with { MovedFrom = new EquatableArray<string>(movedFrom) });
            methods.Add(method);
            moves.AddRange(movedFrom.Select(from => (from, node.Name, location)));
            if (nodeAttribute.NamedArguments.Any(a => a.Key == "Start" && a.Value.Value is true))
            {
                starts.Add(method.Name);
            }
        }

        for (var i = 0; i < moves.Count; i++)
        {
            var (from, node, location) = moves[i];
            var problem = string.IsNullOrWhiteSpace(from) ? "moves from an empty name. Each MovedFrom name is a node name an earlier version had"
                : nodes.Any(n => n.Name == from) ? $"moves from '{from}', which is a node of the agent. A node moves only from a name the agent no longer has"
                : moves.Take(i).FirstOrDefault(m => m.From == from) is { Node: { } other } ? $"moves from '{from}', which node '{other}' also moves from"
                : null;
            if (problem is not null)
            {
                diagnostics.Add(DiagnosticInfo.Create(AgentDiagnostics.InvalidAgentMember, location, "[AgentNode] method", node, problem));
            }
        }

        if (classProblem is not null)
        {
            diagnostics = [DiagnosticInfo.Create(AgentDiagnostics.InvalidAgentClass, classLocation, type.Name, classProblem)];
        }
        else if (diagnostics.Count == 0 && starts.Count != 1)
        {
            diagnostics.Add(DiagnosticInfo.Create(
                AgentDiagnostics.StartNode, classLocation, name!, starts.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }

        var ns = type.ContainingNamespace.IsGlobalNamespace ? null : type.ContainingNamespace.ToDisplayString();
        var definition = diagnostics.Count == 0
            ? new AgentDefinitionModel(name!, version, starts[0], new EquatableArray<AgentNodeModel>(nodes.ToImmutableArray()), capabilities,
                ProTakesEdges(context.SemanticModel.Compilation) ? ReadTopology(type, nodes, methods, starts[0], cancellationToken) : null)
            : null;
        var state = stateFqn ?? returnedState;
        var model = state is null
            ? null
            : new AgentModel(ns, type.Name, state, new EquatableArray<string>(routes.ToImmutableArray()),
                new EquatableArray<string>(taken.ToImmutableArray()), definition);
        return new AgentParseResult(model, new EquatableArray<DiagnosticInfo>(diagnostics.ToImmutableArray()));
    }

    private static bool ProTakesEdges(Compilation compilation)
        => compilation.GetTypeByMetadataName($"{AgentsNamespace}.AgentDefinition`1") is { } definition
           && definition.InstanceConstructors.Any(c => c.Parameters.Any(p => p.Name == "edgeCoverage"));

    private static AgentTopologyModel ReadTopology(
        INamedTypeSymbol type, List<AgentNodeModel> nodes, List<IMethodSymbol> methods, string start, CancellationToken cancellationToken)
    {
        var scanned = nodes.Select((node, i) => new AgentEdgeScan.Node(
            node.Name,
            (methods[i].PartialImplementationPart ?? methods[i]).DeclaringSyntaxReferences
                .Select(reference => reference.GetSyntax(cancellationToken))
                .OfType<MethodDeclarationSyntax>()
                .FirstOrDefault(declaration => declaration.Body is not null || declaration.ExpressionBody is not null),
            node.Return != NodeReturn.Direct,
            node.MovedFrom.Count > 0)).ToList();
        return AgentEdgeScan.Read(scanned, start, type.DeclaringSyntaxReferences.Select(reference => reference.GetSyntax(cancellationToken)), cancellationToken);
    }

    private static (AgentNodeModel? Node, string? Problem) ParseNode(IMethodSymbol method)
    {
        if (method.IsStatic || method.IsGenericMethod || method.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal))
        {
            return (null, "must be a public or internal, non-static, non-generic method");
        }

        var (returnKind, resultState) = ReturnShape(method.ReturnType);
        if (resultState is null)
        {
            return (null, "must return NodeResult<TState>, Task<NodeResult<TState>>, or ValueTask<NodeResult<TState>>");
        }

        var parameters = method.Parameters;
        var takesContext = parameters.Length == 2 && IsAgentsType(parameters[1].Type, "AgentContext");
        if (parameters.Length is not (1 or 2) || (parameters.Length == 2 && !takesContext))
        {
            return (null, "must take the state, and optionally an AgentContext after it");
        }
        if (!SymbolEqualityComparer.Default.Equals(parameters[0].Type, resultState))
        {
            return (null, $"takes '{parameters[0].Type.ToDisplayString()}' but returns NodeResult<{resultState.ToDisplayString()}>. A node takes the state type it returns");
        }

        return (new AgentNodeModel(method.Name, resultState.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), takesContext, returnKind), null);
    }

    private static (NodeReturn Kind, ITypeSymbol? State) ReturnShape(ITypeSymbol returnType)
    {
        if (returnType is not INamedTypeSymbol { TypeArguments.Length: 1 } named)
        {
            return (NodeReturn.Direct, null);
        }
        if (IsAgentsType(named, "NodeResult"))
        {
            return (NodeReturn.Direct, named.TypeArguments[0]);
        }
        var wrapper = named.ConstructedFrom.ToDisplayString();
        var kind = wrapper switch
        {
            "System.Threading.Tasks.Task<TResult>" => NodeReturn.Task,
            "System.Threading.Tasks.ValueTask<TResult>" => NodeReturn.ValueTask,
            _ => (NodeReturn?)null,
        };
        return kind is { } k && named.TypeArguments[0] is INamedTypeSymbol inner && IsAgentsType(inner, "NodeResult")
            ? (k, inner.TypeArguments[0])
            : (NodeReturn.Direct, null);
    }

    private static bool IsAgentsType(ITypeSymbol type, string name)
        => type.Name == name && type.ContainingNamespace?.ToDisplayString() == AgentsNamespace;

    private static EquatableArray<DiagnosticInfo> Single(DiagnosticInfo diagnostic)
        => new(ImmutableArray.Create(diagnostic));

    /// <summary>
    /// Emits the agent's definition and its routing helpers. An agent with an error gets only the helpers
    /// whose names are free, so each of its calls to them compiles and the generator's error stands alone.
    /// </summary>
    private static string Emit(AgentModel model)
    {
        var state = model.StateFqn;
        var result = $"global::BackWave.Pro.Agents.NodeResult<{state}>";
        var self = model.Namespace is null ? $"global::{model.ClassName}" : $"global::{model.Namespace}.{model.ClassName}";
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        if (model.Namespace is not null)
        {
            sb.AppendLine($"namespace {model.Namespace};");
        }
        sb.AppendLine();
        if (model.Definition is { } definition)
        {
            sb.AppendLine($"partial class {model.ClassName} : global::BackWave.Pro.Agents.IAgent<{state}>");
            sb.AppendLine("{");
            sb.AppendLine("    /// <inheritdoc cref=\"global::BackWave.Pro.Agents.IAgent.Definition\"/>");
            sb.AppendLine($"    public static global::BackWave.Pro.Agents.AgentDefinition Definition {{ get; }} =");
            sb.AppendLine($"        new global::BackWave.Pro.Agents.AgentDefinition<{state}>(");
            sb.AppendLine($"            {Literal(definition.Name)}, {definition.Version}, {Literal(definition.StartNode)},");
            sb.AppendLine($"            new global::System.Collections.Generic.Dictionary<string, global::BackWave.Pro.Agents.AgentNode<{state}>>");
            sb.AppendLine("            {");
            foreach (var node in definition.Nodes)
            {
                var call = $"Resolve(services).{node.Name}(state{(node.TakesContext ? ", context" : "")})";
                var body = node.Return == NodeReturn.ValueTask ? call : $"new global::System.Threading.Tasks.ValueTask<{result}>({call})";
                sb.AppendLine($"                [{Literal(node.Name)}] = static (services, state, context) => {body},");
            }
            sb.AppendLine("            },");
            var moved = definition.Nodes.SelectMany(n => n.MovedFrom.Select(from => $"[{Literal(from)}] = {Literal(n.Name)}")).ToList();
            List<List<string>> arguments = [[StringArray(definition.Capabilities)]];
            if (moved.Count > 0)
            {
                arguments.Add(["new global::System.Collections.Generic.Dictionary<string, string>", "{", .. moved.Select(move => $"    {move},"), "}"]);
            }
            if (definition.Topology is { } topology)
            {
                arguments.AddRange(TopologyArguments(topology));
            }
            for (var i = 0; i < arguments.Count; i++)
            {
                for (var line = 0; line < arguments[i].Count; line++)
                {
                    var end = line < arguments[i].Count - 1 ? "" : i < arguments.Count - 1 ? "," : ");";
                    sb.AppendLine($"            {arguments[i][line]}{end}");
                }
            }
            sb.AppendLine();
            sb.AppendLine($"    private static {self} Resolve(global::System.IServiceProvider services)");
            sb.AppendLine($"        => ({self}?)services.GetService(typeof({self}))");
            sb.AppendLine($"           ?? throw new global::System.InvalidOperationException({Literal($"Agent {model.ClassName} is not registered. Add it with UseAgents.")});");
            sb.AppendLine();
        }
        else
        {
            sb.AppendLine($"partial class {model.ClassName}");
            sb.AppendLine("{");
        }
        if (Free("Complete"))
        {
            sb.AppendLine($"    private static {result} Complete({state} state) => new {result}.Complete(state);");
            sb.AppendLine();
        }
        if (Free("Fail"))
        {
            sb.AppendLine($"    private static {result} Fail(string reason) => new {result}.Fail(reason);");
            sb.AppendLine();
        }
        if (Free("FanOut"))
        {
            sb.AppendLine($"    private static {result} FanOut({result} then, params (string Name, {result} Start)[] branches)");
            sb.AppendLine($"        => new {result}.FanOut(");
            sb.AppendLine($"            global::System.Linq.Enumerable.Select(branches ?? [], static b => (b.Name, (b.Start as {result}.Continue)!)),");
            sb.AppendLine($"            (then as {result}.Continue)!);");
            sb.AppendLine();
        }
        if (Free("Delay"))
        {
            sb.AppendLine($"    private static {result} Delay(global::System.TimeSpan delay, {result} then) => new {result}.Delay(delay, (then as {result}.Continue)!);");
            sb.AppendLine();
            sb.AppendLine($"    private static {result} Delay(global::System.DateTimeOffset until, {result} then) => new {result}.Delay(until, (then as {result}.Continue)!);");
            sb.AppendLine();
        }
        if (Free("Suspend"))
        {
            sb.AppendLine("    private static class Suspend");
            sb.AppendLine("    {");
            sb.AppendLine($"        public static {result} For<TSignal>({state} state, global::System.TimeSpan? timeout = null)");
            sb.AppendLine("            where TSignal : class, global::BackWave.Pro.Agents.IAgentSignal");
            sb.AppendLine($"            => {result}.Suspend.For<TSignal>(state, timeout);");
            sb.AppendLine("    }");
            sb.AppendLine();
        }
        if (Free("Effect"))
        {
            sb.AppendLine($"    private static {result} Effect<TEffect>({state} state, TEffect effect, global::System.Func<{state}, {result}> then)");
            sb.AppendLine("        where TEffect : class, global::BackWave.Pro.Agents.IEffectContract");
            sb.AppendLine($"        => {result}.Effect.Propose(effect, (then?.Invoke(state) as {result}.Continue)!);");
            sb.AppendLine();
            sb.AppendLine($"    private static {result} Effect({state} state, global::BackWave.Pro.Agents.Proposal proposal, global::System.Func<{state}, {result}> then)");
            sb.AppendLine($"        => {result}.Effect.Propose(proposal, (then?.Invoke(state) as {result}.Continue)!);");
            sb.AppendLine();
        }
        if (Free("StartChild"))
        {
            sb.AppendLine($"    private static {result} StartChild<TChild, TChildState>({state} state, TChildState child, global::System.Func<{state}, {result}> then, global::BackWave.Pro.Agents.ScopeAttributes? attributes = null)");
            sb.AppendLine("        where TChild : global::BackWave.Pro.Agents.IAgent<TChildState>");
            sb.AppendLine($"        => {result}.StartChild.Of<TChild, TChildState>(child, (then?.Invoke(state) as {result}.Continue)!, attributes);");
            sb.AppendLine();
        }
        if (Free("Next"))
        {
            sb.AppendLine("    private static class Next");
            sb.AppendLine("    {");
            foreach (var route in model.Routes)
            {
                sb.AppendLine($"        public static {result} {route}({state} state) => new {result}.Continue({Literal(route)}, state);");
            }
            sb.AppendLine("    }");
        }
        sb.AppendLine("}");
        return sb.ToString();

        bool Free(string helper) => !model.Taken.Contains(helper);
    }

    private static IEnumerable<List<string>> TopologyArguments(AgentTopologyModel topology)
    {
        const string agents = "global::BackWave.Pro.Agents";
        if (topology.Edges.Count > 0)
        {
            yield return
            [
                $"edges: new {agents}.AgentTopologyEdge[]", "{",
                .. topology.Edges.Select(edge =>
                {
                    var to = edge.To switch
                    {
                        AgentEdgeScan.Completed => $"{agents}.AgentTopology.Completed",
                        AgentEdgeScan.Failed => $"{agents}.AgentTopology.Failed",
                        _ => Literal(edge.To),
                    };
                    var label = edge.Label is null ? "" : $", Label = {Literal(edge.Label)}";
                    return $"    new() {{ From = {Literal(edge.From)}, To = {to}{label} }},";
                }),
                "}",
            ];
        }
        if (topology.Forks.Count > 0)
        {
            yield return
            [
                $"points: new {agents}.AgentTopologyPoint[]", "{",
                .. topology.Forks.Select(fork => $"    new() {{ Id = {Literal(fork)}, Kind = {agents}.AgentPointKind.Fork }},"),
                "}",
            ];
        }
        yield return [$"edgeCoverage: {agents}.AgentEdgeCoverage.{(topology.ReadsAll ? "Complete" : "Partial")}"];
    }

    private static string Literal(string value) => SymbolDisplay.FormatLiteral(value, quote: true);
}

internal enum NodeReturn
{
    Direct,
    Task,
    ValueTask,
}

internal sealed record AgentNodeModel(string Name, string StateFqn, bool TakesContext, NodeReturn Return, EquatableArray<string> MovedFrom = default);

internal sealed record AgentDefinitionModel(
    string Name, int Version, string StartNode, EquatableArray<AgentNodeModel> Nodes, EquatableArray<string> Capabilities, AgentTopologyModel? Topology);

/// <summary>
/// An agent class's routing helpers: its state type, the nodes <c>Next</c> routes to, and the helper
/// names its own members take, which the generator leaves out.
/// <see cref="Definition"/> is null when the class has an error.
/// </summary>
internal sealed record AgentModel(
    string? Namespace, string ClassName, string StateFqn, EquatableArray<string> Routes, EquatableArray<string> Taken,
    AgentDefinitionModel? Definition)
{
    public string HintName => $"{(Namespace is null ? "" : Namespace + ".")}{ClassName}.Agent.g.cs";
}

internal sealed record AgentParseResult(AgentModel? Model, EquatableArray<DiagnosticInfo> Diagnostics);

internal sealed record SignalModel(string? Namespace, string TypeName, string Name, LocationInfo? Location)
{
    public string HintName => $"{(Namespace is null ? "" : Namespace + ".")}{TypeName}.AgentSignal.g.cs";
}

internal sealed record SignalParseResult(SignalModel? Model, DiagnosticInfo? Diagnostic);

internal sealed record EffectModel(string? Namespace, string TypeName, string Name, EquatableArray<string> Requires)
{
    public string HintName => $"{(Namespace is null ? "" : Namespace + ".")}{TypeName}.Effect.g.cs";
}

internal sealed record EffectParseResult(EffectModel? Model, DiagnosticInfo? Diagnostic);
