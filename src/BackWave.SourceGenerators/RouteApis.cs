using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;

namespace BackWave.SourceGenerators;

internal enum RouteApiKind
{
    NotKnownPure,
    Pure,
    SourceOfChange,
    Blocks,
    Mutates,
}

internal sealed record ChangeSource(string Name, string Fix)
{
    public static readonly ChangeSource Clock = new(
        "the clock", "Compare the time in a node and store the result, or use WaitFor with a timeout");

    public static readonly ChangeSource Random = new(
        "a random source", "Draw the value in a node and store it in the state");

    public static readonly ChangeSource Io = new(
        "I/O", "Do the I/O in a node and store the result in the state");

    public static readonly ChangeSource Environment = new(
        "the environment", "Read the value in a node and store it in the state");

    public static readonly ChangeSource HashSeed = new(
        "a hash seeded per process", "Compare the values instead, or compute a stable key in a node and store it in the state");
}

/// <summary>The members of one type that read a source of change: some, or every member.</summary>
internal sealed record ChangeMembers(string Type, ChangeSource Source, ImmutableHashSet<string> Members, bool AllMembers)
{
    public static ChangeMembers Only(string type, ChangeSource source, params string[] members) =>
        new(type, source, [.. members], AllMembers: false);

    public static ChangeMembers Every(string type, ChangeSource source) =>
        new(type, source, [], AllMembers: true);

    public bool Covers(string member) => AllMembers || Members.Contains(member);
}

internal readonly record struct RouteApi(RouteApiKind Kind, ChangeSource? Source = null)
{
    public static readonly RouteApi NotKnownPure = new(RouteApiKind.NotKnownPure);
    public static readonly RouteApi Pure = new(RouteApiKind.Pure);
    public static readonly RouteApi Blocks = new(RouteApiKind.Blocks);
    public static readonly RouteApi Mutates = new(RouteApiKind.Mutates);
}

internal static class RouteApis
{
    private static readonly ILookup<string, ChangeMembers> ChangeTypes = new[]
    {
        ChangeMembers.Only("System.DateTime", ChangeSource.Clock, "Now", "UtcNow", "Today"),
        ChangeMembers.Only("System.DateTime", ChangeSource.Environment, "ToLocalTime", "ToUniversalTime"),
        ChangeMembers.Only("System.DateTimeOffset", ChangeSource.Clock, "Now", "UtcNow"),
        ChangeMembers.Only("System.DateTimeOffset", ChangeSource.Environment, "ToLocalTime", "LocalDateTime"),
        ChangeMembers.Every("System.TimeProvider", ChangeSource.Clock),
        ChangeMembers.Every("System.Diagnostics.Stopwatch", ChangeSource.Clock),
        ChangeMembers.Every("System.Random", ChangeSource.Random),
        ChangeMembers.Every("System.Security.Cryptography.RandomNumberGenerator", ChangeSource.Random),
        ChangeMembers.Only("System.Guid", ChangeSource.Random, "NewGuid", "CreateVersion7"),
        ChangeMembers.Every("System.Console", ChangeSource.Io),
        ChangeMembers.Only("System.TimeZoneInfo", ChangeSource.Environment, "Local"),
        ChangeMembers.Only("System.Globalization.CultureInfo", ChangeSource.Environment, "CurrentCulture", "CurrentUICulture"),
    }.ToLookup(c => c.Type);

    private static readonly ImmutableHashSet<string> ClockMembersOfEnvironment = ImmutableHashSet.Create("TickCount", "TickCount64");

    private static readonly ImmutableArray<string> IoNamespaces = ["System.IO", "System.Net"];

    private static readonly ImmutableHashSet<string> BlockingTypes = ImmutableHashSet.Create(
        "System.Threading.Thread",
        "System.Threading.Interlocked",
        "System.Threading.Monitor",
        "System.Threading.Lock",
        "System.Threading.SemaphoreSlim",
        "System.Threading.Semaphore",
        "System.Threading.Mutex",
        "System.Threading.WaitHandle",
        "System.Threading.EventWaitHandle",
        "System.Threading.ManualResetEvent",
        "System.Threading.ManualResetEventSlim",
        "System.Threading.AutoResetEvent",
        "System.Threading.CountdownEvent",
        "System.Threading.Barrier",
        "System.Threading.SpinWait",
        "System.Threading.SpinLock",
        "System.Threading.ReaderWriterLock",
        "System.Threading.ReaderWriterLockSlim",
        "System.Collections.Immutable.ImmutableInterlocked",
        "System.Runtime.CompilerServices.TaskAwaiter",
        "System.Runtime.CompilerServices.TaskAwaiter`1",
        "System.Runtime.CompilerServices.ValueTaskAwaiter`1",
        "System.Runtime.CompilerServices.ConfiguredTaskAwaitable",
        "System.Runtime.CompilerServices.ConfiguredTaskAwaitable`1",
        "System.Runtime.CompilerServices.ConfiguredValueTaskAwaitable",
        "System.Runtime.CompilerServices.ConfiguredValueTaskAwaitable`1");

