using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.CompilerServices;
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

/// <summary>The parameters of the walked methods whose arguments are objects that the route made.</summary>
internal readonly struct OwnedParameters : System.IEquatable<OwnedParameters>
{
    private static readonly ImmutableHashSet<IParameterSymbol> Empty = ImmutableHashSet.Create<IParameterSymbol>(SymbolEqualityComparer.Default);

    private readonly ImmutableHashSet<IParameterSymbol>? parameters;

    private OwnedParameters(ImmutableHashSet<IParameterSymbol> parameters) => this.parameters = parameters;

    public static OwnedParameters None => default;

    private ImmutableHashSet<IParameterSymbol> Parameters => parameters ?? Empty;

    public OwnedParameters With(IParameterSymbol parameter) => new(Parameters.Add(parameter.OriginalDefinition));

    public OwnedParameters Union(OwnedParameters other) => new(Parameters.Union(other.Parameters));

    public bool Contains(IParameterSymbol parameter) => Parameters.Contains(parameter.OriginalDefinition);

    public bool Equals(OwnedParameters other) => Parameters.SetEquals(other.Parameters);

    public override bool Equals(object? obj) => obj is OwnedParameters other && Equals(other);

    public override int GetHashCode() => Parameters.Aggregate(0, (hash, parameter) => hash ^ SymbolEqualityComparer.Default.GetHashCode(parameter));
}

