using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace BackWave.SourceGenerators;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class RoutePurityAnalyzer : DiagnosticAnalyzer
{
    private const string RouteAttributeName = "BackWave.Pro.Agents.AgentRouteAttribute";
    private const string PureAttributeName = "BackWave.Pro.Agents.AgentPureAttribute";

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
    [
        AgentDiagnostics.RouteCaptures,
        AgentDiagnostics.RouteReadsChange,
        AgentDiagnostics.RouteWrites,
        AgentDiagnostics.RouteBlocks,
        AgentDiagnostics.RouteCallsUnknown,
    ];

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(start =>
        {
            if (start.Compilation.GetTypeByMetadataName(RouteAttributeName) is not { } routeAttribute)
            {
                return;
            }
            var checker = new RouteChecker(
                start.Compilation, routeAttribute, start.Compilation.GetTypeByMetadataName(PureAttributeName));
            start.RegisterOperationAction(checker.AnalyzeCall, OperationKind.Invocation, OperationKind.ObjectCreation);
        });
    }
}

internal sealed record RouteFinding(
    DiagnosticDescriptor Rule,
    Location ReportAt,
    Location BrokeAt,
    ImmutableArray<string> Via,
    ImmutableArray<string> Args)
{
    public static RouteFinding At(DiagnosticDescriptor rule, IOperation operation, params string[] args)
    {
        var location = operation.Syntax.GetLocation();
        return new RouteFinding(rule, location, location, [], [.. args]);
    }

    public RouteFinding Through(string helper, Location site) =>
        this with { ReportAt = site, Via = Via.Insert(0, helper) };

    public Diagnostic ToDiagnostic() => Diagnostic.Create(
        Rule,
        ReportAt,
        additionalLocations: Via.IsEmpty ? null : new[] { BrokeAt },
        messageArgs: [Via.IsEmpty ? "" : " through " + string.Join(" > ", Via), .. Args]);
}

internal sealed record RouteFrame(IMethodSymbol? Root, bool IsClosure, bool OwnsThis, int Depth, ImmutableStack<ISymbol> Stack, BodyWalk Walk)
{
    public static RouteFrame ForRoute(IMethodSymbol? root) =>
        new(root, IsClosure: true, OwnsThis: false, Depth: 0, ImmutableStack<ISymbol>.Empty, new BodyWalk());

    public bool Owns(ISymbol local)
    {
        if (!IsClosure)
        {
            return true;
        }
        for (var scope = local.ContainingSymbol; scope is not null; scope = scope.ContainingSymbol)
        {
            if (SymbolEqualityComparer.Default.Equals(scope, Root))
            {
                return true;
            }
        }
        return false;
    }
}

internal sealed class BodyWalk
{
    public bool DependsOnCallPath { get; set; }
}

internal sealed class RouteChecker
{
    private const int MaxDepth = 4;

    private const string CaptureFix = "Write the value into the state in a node, then read it here";
    private const string StaticFix = "Make it a const or a static readonly field of an immutable type, or write the value into the state in a node";
    private const string CompiledFix = "Call it in a node and store the result in the state, or call it from a method marked [AgentPure] if it is pure";
    private const string StaticConstructorFix = "Give it an initializer where it is declared, because the analyzer does not read a static constructor";
    private const string DepthFix = "Mark a method on the path [AgentPure] if it is pure, or call it in a node and store the result in the state";