    private const string BlockingNamespace = "System.Threading.Tasks";

    private static readonly ImmutableHashSet<string> PureTypes = ImmutableHashSet.Create(
        "System.Linq.Enumerable",
        "System.Linq.ImmutableArrayExtensions",
        "System.String",
        "System.Math",
        "System.MathF",
        "System.Convert",
        "System.Char",
        "System.Boolean",
        "System.Byte",
        "System.SByte",
        "System.Int16",
        "System.UInt16",
        "System.Int32",
        "System.UInt32",
        "System.Int64",
        "System.UInt64",
        "System.Int128",
        "System.UInt128",
        "System.IntPtr",
        "System.UIntPtr",
        "System.Half",
        "System.Single",
        "System.Double",
        "System.Decimal",
        "System.TimeSpan",
        "System.DateTime",
        "System.DateTimeOffset",
        "System.DateOnly",
        "System.TimeOnly",
        "System.Guid",
        "System.Index",
        "System.Range",
        "System.Version",
        "System.Uri",
        "System.Enum",
        "System.Nullable",
        "System.Nullable`1",
        "System.ReadOnlySpan`1",
        "System.ReadOnlyMemory`1",
        "System.MemoryExtensions",
        "System.Tuple",
        "System.ValueTuple",
        "System.StringComparer",
        "System.Collections.Generic.KeyValuePair",
        "System.Collections.Generic.KeyValuePair`2",
        "System.Collections.Generic.EqualityComparer`1",
        "System.Collections.Generic.Comparer`1");

    private static readonly ImmutableArray<string> PureNamespaces = ["System.Collections.Immutable", "System.Collections.Frozen"];

    private static readonly ImmutableHashSet<string> ImmutableTypes = ImmutableHashSet.Create(
        "System.TimeSpan",
        "System.DateTime",
        "System.DateTimeOffset",
        "System.DateOnly",
        "System.TimeOnly",
        "System.Guid",
        "System.Int128",
        "System.UInt128",
        "System.Half",
        "System.Index",
        "System.Range",
        "System.Version",
        "System.Uri");

    private static readonly ImmutableArray<string> CollectionNamespaces =
        ["System.Collections", "System.Collections.Generic", "System.Collections.ObjectModel", "System.Collections.Concurrent"];

    private static readonly ImmutableHashSet<string> CollectionReads = ImmutableHashSet.Create(
        "Contains", "ContainsKey", "ContainsValue", "TryGetValue", "GetValueOrDefault", "IndexOf", "LastIndexOf",
        "BinarySearch", "Exists", "Find", "FindAll", "FindIndex", "FindLast", "FindLastIndex", "TrueForAll",
        "GetRange", "Slice", "ToArray", "ConvertAll", "AsReadOnly", "AsSpan", "GetEnumerator", "Peek", "TryPeek",
        "IsSubsetOf", "IsSupersetOf", "IsProperSubsetOf", "IsProperSupersetOf", "Overlaps", "SetEquals",
        "GetViewBetween", "GetLength", "GetLowerBound", "GetUpperBound", "Empty", "Equals");

    private static readonly ImmutableHashSet<string> CollectionWrites = ImmutableHashSet.Create(
        "Add", "AddRange", "Insert", "InsertRange", "Remove", "RemoveAt", "RemoveAll", "RemoveRange", "RemoveWhere",
        "Clear", "Sort", "Reverse", "Fill", "Resize", "Copy", "CopyTo", "ConstrainedCopy", "SetValue", "Initialize",
        "Push", "Pop", "TryPop", "Enqueue", "Dequeue", "TryDequeue", "EnqueueRange", "EnqueueDequeue",
        "DequeueEnqueue", "TryAdd", "TryRemove", "TryUpdate", "AddOrUpdate", "GetOrAdd", "TryTake", "Take",
        "UnionWith", "IntersectWith", "ExceptWith", "SymmetricExceptWith", "AddFirst", "AddLast", "AddBefore",
        "AddAfter", "RemoveFirst", "RemoveLast", "EnsureCapacity", "TrimExcess", "SetItem", "Move");

    private static readonly ImmutableHashSet<string> EqualityMembers = ImmutableHashSet.Create(
        "Equals", "op_Equality", "op_Inequality", "ToString", "Deconstruct", "PrintMembers", "CompareTo");