internal sealed record RouteFrame(
    IMethodSymbol? Root, bool IsClosure, bool OwnsThis, int Depth, ImmutableStack<ISymbol> Stack, BodyWalk Walk,
    OwnedParameters OwnedParameters = default)
{
    public static RouteFrame ForRoute(IMethodSymbol? root) =>
        new(root, IsClosure: true, OwnsThis: false, Depth: 0, ImmutableStack<ISymbol>.Empty, new BodyWalk());

    public bool OwnsArgumentOf(IParameterSymbol parameter) => OwnedParameters.Contains(parameter);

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
    private const string InstanceCallFix = "Make the method static if it does not read the instance, or write the value into the state in a node, then read it here";
    private const string StaticFix = "Make it a const or a static readonly field of an immutable type, or write the value into the state in a node";
    private const string CompiledFix = "Call it in a node and store the result in the state, or call it from a method marked [AgentPure] if it is pure";
    private const string CompiledTypeFix = "Read it from a method marked [AgentPure] if its type is immutable, because the analyzer cannot see the private fields of a compiled type, or write the value into the state in a node";
    private const string StaticConstructorFix = "Set it only in an initializer where it is declared, because the analyzer does not read a static constructor";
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

    private readonly ConcurrentDictionary<(ISymbol Member, int Depth, bool OwnsThis, OwnedParameters Owned), ImmutableArray<RouteFinding>> findingsByBody = new(BodyKeyComparer.Instance);

    private readonly ConcurrentDictionary<IMethodSymbol, bool> markedPure = new(SymbolEqualityComparer.Default);

    private readonly ConditionalWeakTable<IOperation, Dictionary<ISymbol, int>> lastWrites = new();

    private readonly ConcurrentDictionary<ISymbol, bool> holdsOnlyItsNewInitializer = new(SymbolEqualityComparer.Default);

    private static readonly ImmutableHashSet<ISymbol> NothingResolving = ImmutableHashSet.Create<ISymbol>(SymbolEqualityComparer.Default);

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

    private bool IsReassigned(IOperation use, IParameterSymbol parameter) => LastWrite(use, parameter) is not null;

    /// <returns>Where the last write to <paramref name="variable"/> in the body around <paramref name="use"/> starts, or null.</returns>
    private int? LastWrite(IOperation use, ISymbol variable)
    {
        var root = use;
        while (root.Parent is not null)
        {
            root = root.Parent;
        }
        return lastWrites.GetValue(root, LastWrites).TryGetValue(variable, out var last) ? last : null;
    }

    private static Dictionary<ISymbol, int> LastWrites(IOperation root)
    {
        var writes = new Dictionary<ISymbol, int>(SymbolEqualityComparer.Default);
        foreach (var operation in root.Descendants())
        {
            ISymbol? variable = operation switch
            {
                ILocalReferenceOperation reference => reference.Local,
                IParameterReferenceOperation reference => reference.Parameter,
                _ => null,
            };
            if (variable is not null && IsWriteTarget(operation))
            {
                var start = operation.Syntax.SpanStart;
                writes[variable] = writes.TryGetValue(variable, out var last) && last > start ? last : start;
            }
        }
        return writes;
    }

    private static bool IsWriteTarget(IOperation reference)
    {
        var target = reference;
        while (target.Parent is ITupleOperation tuple)
        {
            target = tuple;
        }
        return target.Parent switch
        {
            IAssignmentOperation assignment => assignment.Target == target || assignment is ISimpleAssignmentOperation { IsRef: true },
            IIncrementOrDecrementOperation increment => increment.Target == target,
            IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } => true,
            IVariableInitializerOperation { Parent: IVariableDeclaratorOperation { Symbol.IsRef: true } } => true,
            _ => false,
        };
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
                Walk(reference, RouteFrame.ForRoute(null), findings);
                break;
            case ILiteralOperation or IDefaultValueOperation when value.ConstantValue is { HasValue: true, Value: null }:
                break;
            case IParameterReferenceOperation passed when IsCheckedAtTheCaller(passed):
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
        if (operation is ILocalFunctionOperation || operation.ConstantValue.HasValue)
        {
            return false;
        }
        var first = findings.Count;
        var broke = false;
        foreach (var child in operation.ChildOperations)
        {
            if (!IsLocalFunctionReceiver(operation, child))
            {
                broke |= Walk(child, frame, findings);
            }
        }
        if (!broke)
        {
            return Check(operation, frame, findings);
        }
        if (OnlyUnknownCallsSince(findings, first))
        {
            CheckAroundAnUnknownCall(operation, frame, findings);
        }
        return true;
    }

    private static bool OnlyUnknownCallsSince(List<RouteFinding> findings, int first)
    {
        for (var i = first; i < findings.Count; i++)
        {
            if (findings[i].Rule != AgentDiagnostics.RouteCallsUnknown)
            {
                return false;
            }
        }
        return true;
    }

    // An expression around a call that the analyzer cannot see is still checked, so that a suppressed BW0031 does
    // not hide a write or a source of change around it. Its own BW0031 is left out: moving the call into a node
    // takes the expression around it too.
    private void CheckAroundAnUnknownCall(IOperation operation, RouteFrame frame, List<RouteFinding> findings)
    {
        var own = new List<RouteFinding>();
        Check(operation, frame, own);
        findings.AddRange(own.Where(finding => finding.Rule != AgentDiagnostics.RouteCallsUnknown || !finding.Via.IsEmpty));
    }

    private bool Check(IOperation operation, RouteFrame frame, List<RouteFinding> findings)
    {
        switch (operation)
        {
            case ILocalReferenceOperation { Local: var local } when !local.IsConst && !frame.Owns(local):
                return Add(findings, RouteFinding.At(AgentDiagnostics.RouteCaptures, operation, local.Name, CaptureFix));

            case IParameterReferenceOperation { Parameter: var parameter } reference when !frame.Owns(parameter) && !IsCheckedAtTheCaller(reference):
                return Add(findings, RouteFinding.At(AgentDiagnostics.RouteCaptures, operation, parameter.Name, CaptureFix));

            case IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } when frame.IsClosure:
                return Add(findings, RouteFinding.At(
                    AgentDiagnostics.RouteCaptures, operation, "this",
                    operation.Parent is IInvocationOperation or IMethodReferenceOperation ? InstanceCallFix : CaptureFix));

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
                // The Add of a compiled collection in a collection initializer changes only the new collection.
                if (invocation.TargetMethod.MethodKind == MethodKind.DelegateInvoke
                    || (invocation.Instance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ImplicitReceiver }
                        && !InSource(invocation.TargetMethod.OriginalDefinition)))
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
        var definition = reference.Field.OriginalDefinition;
        if (definition.IsConst)
        {
            return false;
        }
        if (CheckTables(RouteApis.Classify(definition), definition, reference, findings) is { } broke)
        {
            return broke;
        }
        if (!definition.IsStatic || (definition.IsReadOnly && RouteApis.IsImmutableCollection(definition.ContainingType)))
        {
            return false;
        }
        if (!definition.IsReadOnly || !HoldsAnImmutableValue(definition, reference.Field.Type))
        {
            return Add(findings, RouteFinding.At(
                AgentDiagnostics.RouteCaptures, reference, Label(definition),
                definition.IsReadOnly && HidesItsState(reference.Field.Type) ? CompiledTypeFix : StaticFix));
        }
        return InSource(definition) && CheckInitializer(definition, Initializer(definition), reference, frame, findings);
    }

    private bool CheckProperty(IPropertyReferenceOperation reference, RouteFrame frame, List<RouteFinding> findings)
    {
        var definition = reference.Property.OriginalDefinition;
        definition = definition.PartialImplementationPart ?? definition;
        var writes = reference.Parent is ISimpleAssignmentOperation assignment && assignment.Target == reference;
        if (!writes && definition.GetMethod is { } getter && IsMarkedPure(getter))
        {
            return false;
        }
        if (CheckTables(RouteApis.Classify(definition), definition, reference, findings) is { } broke)
        {
            return broke;
        }
        if (!InSource(definition) || definition.ContainingType.IsAnonymousType)
        {
            return false;
        }
        if (definition.IsStatic && IsAutoProperty(definition))
        {
            if (definition.SetMethod is not null || !HoldsAnImmutableValue(definition, reference.Property.Type))
            {
                return Add(findings, RouteFinding.At(
                    AgentDiagnostics.RouteCaptures, reference, Label(definition),
                    definition.SetMethod is null && HidesItsState(reference.Property.Type) ? CompiledTypeFix : StaticFix));
            }
            return CheckInitializer(definition, Initializer(definition), reference, frame, findings);
        }
        var accessor = writes
            ? (Owned(reference.Instance, frame) || WritesACopy(reference, frame) ? definition.SetMethod : null)
            : definition.GetMethod;
        return accessor is not null && CheckCall(accessor, reference, frame, findings);
    }

    private bool HidesItsState(ITypeSymbol type) => RouteApis.HidesItsState(type, compilation.Assembly);

    // A member typed as an interface or a base type holds the value that its initializer makes, as in
    // `static readonly IEqualityComparer<string> Names = StringComparer.Ordinal;`.
    private bool HoldsAnImmutableValue(ISymbol member, ITypeSymbol declared) =>
        RouteApis.IsImmutable(declared, compilation.Assembly)
        || (InSource(member)
            && Initializer(member) is ISymbolInitializerOperation { Value: IConversionOperation { OperatorMethod: null, Operand.Type: { } made } }
            && RouteApis.IsImmutable(made, compilation.Assembly));

    private static bool WritesACopy(IPropertyReferenceOperation reference, RouteFrame frame) =>
        !reference.Property.ReturnsByRef && reference.Instance is { } instance && HoldsACopy(instance, frame);

    private bool CheckWrite(IOperation operation, RouteFrame frame, List<RouteFinding> findings)
    {
        if (operation is ISimpleAssignmentOperation { IsRef: true })
        {
            return false;
        }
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
    private string? Written(IOperation target, RouteFrame frame) => OutermostStorage(target) switch
    {
        ILocalReferenceOperation { Local: { IsRef: true } local } => local.Name,
        IFieldReferenceOperation { Instance: { } instance } when HoldsACopy(instance, frame) => null,
        IPropertyReferenceOperation reference when WritesACopy(reference, frame) => null,
        IMemberReferenceOperation member when !Owned(member.Instance, frame) => Label(member.Member),
        IArrayElementReferenceOperation element when !Owned(element.ArrayReference, frame) => "an array element",
        IInlineArrayAccessOperation => "an inline array element",
        IDynamicMemberReferenceOperation dynamicMember => dynamicMember.Syntax.ToString(),
        IDynamicIndexerAccessOperation dynamicIndexer => dynamicIndexer.Syntax.ToString(),
        IImplicitIndexerReferenceOperation { Instance: var instance, IndexerSymbol: var indexer } when !Owned(instance, frame) => Label(indexer),
        _ => null,
    };

    /// <summary>The storage that a write to <paramref name="target"/> changes: a field of a struct is part of the field or array element that holds the struct.</summary>
    private static IOperation OutermostStorage(IOperation target)
    {
        while (target is IFieldReferenceOperation { Instance: IFieldReferenceOperation or IArrayElementReferenceOperation } nested
            && nested.Instance.Type?.IsValueType == true)
        {
            target = nested.Instance;
        }
        return target;
    }

    private bool CheckCall(IMethodSymbol method, IOperation site, RouteFrame frame, List<RouteFinding> findings)
    {
        var definition = method.ReducedFrom ?? method.OriginalDefinition;
        definition = definition.PartialImplementationPart ?? definition;
        if (IsMarkedPure(definition))
        {
            return false;
        }
        var api = RouteApis.Classify(definition, method.ContainingType);
        if (site is IInvocationOperation or IMethodReferenceOperation
            && (api.Kind == RouteApiKind.Mutates || (api.Kind == RouteApiKind.Pure && !InSource(definition))))
        {
            var written = WrittenBy(site, definition, api.Kind);
            if ((api.Kind == RouteApiKind.Mutates && written.IsEmpty) || written.LaterArgument || written.Objects.Any(each => !Owned(each, frame)))
            {
                return Add(findings, RouteFinding.At(AgentDiagnostics.RouteWrites, site, Label(definition)));
            }
            if (api.Kind == RouteApiKind.Mutates)
            {
                return false;
            }
        }
        if (CheckTables(api, definition, site, findings) is { } broke)
        {
            return broke;
        }
        if (IsCompilerWritten(definition))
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
        if (IsMarkedPure(method) || IsCompilerWritten(method))
        {
            return false;
        }
        if (frame.Stack.Any(walking => SymbolEqualityComparer.Default.Equals(walking, method)))
        {
            frame.Walk.DependsOnCallPath = true;
            return false;
        }
        var body = Body(method);
        var baseConstructor = ImplicitBaseConstructor(method);
        if (body.IsEmpty && baseConstructor is null)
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
        var receiver = site switch
        {
            IInvocationOperation invocation => invocation.Instance,
            IMethodReferenceOperation reference => reference.Instance,
            _ => null,
        };
        var ownsReceiver = receiver is not null
            && (Owned(receiver, frame) || (receiver.Type?.IsValueType == true && HoldsACopy(receiver, frame)));
        var callee = CalleeFrame(method, frame, ownsReceiver, OwnedArguments(site, method, frame));
        var found = method.MethodKind == MethodKind.LocalFunction
            ? WalkAll(body, callee, frame).Findings
            : Cached(method, callee, () => WalkAll(body, callee, frame, baseConstructor is null ? null : (baseConstructor, site)));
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
            if (!next.IsAbstract)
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
                        && SymbolEqualityComparer.Default.Equals(implementation.ContainingAssembly, compilation.Assembly))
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

    private ImmutableArray<RouteFinding> Cached(ISymbol member, RouteFrame callee, System.Func<(ImmutableArray<RouteFinding> Findings, bool Complete)> walk)
    {
        var key = (member, callee.Depth, callee.OwnsThis, callee.OwnedParameters);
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

    /// <returns>The parameters of <paramref name="callee"/> whose arguments at <paramref name="site"/> the route made.</returns>
    private OwnedParameters OwnedArguments(IOperation site, IMethodSymbol callee, RouteFrame frame)
    {
        if (site is IObjectCreationOperation { Constructor: { } called }
            && !SymbolEqualityComparer.Default.Equals(called.OriginalDefinition, callee.OriginalDefinition))
        {
            // The walk of a base constructor that the called constructor runs without arguments.
            return OwnedParameters.None;
        }
        if (site is IMethodReferenceOperation { Method.IsExtensionMethod: true, Instance: { } instance })
        {
            return callee.Parameters.Length > 0 && Owned(instance, frame) ? OwnedParameters.None.With(callee.Parameters[0]) : OwnedParameters.None;
        }
        var arguments = site switch
        {
            IInvocationOperation invocation => invocation.Arguments,
            IObjectCreationOperation creation => creation.Arguments,
            _ => ImmutableArray<IArgumentOperation>.Empty,
        };
        var owned = OwnedParameters.None;
        foreach (var argument in arguments)
        {
            // A virtual call runs an override whose parameters are not the called method's, so match by position.
            if (argument.Parameter is { RefKind: RefKind.None } parameter
                && parameter.Ordinal < callee.Parameters.Length
                && (!parameter.Type.IsValueType || RouteApis.IsBuffer(parameter.Type))
                && Owned(argument.Value, frame))
            {
                owned = owned.With(callee.Parameters[parameter.Ordinal]);
            }
        }
        return owned;
    }

    private static RouteFrame CalleeFrame(IMethodSymbol callee, RouteFrame caller, bool ownsReceiver, OwnedParameters ownedParameters)
    {
        var stack = caller.Stack.Push(callee);
        var depth = caller.Depth + 1;
        var walk = new BodyWalk();
        if (callee.MethodKind == MethodKind.LocalFunction && (!caller.IsClosure || (caller.Root is not null && caller.Owns(callee))))
        {
            return caller with { Depth = depth, Stack = stack, Walk = walk, OwnedParameters = caller.OwnedParameters.Union(ownedParameters) };
        }
        if (callee.MethodKind == MethodKind.LocalFunction)
        {
            return new RouteFrame(callee, IsClosure: true, OwnsThis: false, depth, stack, walk, ownedParameters);
        }
        var builds = ownsReceiver || callee.MethodKind is MethodKind.Constructor or MethodKind.PropertySet;
        return new RouteFrame(callee, IsClosure: false, OwnsThis: builds, depth, stack, walk, ownedParameters);
    }

    private (ImmutableArray<RouteFinding> Findings, bool Complete) WalkAll(
        ImmutableArray<IOperation> body, RouteFrame frame, RouteFrame caller, (IMethodSymbol Constructor, IOperation Site)? baseCall = null)
    {
        var findings = new List<RouteFinding>();
        foreach (var operation in body)
        {
            Walk(operation, frame, findings);
        }
        if (baseCall is var (constructor, site))
        {
            CheckCall(constructor, site, frame, findings);
        }
        if (frame.Walk.DependsOnCallPath)
        {
            caller.Walk.DependsOnCallPath = true;
        }
        return ([.. findings], !frame.Walk.DependsOnCallPath);
    }

    private bool CheckInitializer(ISymbol member, IOperation? initializer, IOperation site, RouteFrame frame, List<RouteFinding> findings)
    {
        if (IsSetInAStaticConstructor(member))
        {
            return Add(findings, RouteFinding.At(AgentDiagnostics.RouteCaptures, site, Label(member), StaticConstructorFix));
        }
        if (initializer is null)
        {
            // Nothing can assign it, so it holds its default value.
            return false;
        }
        if (frame.Depth >= MaxDepth)
        {
            frame.Walk.DependsOnCallPath = true;
            return Add(findings, RouteFinding.At(
                AgentDiagnostics.RouteCallsUnknown, site, Label(member), "is more than four calls deep", DepthFix));
        }
        var initializing = new RouteFrame(null, IsClosure: false, OwnsThis: false, frame.Depth + 1, frame.Stack, new BodyWalk());
        var found = Cached(member, initializing, () => WalkAll([initializer], initializing, frame));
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
                // The operation of a primary constructor holds its base call, when the base type takes arguments.
                TypeDeclarationSyntax { ParameterList: not null } => method.MethodKind == MethodKind.Constructor,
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

    /// <returns>
    /// The base constructor that <paramref name="constructor"/> runs without a call in any body: the one without
    /// arguments, for an implicit constructor or a primary constructor whose base type takes no arguments.
    /// </returns>
    private IMethodSymbol? ImplicitBaseConstructor(IMethodSymbol constructor)
    {
        if (constructor.MethodKind != MethodKind.Constructor
            || constructor.ContainingType.BaseType is not { } baseType
            || (constructor.IsImplicitlyDeclared && !constructor.Parameters.IsEmpty)
            || constructor.DeclaringSyntaxReferences.Any(reference => HoldsItsBaseCall(reference.GetSyntax())))
        {
            return null;
        }
        return baseType.InstanceConstructors
            .Where(candidate => InSource(candidate) && candidate.Parameters.All(p => p.IsOptional || p.IsParams))
            .OrderBy(candidate => candidate.Parameters.Length)
            .FirstOrDefault();
    }

    private static bool HoldsItsBaseCall(SyntaxNode constructor) => constructor switch
    {
        ConstructorDeclarationSyntax => true,
        TypeDeclarationSyntax { BaseList: { } bases } => bases.Types.Any(type => type is PrimaryConstructorBaseTypeSyntax),
        _ => false,
    };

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
        property.ContainingType.GetMembers().OfType<IFieldSymbol>().Any(f => SymbolEqualityComparer.Default.Equals(f.AssociatedSymbol, property))
        && property.DeclaringSyntaxReferences.All(r => r.GetSyntax() is PropertyDeclarationSyntax
        {
            ExpressionBody: null,
            AccessorList: { } accessors,
        } && accessors.Accessors.All(a => a.Body is null && a.ExpressionBody is null));

    private static bool IsAccessor(IMethodSymbol method) =>
        method.MethodKind is MethodKind.PropertyGet or MethodKind.PropertySet;

    private bool IsMarkedPure(IMethodSymbol method) =>
        pureAttribute is not null && markedPure.GetOrAdd(method, m => MembersThatItImplements(m).Any(member =>
            member.GetAttributes().Any(a => SymbolEqualityComparer.Default.Equals(a.AttributeClass, pureAttribute))));

    private static IEnumerable<IMethodSymbol> MembersThatItImplements(IMethodSymbol method)
    {
        for (var self = method.OriginalDefinition; self is not null; self = self.OverriddenMethod?.OriginalDefinition)
        {
            yield return self;
            foreach (var member in self.ExplicitInterfaceImplementations)
            {
                yield return member;
            }
            var type = self.ContainingType;
            foreach (var contract in type.AllInterfaces)
            {
                foreach (var member in contract.GetMembers(self.Name).OfType<IMethodSymbol>())
                {
                    if (SymbolEqualityComparer.Default.Equals(type.FindImplementationForInterfaceMember(member)?.OriginalDefinition, self))
                    {
                        yield return member;
                    }
                }
            }
        }
    }

    private static bool IsCompilerWritten(IMethodSymbol method) =>
        method.ContainingType?.IsAnonymousType == true
        || (method.IsImplicitlyDeclared && method.MethodKind != MethodKind.Constructor);

    private bool IsCheckedAtTheCaller(IParameterReferenceOperation reference) =>
        IsRoute(reference.Parameter) && !IsReassigned(reference, reference.Parameter);

    private bool IsSetInAStaticConstructor(ISymbol member) => IsWrittenIn(member.ContainingType.StaticConstructors, member);

    private bool IsWrittenIn(IEnumerable<IMethodSymbol> methods, ISymbol member) =>
        methods.Any(method => Body(method).Any(body => body.Descendants().Any(operation => operation is IMemberReferenceOperation reference
            && SymbolEqualityComparer.Default.Equals(reference.Member.OriginalDefinition, member)
            && IsWriteTarget(reference))));

    private bool HoldsOnlyItsNewInitializer(ISymbol member, ImmutableHashSet<ISymbol> resolving) =>
        !resolving.Contains(member) && holdsOnlyItsNewInitializer.GetOrAdd(member, m =>
            InSource(m)
            && Initializer(m) is ISymbolInitializerOperation { Value: var value }
            && IsNew(value, new RouteFrame(null, IsClosure: false, OwnsThis: false, 0, ImmutableStack<ISymbol>.Empty, new BodyWalk()), resolving.Add(m))
            && !IsWrittenIn(
                m.ContainingType.InstanceConstructors.Concat(m.ContainingType.GetMembers().OfType<IPropertySymbol>()
                    .Select(p => p.SetMethod).OfType<IMethodSymbol>().Where(setter => setter.IsInitOnly)),
                m));

    /// <param name="Objects">The receiver and arguments that the call writes.</param>
    /// <param name="LaterArgument">Whether a method group writes an argument that its caller passes later, out of the route's sight.</param>
    private readonly record struct CallWrites(ImmutableArray<IOperation> Objects, bool LaterArgument)
    {
        public bool IsEmpty => Objects.IsEmpty && !LaterArgument;
    }

    private static CallWrites WrittenBy(IOperation site, IMethodSymbol definition, RouteApiKind kind)
    {
        var written = ImmutableArray.CreateBuilder<IOperation>();
        var instance = site switch
        {
            IInvocationOperation invocation => invocation.Instance,
            IMethodReferenceOperation reference => reference.Instance,
            _ => null,
        };
        if (instance is not null && RouteApis.WritesItsReceiver(definition, kind))
        {
            written.Add(instance);
        }
        if (site is not IInvocationOperation call)
        {
            return new(written.ToImmutable(), definition.Parameters.Any(p => RouteApis.WritesTo(definition, p, kind)));
        }
        foreach (var argument in call.Arguments)
        {
            if (argument.Parameter is { } parameter && RouteApis.WritesTo(definition, parameter, kind))
            {
                written.Add(argument.Value);
            }
        }
        return new(written.ToImmutable(), LaterArgument: false);
    }

    private bool Owned(IOperation? receiver, RouteFrame frame) => Owned(receiver, frame, NothingResolving);

    private bool Owned(IOperation? receiver, RouteFrame frame, ImmutableHashSet<ISymbol> resolving) =>
        IsBuilding(receiver, frame) || IsNew(receiver, frame, resolving);

    /// <param name="operation">The value to check.</param>
    /// <param name="frame">The walk that reads the value.</param>
    /// <param name="resolving">The locals and members whose initializers the check is inside, since broken or recursive code can name itself.</param>
    private bool IsNew(IOperation? operation, RouteFrame frame, ImmutableHashSet<ISymbol> resolving)
    {
        while (true)
        {
            if (operation is IConversionOperation conversion
                && (conversion.OperatorMethod is null || RouteApis.IsViewConversion(conversion.OperatorMethod)))
            {
                operation = conversion.Operand;
            }
            else if (operation is IConditionalAccessInstanceOperation instance)
            {
                operation = ConditionalReceiver(instance);
            }
            else
            {
                break;
            }
        }
        return operation switch
        {
            IObjectCreationOperation creation => creation.Arguments.IsEmpty || RouteApis.CopiesItsArguments(creation.Type) || IsBuiltOnlyByThisProject(creation),
            IArrayCreationOperation or ICollectionExpressionOperation or IAnonymousObjectCreationOperation => true,
            { Syntax: StackAllocArrayCreationExpressionSyntax or ImplicitStackAllocArrayCreationExpressionSyntax } => true,
            IInvocationOperation invocation => RouteApis.MakesNewCollection(invocation.TargetMethod)
                || (invocation.TargetMethod.ReturnType is IArrayTypeSymbol && !InSource(invocation.TargetMethod)
                    && RouteApis.Classify(invocation.TargetMethod).Kind == RouteApiKind.Pure)
                || (RouteApis.ReturnsItsReceiver(invocation.TargetMethod) && IsNew(invocation.Instance, frame, resolving))
                || (RouteApis.ViewedBuffer(invocation) is { } viewed && IsNew(viewed, frame, resolving)),
            ILocalReferenceOperation { Local: var local } reference => frame.Owns(local) && HoldsOnlyANewObject(local, reference, frame, resolving),
            IParameterReferenceOperation { Parameter: var parameter } reference => frame.OwnsArgumentOf(parameter) && !IsReassigned(reference, parameter),
            IFieldReferenceOperation { Field: { IsReadOnly: true, IsStatic: false } field, Instance: { } instance } =>
                Owned(instance, frame, resolving) && HoldsOnlyItsNewInitializer(field.OriginalDefinition, resolving),
            // A get-only auto-property that no override can replace is a readonly field.
            IPropertyReferenceOperation { Property: { IsStatic: false, SetMethod: null, IsVirtual: false, IsAbstract: false, IsOverride: false } property, Instance: { } instance }
                when IsAutoProperty(property.OriginalDefinition) =>
                Owned(instance, frame, resolving) && HoldsOnlyItsNewInitializer(property.OriginalDefinition, resolving),
            _ => false,
        };
    }

    /// <returns>The receiver of the <c>?.</c> whose result <paramref name="instance"/> stands for.</returns>
    private static IOperation? ConditionalReceiver(IConditionalAccessInstanceOperation instance)
    {
        IOperation child = instance;
        for (var parent = instance.Parent; parent is not null; child = parent, parent = parent.Parent)
        {
            if (parent is IConditionalAccessOperation access && access.WhenNotNull == child)
            {
                return access.Operation;
            }
        }
        return null;
    }

    private bool IsBuiltOnlyByThisProject(IObjectCreationOperation creation)
    {
        if (creation.Constructor is not { } constructor || !InSource(constructor.OriginalDefinition))
        {
            return false;
        }
        for (var type = constructor.ContainingType.BaseType; type is not null && type.SpecialType != SpecialType.System_Object; type = type.BaseType)
        {
            if (!SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, compilation.Assembly))
            {
                return false;
            }
        }
        return true;
    }

    private bool HoldsOnlyANewObject(ILocalSymbol local, IOperation use, RouteFrame frame, ImmutableHashSet<ISymbol> resolving)
    {
        if (resolving.Contains(local)
            || local.IsRef
            || local.DeclaringSyntaxReferences.Length != 1
            || local.DeclaringSyntaxReferences[0].GetSyntax() is not VariableDeclaratorSyntax
            {
                Initializer.Value: var value,
                Parent.Parent: LocalDeclarationStatementSyntax statement,
            }
            || statement.Parent is not (BlockSyntax or SwitchSectionSyntax)
            || use.SemanticModel is not { } model
            || !IsNew(model.GetOperation(value), frame, resolving.Add(local)))
        {
            return false;
        }
        return LastWrite(use, local) is not { } last || last < statement.Span.End;
    }

    private static bool HoldsACopy(IOperation instance, RouteFrame frame) => instance switch
    {
        ILocalReferenceOperation { Local: { IsRef: false, Type.IsValueType: true } local } => frame.Owns(local),
        IParameterReferenceOperation { Parameter: { RefKind: RefKind.None, Type.IsValueType: true } parameter } => frame.Owns(parameter),
        IFieldReferenceOperation { Field.Type.IsValueType: true, Instance: { } inner } => HoldsACopy(inner, frame),
        _ => false,
    };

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

    private sealed class BodyKeyComparer : IEqualityComparer<(ISymbol Member, int Depth, bool OwnsThis, OwnedParameters Owned)>
    {
        public static readonly BodyKeyComparer Instance = new();

        public bool Equals((ISymbol Member, int Depth, bool OwnsThis, OwnedParameters Owned) x, (ISymbol Member, int Depth, bool OwnsThis, OwnedParameters Owned) y) =>
            x.Depth == y.Depth && x.OwnsThis == y.OwnsThis && x.Owned.Equals(y.Owned)
            && SymbolEqualityComparer.Default.Equals(x.Member, y.Member);

        public int GetHashCode((ISymbol Member, int Depth, bool OwnsThis, OwnedParameters Owned) key) =>
            (((((SymbolEqualityComparer.Default.GetHashCode(key.Member) * 31) + key.Depth) * 31) + key.Owned.GetHashCode()) * 2) + (key.OwnsThis ? 1 : 0);
    }
}