    private static readonly SymbolDisplayFormat Short = new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameOnly,
        genericsOptions: SymbolDisplayGenericsOptions.None,
        memberOptions: SymbolDisplayMemberOptions.IncludeContainingType);

    private readonly System.Lazy<ILookup<IMethodSymbol, IMethodSymbol>> overrides;

    public RouteChecker(Compilation compilation, INamedTypeSymbol routeAttribute, INamedTypeSymbol? pureAttribute)
    {
        this.compilation = compilation;
        this.routeAttribute = routeAttribute;
        this.pureAttribute = pureAttribute;
        overrides = new(IndexOverrides);
    }

    private readonly Compilation compilation;
    private readonly INamedTypeSymbol routeAttribute;
    private readonly INamedTypeSymbol? pureAttribute;

    private readonly ConcurrentDictionary<IAssemblySymbol, bool> canDeclareRoutes = new(SymbolEqualityComparer.Default);

    private readonly ConcurrentDictionary<(ISymbol Member, int Depth), ImmutableArray<RouteFinding>> findingsByBody = new(BodyKeyComparer.Instance);

    public void AnalyzeCall(OperationAnalysisContext context)
    {
        var (method, arguments) = context.Operation switch
        {
            IInvocationOperation invocation => (invocation.TargetMethod, invocation.Arguments),
            IObjectCreationOperation { Constructor: { } constructor } creation => (constructor, creation.Arguments),
            _ => (null, ImmutableArray<IArgumentOperation>.Empty),
        };
        if (method is null || !MayTakeRoutes(method))
        {
            return;
        }
        foreach (var argument in arguments)
        {
            if (argument.ArgumentKind != ArgumentKind.DefaultValue && argument.Parameter is { } parameter && IsRoute(parameter))
            {
                foreach (var finding in CheckRoute(argument.Value))
                {
                    context.ReportDiagnostic(finding.ToDiagnostic());
                }
            }
        }
    }

    private bool MayTakeRoutes(IMethodSymbol method)
    {
        var assembly = method.ContainingAssembly;
        return assembly is not null && HasDelegateParameter(method) && canDeclareRoutes.GetOrAdd(assembly, a =>
            SymbolEqualityComparer.Default.Equals(a, compilation.Assembly)
            || SymbolEqualityComparer.Default.Equals(a, routeAttribute.ContainingAssembly)
            || a.Modules.Any(m => m.ReferencedAssemblySymbols.Contains(routeAttribute.ContainingAssembly, SymbolEqualityComparer.Default)));
    }

    private static bool IsReassigned(IOperation use, IParameterSymbol parameter)
    {
        var root = use;
        while (root.Parent is not null)
        {
            root = root.Parent;
        }
        return root.Descendants().Any(operation => operation switch
        {
            IAssignmentOperation { Target: IParameterReferenceOperation target } => SymbolEqualityComparer.Default.Equals(target.Parameter, parameter),
            IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out, Value: IParameterReferenceOperation passed } =>
                SymbolEqualityComparer.Default.Equals(passed.Parameter, parameter),
            _ => false,
        });
    }

    private static bool HasDelegateParameter(IMethodSymbol method)
    {
        foreach (var parameter in method.Parameters)
        {
            if (parameter.Type.TypeKind == TypeKind.Delegate)
            {
                return true;
            }
        }
        return false;
    }

    private bool IsRoute(IParameterSymbol parameter) =>
        parameter.OriginalDefinition.GetAttributes().Any(a => SymbolEqualityComparer.Default.Equals(a.AttributeClass, routeAttribute));

    private List<RouteFinding> CheckRoute(IOperation value)
    {
        var findings = new List<RouteFinding>();
        while (value is IConversionOperation { OperatorMethod: null } or IDelegateCreationOperation)
        {
            value = value is IConversionOperation conversion ? conversion.Operand : ((IDelegateCreationOperation)value).Target;
        }
        switch (value)
        {
            case IAnonymousFunctionOperation function:
                Walk(function.Body, RouteFrame.ForRoute(function.Symbol), findings);
                break;
            case IMethodReferenceOperation reference:
                var frame = RouteFrame.ForRoute(null);
                var receiverCaptures = reference.Instance is { } instance
                    && !IsLocalFunctionReceiver(reference, instance)
                    && Walk(instance, frame, findings);
                if (!receiverCaptures)
                {
                    CheckCall(reference.Method, reference, frame, findings);
                }
                break;
            case ILiteralOperation or IDefaultValueOperation when value.ConstantValue is { HasValue: true, Value: null }:
                break;
            case IParameterReferenceOperation { Parameter: var parameter } when IsRoute(parameter) && !IsReassigned(value, parameter):
                // A wrapper that passes on its own route parameter: the analyzer checks the wrapper's callers.
                break;
            default:
                findings.Add(RouteFinding.At(
                    AgentDiagnostics.RouteCallsUnknown, value, value.Syntax.ToString(),
                    "is a delegate value the analyzer cannot read", "Pass a lambda or a method group"));
                break;
        }
        return findings;
    }

    private bool Walk(IOperation operation, RouteFrame frame, List<RouteFinding> findings)
    {
        if (operation is ILocalFunctionOperation)
        {
            return false;
        }
        var broke = false;
        foreach (var child in operation.ChildOperations)
        {
            if (!IsLocalFunctionReceiver(operation, child))
            {
                broke |= Walk(child, frame, findings);
            }
        }
        return broke || Check(operation, frame, findings);
    }

    private bool Check(IOperation operation, RouteFrame frame, List<RouteFinding> findings)
    {
        switch (operation)
        {
            case ILocalReferenceOperation { Local: var local } when !local.IsConst && !frame.Owns(local):
                return Add(findings, RouteFinding.At(AgentDiagnostics.RouteCaptures, operation, local.Name, CaptureFix));

            case IParameterReferenceOperation { Parameter: var parameter } when !frame.Owns(parameter):
                return Add(findings, RouteFinding.At(AgentDiagnostics.RouteCaptures, operation, parameter.Name, CaptureFix));

            case IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } when frame.IsClosure:
                return Add(findings, RouteFinding.At(AgentDiagnostics.RouteCaptures, operation, "this", CaptureFix));

            case IFieldReferenceOperation field:
                return CheckField(field, frame, findings);

            case IPropertyReferenceOperation property:
                return CheckProperty(property, frame, findings);

            case IEventAssignmentOperation assignment:
                return Add(findings, RouteFinding.At(
                    AgentDiagnostics.RouteWrites, operation,
                    assignment.EventReference is IEventReferenceOperation e ? Label(e.Event) : assignment.EventReference.Syntax.ToString()));

            case IAssignmentOperation or IIncrementOrDecrementOperation:
                return CheckWrite(operation, frame, findings);

            case IArgumentOperation { Parameter.RefKind: RefKind.Out or RefKind.Ref } argument
                when Written(argument.Value, frame) is { } written:
                return Add(findings, RouteFinding.At(AgentDiagnostics.RouteWrites, operation, written));

            case IInvocationOperation invocation:
                if (invocation.TargetMethod.MethodKind == MethodKind.DelegateInvoke
                    || invocation.Instance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ImplicitReceiver })
                {
                    return false;
                }
                return CheckCall(invocation.TargetMethod, operation, frame, findings);

            case IObjectCreationOperation { Constructor: { } constructor }:
                return CheckCall(constructor, operation, frame, findings);

            case IMethodReferenceOperation reference:
                return CheckCall(reference.Method, operation, frame, findings);

            case IBinaryOperation { OperatorMethod: { } method }:
                return CheckCall(method, operation, frame, findings);

            case IUnaryOperation { OperatorMethod: { } method }:
                return CheckCall(method, operation, frame, findings);

            case IConversionOperation { OperatorMethod: { } method }:
                return CheckCall(method, operation, frame, findings);

            case ILockOperation:
                return Add(findings, RouteFinding.At(AgentDiagnostics.RouteBlocks, operation, "lock"));

            case IDynamicInvocationOperation or IDynamicMemberReferenceOperation or IDynamicIndexerAccessOperation or IDynamicObjectCreationOperation:
                return Add(findings, RouteFinding.At(
                    AgentDiagnostics.RouteCallsUnknown, operation, operation.Syntax.ToString(), "is bound at run time", CompiledFix));

            case IFunctionPointerInvocationOperation:
                return Add(findings, RouteFinding.At(
                    AgentDiagnostics.RouteCallsUnknown, operation, operation.Syntax.ToString(), "is a function pointer", CompiledFix));

            default:
                return false;
        }
    }

    private bool CheckField(IFieldReferenceOperation reference, RouteFrame frame, List<RouteFinding> findings)
    {
        var field = reference.Field.OriginalDefinition;
        if (CheckTables(RouteApis.Classify(field), field, reference, findings) is { } broke)
        {
            return broke;
        }
        if (!field.IsStatic || field.IsConst)
        {
            return false;
        }
        if (!field.IsReadOnly || !RouteApis.IsImmutable(field.Type))
        {
            return Add(findings, RouteFinding.At(AgentDiagnostics.RouteCaptures, reference, Label(field), StaticFix));
        }
        return InSource(field) && CheckInitializer(field, Initializer(field), reference, frame, findings);
    }

    private bool CheckProperty(IPropertyReferenceOperation reference, RouteFrame frame, List<RouteFinding> findings)
    {
        var property = reference.Property.OriginalDefinition;
        if (CheckTables(RouteApis.Classify(property), property, reference, findings) is { } broke)
        {
            return broke;
        }
        if (!InSource(property) || property.ContainingType.IsAnonymousType)
        {
            return false;
        }
        if (property.IsStatic && IsAutoProperty(property))
        {
            if (property.SetMethod is not null || !RouteApis.IsImmutable(property.Type))
            {
                return Add(findings, RouteFinding.At(AgentDiagnostics.RouteCaptures, reference, Label(property), StaticFix));
            }
            return CheckInitializer(property, Initializer(property), reference, frame, findings);
        }
        var accessor = reference.Parent is ISimpleAssignmentOperation assignment && assignment.Target == reference
            ? (IsBuilding(reference.Instance, frame) ? property.SetMethod : null)
            : property.GetMethod;
        return accessor is not null && CheckCall(accessor, reference, frame, findings);
    }

    private bool CheckWrite(IOperation operation, RouteFrame frame, List<RouteFinding> findings)
    {
        var target = operation is IAssignmentOperation assignment
            ? assignment.Target
            : ((IIncrementOrDecrementOperation)operation).Target;
        var targets = target is ITupleOperation tuple ? Flatten(tuple) : [target];
        foreach (var each in targets)
        {
            if (Written(each, frame) is { } written)
            {
                return Add(findings, RouteFinding.At(AgentDiagnostics.RouteWrites, operation, written));
            }
        }
        var method = operation switch
        {
            ICompoundAssignmentOperation compound => compound.OperatorMethod,
            IIncrementOrDecrementOperation increment => increment.OperatorMethod,
            _ => null,
        };
        return method is not null && CheckCall(method, operation, frame, findings);
    }

    /// <returns>What a write to <paramref name="target"/> changes, or null when it changes only the route's own locals or a new object.</returns>
    private static string? Written(IOperation target, RouteFrame frame) => target switch
    {
        IMemberReferenceOperation member when !IsBuilding(member.Instance, frame) => Label(member.Member),
        IArrayElementReferenceOperation => "an array element",
        IInlineArrayAccessOperation => "an inline array element",
        IDynamicMemberReferenceOperation or IDynamicIndexerAccessOperation => target.Syntax.ToString(),
        IImplicitIndexerReferenceOperation { IndexerSymbol: var indexer } => Label(indexer),
        _ => null,
    };

    private bool CheckCall(IMethodSymbol method, IOperation site, RouteFrame frame, List<RouteFinding> findings)
    {
        var definition = method.ReducedFrom ?? method.OriginalDefinition;
        definition = definition.PartialImplementationPart ?? definition;
        var api = RouteApis.Classify(definition);
        if (CheckTables(api, definition, site, findings) is { } broke)
        {
            return broke;
        }
        if (pureAttribute is not null
            && definition.GetAttributes().Any(a => SymbolEqualityComparer.Default.Equals(a.AttributeClass, pureAttribute)))
        {
            return false;
        }
        if (!InSource(definition))
        {
            if (definition.MethodKind == MethodKind.Constructor || api.Kind == RouteApiKind.Pure)
            {
                return false;
            }
            return Add(findings, RouteFinding.At(
                AgentDiagnostics.RouteCallsUnknown, site, Label(definition),
                "has no source in this compilation and is not a known pure API", CompiledFix));
        }
        if (frame.Stack.Any(walking => SymbolEqualityComparer.Default.Equals(walking, definition)))
        {
            frame.Walk.DependsOnCallPath = true;
            return false;
        }
        if (definition.ContainingType?.IsAnonymousType == true
            || (definition.IsImplicitlyDeclared && definition.MethodKind != MethodKind.Constructor))
        {
            return false;
        }
        var targets = DispatchesVirtually(site) ? Dispatch(definition) : [definition];
        if (targets.IsEmpty)
        {
            return Add(findings, RouteFinding.At(
                AgentDiagnostics.RouteCallsUnknown, site, Label(definition), "has no body the analyzer can read", CompiledFix));
        }
        var anyBroke = false;
        foreach (var target in targets)
        {
            anyBroke |= CheckBody(target, site, frame, findings);
        }
        return anyBroke;
    }

    private bool CheckBody(IMethodSymbol method, IOperation site, RouteFrame frame, List<RouteFinding> findings)
    {
        if (frame.Stack.Any(walking => SymbolEqualityComparer.Default.Equals(walking, method)))
        {
            frame.Walk.DependsOnCallPath = true;
            return false;
        }
        var body = Body(method);
        if (body.IsEmpty)
        {
            if (method.MethodKind == MethodKind.Constructor || IsAccessor(method))
            {
                return false;
            }
            return Add(findings, RouteFinding.At(
                AgentDiagnostics.RouteCallsUnknown, site, Label(method), "has no body the analyzer can read", CompiledFix));
        }
        if (frame.Depth >= MaxDepth)
        {
            frame.Walk.DependsOnCallPath = true;
            return Add(findings, RouteFinding.At(
                AgentDiagnostics.RouteCallsUnknown, site, Label(method), "is more than four calls deep", DepthFix));
        }
        var found = method.MethodKind == MethodKind.LocalFunction
            ? WalkAll(body, CalleeFrame(method, frame), frame).Findings
            : Cached(method, frame, () => WalkAll(body, CalleeFrame(method, frame), frame));
        return Through(found, Label(method), site, findings);
    }

    // A base call, a constructor, an operator, or a static member runs the one body it names.
    private static bool DispatchesVirtually(IOperation site) => site switch
    {
        IInvocationOperation invocation => invocation.IsVirtual,
        IMethodReferenceOperation reference => reference.IsVirtual,
        IPropertyReferenceOperation { Instance: { } instance } => instance.Syntax is not BaseExpressionSyntax,
        _ => false,
    };

    /// <summary>
    /// The bodies a call can run: the method's own, unless it is abstract, and every override or interface
    /// implementation in this compilation. Empty for an abstract member that nothing here implements.
    /// </summary>
    private ImmutableArray<IMethodSymbol> Dispatch(IMethodSymbol method)
    {
        if (!method.IsVirtual && !method.IsAbstract && !method.IsOverride)
        {
            return [method];
        }
        var targets = new List<IMethodSymbol>();
        var seen = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        var pending = new Stack<IMethodSymbol>([method]);
        while (pending.Count > 0)
        {
            var next = pending.Pop();
            if (!seen.Add(next))
            {
                continue;
            }
            // A record's compiler-written override has no body to read, and is pure.
            if (!next.IsAbstract && !next.IsImplicitlyDeclared)
            {
                targets.Add(next);
            }
            foreach (var implementation in overrides.Value[next])
            {
                pending.Push(implementation);
            }
        }
        return [.. targets];
    }

    /// <summary>Each virtual, abstract, or interface method of this compilation, to the methods here that override or implement it.</summary>
    private ILookup<IMethodSymbol, IMethodSymbol> IndexOverrides()
    {
        var pairs = new List<(IMethodSymbol Member, IMethodSymbol Implementation)>();
        foreach (var type in Types(compilation.Assembly.GlobalNamespace))
        {
            foreach (var method in type.GetMembers().OfType<IMethodSymbol>())
            {
                if (method.OverriddenMethod is { } overridden && InSource(overridden))
                {
                    pairs.Add((overridden.OriginalDefinition, method));
                }
            }
            foreach (var contract in type.AllInterfaces.Where(InSource))
            {
                foreach (var member in contract.GetMembers().OfType<IMethodSymbol>())
                {
                    if (type.FindImplementationForInterfaceMember(member) is IMethodSymbol implementation
                        && InSource(implementation))
                    {
                        pairs.Add((member.OriginalDefinition, implementation.OriginalDefinition));
                    }
                }
            }
        }
        return pairs.ToLookup(p => p.Member, p => p.Implementation, MethodComparer.Instance);
    }

    private static IEnumerable<INamedTypeSymbol> Types(INamespaceOrTypeSymbol container)
    {
        foreach (var member in container.GetMembers())
        {
            if (member is INamedTypeSymbol type)
            {
                yield return type;
            }
            if (member is INamespaceOrTypeSymbol inner)
            {
                foreach (var nested in Types(inner))
                {
                    yield return nested;
                }
            }
        }
    }

    private ImmutableArray<RouteFinding> Cached(ISymbol member, RouteFrame caller, System.Func<(ImmutableArray<RouteFinding> Findings, bool Complete)> walk)
    {
        var key = (member, caller.Depth + 1);
        if (findingsByBody.TryGetValue(key, out var cached))
        {
            return cached;
        }
        var (findings, complete) = walk();
        if (complete)
        {
            findingsByBody.TryAdd(key, findings);
        }
        return findings;
    }

    private static bool Through(ImmutableArray<RouteFinding> found, string helper, IOperation site, List<RouteFinding> findings)
    {
        var location = site.Syntax.GetLocation();
        findings.AddRange(found.Select(f => f.Through(helper, location)));
        return !found.IsEmpty;
    }

    private static RouteFrame CalleeFrame(IMethodSymbol callee, RouteFrame caller)
    {
        var stack = caller.Stack.Push(callee);
        var depth = caller.Depth + 1;
        var walk = new BodyWalk();
        if (callee.MethodKind == MethodKind.LocalFunction && (!caller.IsClosure || (caller.Root is not null && caller.Owns(callee))))
        {
            return caller with { Depth = depth, Stack = stack, Walk = walk };
        }
        if (callee.MethodKind == MethodKind.LocalFunction)
        {
            return new RouteFrame(callee, IsClosure: true, OwnsThis: false, depth, stack, walk);
        }
        var builds = callee.MethodKind is MethodKind.Constructor or MethodKind.PropertySet;
        return new RouteFrame(callee, IsClosure: false, OwnsThis: builds, depth, stack, walk);
    }

    private (ImmutableArray<RouteFinding> Findings, bool Complete) WalkAll(ImmutableArray<IOperation> body, RouteFrame frame, RouteFrame caller)
    {
        var findings = new List<RouteFinding>();
        foreach (var operation in body)
        {
            Walk(operation, frame, findings);
        }
        if (frame.Walk.DependsOnCallPath)
        {
            caller.Walk.DependsOnCallPath = true;
        }
        return ([.. findings], !frame.Walk.DependsOnCallPath);
    }

    private bool CheckInitializer(ISymbol member, IOperation? initializer, IOperation site, RouteFrame frame, List<RouteFinding> findings)
    {
        if (initializer is null)
        {
            return Add(findings, RouteFinding.At(AgentDiagnostics.RouteCaptures, site, Label(member), StaticConstructorFix));
        }
        if (frame.Depth >= MaxDepth)
        {
            frame.Walk.DependsOnCallPath = true;
            return Add(findings, RouteFinding.At(
                AgentDiagnostics.RouteCallsUnknown, site, Label(member), "is more than four calls deep", DepthFix));
        }
        var found = Cached(member, frame, () => WalkAll(
            [initializer],
            new RouteFrame(null, IsClosure: false, OwnsThis: false, frame.Depth + 1, frame.Stack, new BodyWalk()),
            frame));
        return Through(found, Label(member), site, findings);
    }

    private static bool? CheckTables(RouteApi api, ISymbol member, IOperation site, List<RouteFinding> findings) =>
        api.Kind switch
        {
            RouteApiKind.SourceOfChange => Add(findings, RouteFinding.At(
                AgentDiagnostics.RouteReadsChange, site, api.Source!.Name, Label(member), api.Source.Fix)),
            RouteApiKind.Blocks => Add(findings, RouteFinding.At(AgentDiagnostics.RouteBlocks, site, Label(member))),
            RouteApiKind.Mutates when member is IMethodSymbol => Add(findings, RouteFinding.At(AgentDiagnostics.RouteWrites, site, Label(member))),
            _ => null,
        };

    private ImmutableArray<IOperation> Body(IMethodSymbol method)
    {
        var body = ImmutableArray.CreateBuilder<IOperation>();
        var chainsToThis = false;
        foreach (var reference in method.DeclaringSyntaxReferences)
        {
            var syntax = reference.GetSyntax();
            var hasBody = syntax switch
            {
                BaseMethodDeclarationSyntax declaration => declaration.Body is not null || declaration.ExpressionBody is not null,
                AccessorDeclarationSyntax accessor => accessor.Body is not null || accessor.ExpressionBody is not null,
                LocalFunctionStatementSyntax local => local.Body is not null || local.ExpressionBody is not null,
                ArrowExpressionClauseSyntax => true,
                _ => false,
            };
            chainsToThis |= syntax is ConstructorDeclarationSyntax { Initializer: { } chained } && chained.ThisOrBaseKeyword.IsKind(SyntaxKind.ThisKeyword);
            if (hasBody && Operation(syntax) is { } operation)
            {
                body.Add(operation is ILocalFunctionOperation { Body: { } local } ? local : operation);
            }
        }
        if (method.MethodKind == MethodKind.Constructor && !chainsToThis)
        {
            foreach (var member in method.ContainingType.GetMembers())
            {
                if (!member.IsStatic && Initializer(member) is { } initializer)
                {
                    body.Add(initializer);
                }
            }
        }
        return body.ToImmutable();
    }

    private IOperation? Initializer(ISymbol member)
    {
        foreach (var reference in member.DeclaringSyntaxReferences)
        {
            var initializer = reference.GetSyntax() switch
            {
                VariableDeclaratorSyntax variable => variable.Initializer,
                PropertyDeclarationSyntax property => property.Initializer,
                _ => null,
            };
            if (initializer is not null)
            {
                return Operation(initializer);
            }
        }
        return null;
    }