    private static readonly ImmutableHashSet<string> ObjectMembers = ImmutableHashSet.Create(
        "Equals", "ReferenceEquals", "ToString", "GetType");

    public static RouteApi Classify(ISymbol member)
    {
        var type = member.ContainingType?.OriginalDefinition;
        if (type is null)
        {
            return RouteApi.NotKnownPure;
        }
        var name = member is IMethodSymbol { AssociatedSymbol: { } associated } ? associated.Name : member.Name;
        var typeName = MetadataName(type);
        var ns = type.ContainingNamespace.ToDisplayString();

        if (ChangeTypes[typeName].FirstOrDefault(c => c.Covers(name)) is { } change)
        {
            return new RouteApi(RouteApiKind.SourceOfChange, change.Source);
        }
        if (name == "GetHashCode" && !HasStableHash(type))
        {
            return new RouteApi(RouteApiKind.SourceOfChange, ChangeSource.HashSeed);
        }
        if (typeName == "System.Environment")
        {
            return new RouteApi(
                RouteApiKind.SourceOfChange,
                ClockMembersOfEnvironment.Contains(name) ? ChangeSource.Clock : ChangeSource.Environment);
        }
        if (IoNamespaces.Any(io => InNamespace(ns, io)))
        {
            return new RouteApi(RouteApiKind.SourceOfChange, ChangeSource.Io);
        }
        if (BlockingTypes.Contains(typeName) || ns == BlockingNamespace)
        {
            return RouteApi.Blocks;
        }
        if (PureTypes.Contains(typeName) || typeName.StartsWith("System.ValueTuple`") || typeName.StartsWith("System.Tuple`"))
        {
            return RouteApi.Pure;
        }
        if (PureNamespaces.Contains(ns))
        {
            return type.ContainingType is not null && type.Name == "Builder" ? ClassifyCollection(name) : RouteApi.Pure;
        }
        if (type.SpecialType == SpecialType.System_Object)
        {
            return ObjectMembers.Contains(name) ? RouteApi.Pure : RouteApi.NotKnownPure;
        }
        if (type.SpecialType == SpecialType.System_Array || typeName == "System.Span`1" || CollectionNamespaces.Contains(ns))
        {
            return ClassifyCollection(name);
        }
        if ((type.IsRecord || type.IsValueType) && EqualityMembers.Contains(name))
        {
            return RouteApi.Pure;
        }
        return RouteApi.NotKnownPure;
    }

    public static bool IsImmutable(ITypeSymbol type)
    {
        if (type.TypeKind == TypeKind.Enum || type.SpecialType is >= SpecialType.System_Boolean and <= SpecialType.System_String
            or SpecialType.System_IntPtr or SpecialType.System_UIntPtr)
        {
            return true;
        }
        if (type is not INamedTypeSymbol named)
        {
            return false;
        }
        var definition = named.OriginalDefinition;
        if (ImmutableTypes.Contains(MetadataName(definition)))
        {
            return true;
        }
        var immutableShell = definition.SpecialType == SpecialType.System_Nullable_T
            || (PureNamespaces.Contains(definition.ContainingNamespace.ToDisplayString()) && definition.Name != "Builder");
        return immutableShell && named.TypeArguments.All(IsImmutable);
    }

    // A string's or an object's hash uses a seed that each process draws at random; a number's hash is the number.
    private static bool HasStableHash(INamedTypeSymbol type) =>
        type.TypeKind == TypeKind.Enum
        || type.SpecialType is SpecialType.System_Enum or SpecialType.System_IntPtr or SpecialType.System_UIntPtr
            or (>= SpecialType.System_Boolean and <= SpecialType.System_Double)
        || (ImmutableTypes.Contains(MetadataName(type)) && MetadataName(type) != "System.Uri");

    private static RouteApi ClassifyCollection(string name) =>
        CollectionWrites.Contains(name) ? RouteApi.Mutates
        : CollectionReads.Contains(name) ? RouteApi.Pure
        : RouteApi.NotKnownPure;

    private static bool InNamespace(string ns, string root) =>
        ns == root || ns.StartsWith(root + ".");

    /// <summary>The CLR metadata name, as in <c>System.Collections.Generic.List`1</c>.</summary>
    private static string MetadataName(INamedTypeSymbol type)
    {
        var builder = new StringBuilder(type.MetadataName);
        for (var outer = type.ContainingType; outer is not null; outer = outer.ContainingType)
        {
            builder.Insert(0, outer.MetadataName + "+");
        }
        if (!type.ContainingNamespace.IsGlobalNamespace)
        {
            builder.Insert(0, type.ContainingNamespace.ToDisplayString() + ".");
        }
        return builder.ToString();
    }
}