// RS1030 guards against a model that shares no data, but the analyzer driver's caching semantic model
// provider hands back the shared model for this compilation.
#pragma warning disable RS1030
    private IOperation? Operation(SyntaxNode syntax) =>
        compilation.GetSemanticModel(syntax.SyntaxTree).GetOperation(syntax);
#pragma warning restore RS1030

    private bool InSource(ISymbol symbol) =>
        SymbolEqualityComparer.Default.Equals(symbol.ContainingAssembly, compilation.Assembly)
        && (!symbol.DeclaringSyntaxReferences.IsEmpty || symbol is IMethodSymbol { MethodKind: MethodKind.Constructor });

    private static bool IsAutoProperty(IPropertySymbol property) =>
        property.DeclaringSyntaxReferences.All(r => r.GetSyntax() is PropertyDeclarationSyntax
        {
            ExpressionBody: null,
            AccessorList: { } accessors,
        } && accessors.Accessors.All(a => a.Body is null && a.ExpressionBody is null));

    private static bool IsAccessor(IMethodSymbol method) =>
        method.MethodKind is MethodKind.PropertyGet or MethodKind.PropertySet;

    private static bool IsBuilding(IOperation? receiver, RouteFrame frame) => receiver is IInstanceReferenceOperation reference
        && (reference.ReferenceKind == InstanceReferenceKind.ImplicitReceiver
            || (frame.OwnsThis && reference.ReferenceKind == InstanceReferenceKind.ContainingTypeInstance));

    // Roslyn gives a method group of a local function in an instance method an implicit `this` receiver
    // whether or not the function uses `this`; the walk of its body finds what it really captures.
    private static bool IsLocalFunctionReceiver(IOperation operation, IOperation child) => operation switch
    {
        IMethodReferenceOperation { Method.MethodKind: MethodKind.LocalFunction } reference => reference.Instance == child,
        _ => false,
    };

    private static IEnumerable<IOperation> Flatten(ITupleOperation tuple) =>
        tuple.Elements.SelectMany(e => e is ITupleOperation inner ? Flatten(inner) : [e]);

    private static bool Add(List<RouteFinding> findings, RouteFinding finding)
    {
        findings.Add(finding);
        return true;
    }

    private static string Label(ISymbol symbol) => symbol switch
    {
        IMethodSymbol { MethodKind: MethodKind.Constructor } constructor => "new " + constructor.ContainingType.Name,
        IMethodSymbol { MethodKind: MethodKind.LocalFunction } local => local.Name,
        IMethodSymbol { AssociatedSymbol: { } associated } => Label(associated),
        _ => symbol.ToDisplayString(Short),
    };

    private sealed class MethodComparer : IEqualityComparer<IMethodSymbol>
    {
        public static readonly MethodComparer Instance = new();

        public bool Equals(IMethodSymbol? x, IMethodSymbol? y) => SymbolEqualityComparer.Default.Equals(x, y);

        public int GetHashCode(IMethodSymbol method) => SymbolEqualityComparer.Default.GetHashCode(method);
    }

    private sealed class BodyKeyComparer : IEqualityComparer<(ISymbol Member, int Depth)>
    {
        public static readonly BodyKeyComparer Instance = new();

        public bool Equals((ISymbol Member, int Depth) x, (ISymbol Member, int Depth) y) =>
            x.Depth == y.Depth && SymbolEqualityComparer.Default.Equals(x.Member, y.Member);

        public int GetHashCode((ISymbol Member, int Depth) key) =>
            (SymbolEqualityComparer.Default.GetHashCode(key.Member) * 31) + key.Depth;
    }
}
