using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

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
        ChangeMembers.Only("System.DateTimeOffset", ChangeSource.Environment, "ToLocalTime", "LocalDateTime", "op_Implicit"),
        ChangeMembers.Every("System.TimeProvider", ChangeSource.Clock),
        ChangeMembers.Every("System.Diagnostics.Stopwatch", ChangeSource.Clock),
        ChangeMembers.Every("System.Random", ChangeSource.Random),
        ChangeMembers.Only("System.Linq.Enumerable", ChangeSource.Random, "Shuffle"),
        ChangeMembers.Only("System.Linq.Queryable", ChangeSource.Random, "Shuffle"),
        ChangeMembers.Only("System.Linq.AsyncEnumerable", ChangeSource.Random, "Shuffle"),
        ChangeMembers.Every("System.Security.Cryptography.RandomNumberGenerator", ChangeSource.Random),
        ChangeMembers.Only("System.Guid", ChangeSource.Random, "NewGuid", "CreateVersion7"),
        ChangeMembers.Every("System.HashCode", ChangeSource.HashSeed),
        ChangeMembers.Only("System.TimeZoneInfo", ChangeSource.Environment, "Local"),
        ChangeMembers.Only(
            "System.Globalization.CultureInfo", ChangeSource.Environment,
            "CurrentCulture", "CurrentUICulture", "DefaultThreadCurrentCulture", "DefaultThreadCurrentUICulture"),
        ChangeMembers.Every("System.AppContext", ChangeSource.Environment),
        ChangeMembers.Every("System.AppDomain", ChangeSource.Environment),
        ChangeMembers.Every("System.OperatingSystem", ChangeSource.Environment),
        ChangeMembers.Every("System.Runtime.InteropServices.RuntimeInformation", ChangeSource.Environment),
        ChangeMembers.Only("System.Diagnostics.Activity", ChangeSource.Environment, "Current"),
        ChangeMembers.Only("System.Text.Encoding", ChangeSource.Environment, "GetEncoding", "GetEncodings", "RegisterProvider"),
        ChangeMembers.Only("System.IO.Path", ChangeSource.Io, "GetTempFileName", "Exists"),
        ChangeMembers.Only("System.IO.Path", ChangeSource.Environment, "GetTempPath", "GetFullPath", "GetRelativePath"),
        ChangeMembers.Only("System.IO.Path", ChangeSource.Random, "GetRandomFileName"),
        ChangeMembers.Every("System.Console", ChangeSource.Io),
        ChangeMembers.Every("System.IO.File", ChangeSource.Io),
        ChangeMembers.Every("System.IO.Directory", ChangeSource.Io),
        ChangeMembers.Every("System.IO.FileSystemInfo", ChangeSource.Io),
        ChangeMembers.Every("System.IO.DriveInfo", ChangeSource.Io),
        ChangeMembers.Every("System.IO.FileSystemWatcher", ChangeSource.Io),
        ChangeMembers.Every("System.IO.RandomAccess", ChangeSource.Io),
        ChangeMembers.Every("System.IO.Stream", ChangeSource.Io),
        ChangeMembers.Every("System.IO.TextReader", ChangeSource.Io),
        ChangeMembers.Every("System.IO.TextWriter", ChangeSource.Io),
        ChangeMembers.Every("System.IO.BinaryReader", ChangeSource.Io),
        ChangeMembers.Every("System.IO.BinaryWriter", ChangeSource.Io),
        ChangeMembers.Every("System.IO.UnmanagedMemoryAccessor", ChangeSource.Io),
        ChangeMembers.Every("System.IO.Enumeration.FileSystemEnumerable`1", ChangeSource.Io),
        ChangeMembers.Every("System.IO.Enumeration.FileSystemEnumerator`1", ChangeSource.Io),
        ChangeMembers.Every("System.IO.Compression.ZipFile", ChangeSource.Io),
        ChangeMembers.Every("System.IO.Compression.ZipFileExtensions", ChangeSource.Io),
        ChangeMembers.Every("System.IO.Compression.ZipArchive", ChangeSource.Io),
        ChangeMembers.Every("System.IO.Compression.ZipArchiveEntry", ChangeSource.Io),
        ChangeMembers.Every("System.IO.MemoryMappedFiles.MemoryMappedFile", ChangeSource.Io),
        ChangeMembers.Every("System.IO.IsolatedStorage.IsolatedStorage", ChangeSource.Io),
        ChangeMembers.Every("System.IO.Ports.SerialPort", ChangeSource.Io),
        ChangeMembers.Every("System.Net.Dns", ChangeSource.Io),
        ChangeMembers.Every("System.Net.WebClient", ChangeSource.Io),
        ChangeMembers.Every("System.Net.WebRequest", ChangeSource.Io),
        ChangeMembers.Every("System.Net.WebResponse", ChangeSource.Io),
        ChangeMembers.Every("System.Net.HttpListener", ChangeSource.Io),
        ChangeMembers.Every("System.Net.ServicePointManager", ChangeSource.Io),
        ChangeMembers.Every("System.Net.ServicePoint", ChangeSource.Io),
        ChangeMembers.Every("System.Net.CredentialCache", ChangeSource.Environment),
        ChangeMembers.Every("System.Net.Http.HttpMessageInvoker", ChangeSource.Io),
        ChangeMembers.Every("System.Net.Http.HttpMessageHandler", ChangeSource.Io),
        ChangeMembers.Every("System.Net.Http.HttpContent", ChangeSource.Io),
        ChangeMembers.Every("System.Net.Sockets.Socket", ChangeSource.Io),
        ChangeMembers.Every("System.Net.Sockets.TcpClient", ChangeSource.Io),
        ChangeMembers.Every("System.Net.Sockets.TcpListener", ChangeSource.Io),
        ChangeMembers.Every("System.Net.Sockets.UdpClient", ChangeSource.Io),
        ChangeMembers.Every("System.Net.Sockets.SocketAsyncEventArgs", ChangeSource.Io),
        ChangeMembers.Every("System.Net.Sockets.SocketTaskExtensions", ChangeSource.Io),
        ChangeMembers.Every("System.Net.NetworkInformation.Ping", ChangeSource.Io),
        ChangeMembers.Every("System.Net.NetworkInformation.NetworkInterface", ChangeSource.Io),
        ChangeMembers.Every("System.Net.NetworkInformation.IPGlobalProperties", ChangeSource.Io),
        ChangeMembers.Every("System.Net.NetworkInformation.NetworkChange", ChangeSource.Io),
        ChangeMembers.Every("System.Net.Mail.SmtpClient", ChangeSource.Io),
        ChangeMembers.Every("System.Net.WebSockets.WebSocket", ChangeSource.Io),
        ChangeMembers.Every("System.Net.Quic.QuicConnection", ChangeSource.Io),
        ChangeMembers.Every("System.Net.Quic.QuicListener", ChangeSource.Io),
    }.ToLookup(c => c.Type);

    private static readonly ImmutableHashSet<string> ClockMembersOfEnvironment = ImmutableHashSet.Create("TickCount", "TickCount64");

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
        "System.FormattableString",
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
        "System.Tuple",
        "System.ValueTuple",
        "System.StringComparer",
        "System.Collections.Generic.KeyValuePair",
        "System.Collections.Generic.KeyValuePair`2",
        "System.Collections.Generic.EqualityComparer`1",
        "System.Collections.Generic.Comparer`1",
        "System.IComparable",
        "System.IComparable`1",
        "System.IEquatable`1",
        "System.ArgumentException",
        "System.ArgumentNullException",
        "System.ArgumentOutOfRangeException",
        "System.ObjectDisposedException",
        "System.Runtime.CompilerServices.DefaultInterpolatedStringHandler",
        "System.Text.StringBuilder+AppendInterpolatedStringHandler",
        "System.IO.Path",
        "System.Net.WebUtility",
        "System.Net.IPAddress",
        "System.Net.IPNetwork",
        "System.Globalization.ISOWeek",
        "System.Text.Json.JsonElement",
        "System.Text.Json.JsonElement+ArrayEnumerator",
        "System.Text.Json.JsonElement+ObjectEnumerator",
        "System.Text.Json.JsonProperty",
        "System.Net.Http.HttpMethod",
        "System.Numerics.BitOperations",
        "System.Linq.ILookup`2",
        "System.Linq.Lookup`2",
        "System.Linq.IGrouping`2",
        "System.IO.StringReader");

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
        "System.Uri",
        "System.StringComparer");

    private static readonly ImmutableArray<string> CollectionNamespaces =
        ["System.Collections", "System.Collections.Generic", "System.Collections.ObjectModel", "System.Collections.Concurrent"];

    private static readonly ImmutableHashSet<string> CollectionReads = ImmutableHashSet.Create(
        "Contains", "ContainsKey", "ContainsValue", "TryGetValue", "GetValueOrDefault", "IndexOf", "LastIndexOf",
        "BinarySearch", "Exists", "Find", "FindAll", "FindIndex", "FindLast", "FindLastIndex", "TrueForAll",
        "GetRange", "Slice", "ToArray", "ConvertAll", "AsReadOnly", "AsSpan", "GetEnumerator", "Peek", "TryPeek",
        "IsSubsetOf", "IsSupersetOf", "IsProperSubsetOf", "IsProperSupersetOf", "Overlaps", "SetEquals",
        "GetViewBetween", "GetLength", "GetLowerBound", "GetUpperBound", "Empty", "Equals", "ToString", "op_Implicit", "ToImmutable", "MoveNext", "ForEach",
        "Clone");

    private static readonly ImmutableHashSet<string> CollectionWrites = ImmutableHashSet.Create(
        "Add", "AddRange", "Insert", "InsertRange", "Remove", "RemoveAt", "RemoveAll", "RemoveRange", "RemoveWhere",
        "Clear", "Sort", "Reverse", "Fill", "Resize", "Copy", "CopyTo", "ConstrainedCopy", "SetValue", "Initialize",
        "Push", "Pop", "TryPop", "Enqueue", "Dequeue", "TryDequeue", "EnqueueRange", "EnqueueDequeue",
        "DequeueEnqueue", "TryAdd", "TryRemove", "TryUpdate", "AddOrUpdate", "GetOrAdd", "TryTake", "Take",
        "UnionWith", "IntersectWith", "ExceptWith", "SymmetricExceptWith", "AddFirst", "AddLast", "AddBefore",
        "AddAfter", "RemoveFirst", "RemoveLast", "EnsureCapacity", "TrimExcess", "SetItem", "Move",
        "Append", "AppendLine", "AppendFormat", "AppendJoin", "Replace", "TryCopyTo", "MoveToImmutable", "DrainToImmutable");

    private static readonly ImmutableHashSet<string> MemoryExtensionsWrites = ImmutableHashSet.Create(
        "Sort", "Reverse", "CopyTo", "Replace", "ReplaceAny", "ReplaceAnyExcept", "ToLower", "ToUpper",
        "ToLowerInvariant", "ToUpperInvariant", "TryWrite", "Split", "SplitAny");

    private static readonly ImmutableHashSet<string> Copies = ImmutableHashSet.Create("CopyTo", "TryCopyTo", "Copy", "ConstrainedCopy");

    private static readonly ImmutableHashSet<string> NewCollections = ImmutableHashSet.Create(
        "ToList", "ToHashSet", "ToDictionary", "ToBuilder", "CreateBuilder");

    private static readonly ImmutableArray<string> NewCollectionNamespaces =
        ["System.Linq", "System.Collections.Generic", "System.Collections.Immutable"];

    private static readonly ImmutableHashSet<string> EqualityMembers = ImmutableHashSet.Create(
        "Equals", "op_Equality", "op_Inequality", "ToString", "Deconstruct", "PrintMembers", "CompareTo");

    private static readonly ImmutableHashSet<string> ObjectMembers = ImmutableHashSet.Create(
        "Equals", "ReferenceEquals", "ToString", "GetType");

    /// <param name="member">The member's definition.</param>
    /// <param name="constructed">The type that the call names, when it has type arguments that the definition does not.</param>
    public static RouteApi Classify(ISymbol member, INamedTypeSymbol? constructed = null)
    {
        var type = member.ContainingType?.OriginalDefinition;
        if (type is null)
        {
            return RouteApi.NotKnownPure;
        }
        var name = member is IMethodSymbol { AssociatedSymbol: { } associated } ? associated.Name : member.Name;
        var typeName = MetadataName(type);
        var ns = type.ContainingNamespace.ToDisplayString();

        if (typeName == "System.DateTimeOffset"
            && member is IMethodSymbol { MethodKind: MethodKind.Constructor, Parameters: { Length: 1 } parameters }
            && parameters[0].Type.SpecialType == SpecialType.System_DateTime)
        {
            // A DateTime that is not UTC takes the offset of the local time zone.
            return new RouteApi(RouteApiKind.SourceOfChange, ChangeSource.Environment);
        }
        foreach (var self in SelfAndBasesUpToAKnownPureType(type))
        {
            if (ChangeTypes[MetadataName(self)].FirstOrDefault(c => c.Covers(name)) is { } change)
            {
                return new RouteApi(RouteApiKind.SourceOfChange, change.Source);
            }
        }
        if (name == "GetHashCode" && !HasStableHash(constructed ?? type))
        {
            return new RouteApi(RouteApiKind.SourceOfChange, ChangeSource.HashSeed);
        }
        if (typeName == "System.Environment")
        {
            return new RouteApi(
                RouteApiKind.SourceOfChange,
                ClockMembersOfEnvironment.Contains(name) ? ChangeSource.Clock : ChangeSource.Environment);
        }
        if (BlockingTypes.Contains(typeName) || ns == BlockingNamespace)
        {
            return RouteApi.Blocks;
        }
        if ((typeName == "System.Diagnostics.Debug" && name == "Assert")
            || (typeName == "System.Type" && name is "op_Equality" or "op_Inequality"))
        {
            return RouteApi.Pure;
        }
        if (PureTypes.Contains(typeName) || typeName.StartsWith("System.ValueTuple`") || typeName.StartsWith("System.Tuple`"))
        {
            return RouteApi.Pure;
        }
        if (typeName == "System.MemoryExtensions")
        {
            return MemoryExtensionsWrites.Contains(name) && member is IMethodSymbol method && method.Parameters.Any(p => IsBuffer(p.Type))
                ? RouteApi.Mutates
                : RouteApi.Pure;
        }
        if (typeName is "System.Text.Encoding" or "System.Text.UTF8Encoding")
        {
            // GetBytes and GetChars write into a buffer that they take, unless they return a new array.
            return name is "GetBytes" or "GetChars" or "TryGetBytes" or "TryGetChars" && member is IMethodSymbol { ReturnType: not IArrayTypeSymbol }
                ? RouteApi.NotKnownPure
                : RouteApi.Pure;
        }
        if (PureNamespaces.Contains(ns))
        {
            return type.ContainingType is not null && type.Name == "Builder" ? ClassifyCollection(member, name) : RouteApi.Pure;
        }
        if (type.SpecialType is SpecialType.System_Object or SpecialType.System_ValueType)
        {
            return ObjectMembers.Contains(name) ? RouteApi.Pure : RouteApi.NotKnownPure;
        }
        if (type.SpecialType == SpecialType.System_Array || typeName is "System.Span`1" or "System.Memory`1" or "System.Text.StringBuilder"
            || CollectionNamespaces.Contains(ns))
        {
            return ClassifyCollection(member, name);
        }
        if ((type.IsRecord || type.IsValueType) && EqualityMembers.Contains(name))
        {
            return RouteApi.Pure;
        }
        return RouteApi.NotKnownPure;
    }

    public static bool IsImmutable(ITypeSymbol type, IAssemblySymbol project) =>
        IsImmutable(type, project, new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default));

    public static bool IsImmutableCollection(INamedTypeSymbol type) =>
        PureNamespaces.Contains(type.ContainingNamespace.ToDisplayString()) && type.Name != "Builder";

    // StringReader derives from TextReader, which is I/O, but its own members read only its string.
    private static IEnumerable<INamedTypeSymbol> SelfAndBasesUpToAKnownPureType(INamedTypeSymbol type)
    {
        for (var self = type; self is not null; self = self.BaseType?.OriginalDefinition)
        {
            yield return self;
            if (PureTypes.Contains(MetadataName(self)))
            {
                yield break;
            }
        }
    }

    private static bool IsImmutable(ITypeSymbol type, IAssemblySymbol project, HashSet<ITypeSymbol> assumedImmutable)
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
        if (IsImmutableShell(definition))
        {
            return named.TypeArguments.All(argument => IsImmutable(argument, project, assumedImmutable));
        }
        return HasOnlyReadOnlyState(named, project, assumedImmutable);
    }

    public static bool HidesItsState(ITypeSymbol type, IAssemblySymbol project) =>
        type is INamedTypeSymbol named
        && !SymbolEqualityComparer.Default.Equals(named.ContainingAssembly, project)
        && (named.IsRecord || named.IsValueType || named.IsSealed)
        && !IsImmutableShell(named.OriginalDefinition)
        && !CollectionNamespaces.Contains(named.ContainingNamespace.ToDisplayString());

    private static bool IsImmutableShell(INamedTypeSymbol definition) =>
        definition.SpecialType == SpecialType.System_Nullable_T
        || MetadataName(definition) is "System.Collections.Generic.KeyValuePair`2"
        || MetadataName(definition).StartsWith("System.ValueTuple`")
        || MetadataName(definition).StartsWith("System.Tuple`")
        || (PureNamespaces.Contains(definition.ContainingNamespace.ToDisplayString()) && definition.Name != "Builder");

    // A struct is copied out of a readonly field or a get-only property, so only the types of its fields matter.
    private static bool HasOnlyReadOnlyState(INamedTypeSymbol type, IAssemblySymbol project, HashSet<ITypeSymbol> assumedImmutable)
    {
        var copied = type.TypeKind == TypeKind.Struct;
        if (!type.IsRecord && type.TypeKind != TypeKind.Struct && !(type.TypeKind == TypeKind.Class && type.IsSealed))
        {
            return false;
        }
        if (!assumedImmutable.Add(type))
        {
            return true;
        }
        for (var self = type; self is not null && self.SpecialType is not (SpecialType.System_Object or SpecialType.System_ValueType); self = self.BaseType)
        {
            if (!SymbolEqualityComparer.Default.Equals(self.ContainingAssembly, project))
            {
                return false;
            }
            foreach (var member in self.GetMembers())
            {
                var mutable = member switch
                {
                    IFieldSymbol { IsStatic: false } field => (!field.IsReadOnly && !copied) || !IsImmutable(field.Type, project, assumedImmutable),
                    IPropertySymbol { IsStatic: false, Name: not "EqualityContract" } property =>
                        (property.SetMethod is { IsInitOnly: false } && !copied) || !IsImmutable(property.Type, project, assumedImmutable),
                    _ => false,
                };
                if (mutable)
                {
                    return false;
                }
            }
        }
        return true;
    }

    public static bool WritesItsReceiver(IMethodSymbol method, RouteApiKind kind) =>
        kind == RouteApiKind.Mutates && !method.IsStatic && !Copies.Contains(method.Name);

    // The BCL names the input of a copy "source..." and the output of a pure method "destination",
    // "utf8Destination", "bytes", or "chars" (TryFormat, Convert.TryToBase64Chars), or "outArray"
    // (Convert.ToBase64CharArray). Its mutating instance methods read the arrays that they take, as
    // StringBuilder.Append(char[]) does.
    public static bool WritesTo(IMethodSymbol method, IParameterSymbol parameter, RouteApiKind kind)
    {
        var declared = parameter.OriginalDefinition;
        if (declared.Name.StartsWith("source"))
        {
            return false;
        }
        if (Copies.Contains(method.Name))
        {
            return IsBuffer(declared.Type);
        }
        if (kind == RouteApiKind.Mutates)
        {
            return method.IsStatic && (IsBuffer(declared.Type) || (declared.Ordinal == 0 && method.IsExtensionMethod));
        }
        if (kind != RouteApiKind.Pure || MetadataName(method.ContainingType.OriginalDefinition) == "System.MemoryExtensions")
        {
            return false;
        }
        if (declared.Name == "buffer" && method.Name.StartsWith("Read"))
        {
            // StringReader.Read and ReadBlock fill the buffer that they take.
            return IsBuffer(declared.Type);
        }
        return declared.Type is IArrayTypeSymbol
            ? declared.Name is "destination" or "outArray"
            : IsBuffer(declared.Type) && declared.Name is "destination" or "utf8Destination" or "bytes" or "chars";
    }

    public static bool ReturnsItsReceiver(IMethodSymbol method) =>
        !method.IsStatic
        && MetadataName(method.ContainingType.OriginalDefinition) == "System.Text.StringBuilder"
        && SymbolEqualityComparer.Default.Equals(method.ReturnType, method.ContainingType)
        && Classify(method).Kind == RouteApiKind.Mutates;

    public static IOperation? ViewedBuffer(IInvocationOperation invocation) =>
        invocation.TargetMethod switch
        {
            { Name: "AsSpan" or "AsMemory", IsStatic: true } method when MetadataName(method.ContainingType.OriginalDefinition) == "System.MemoryExtensions"
                && invocation.Arguments.Length > 0 => invocation.Arguments[0].Value,
            { Name: "Slice", IsStatic: false } method when IsBuffer(method.ContainingType) => invocation.Instance,
            _ => null,
        };

    public static bool IsViewConversion(IMethodSymbol conversion) =>
        conversion.Name == "op_Implicit"
        && MetadataName(conversion.ContainingType.OriginalDefinition) is "System.Span`1" or "System.ReadOnlySpan`1" or "System.Memory`1" or "System.ReadOnlyMemory`1";

    public static bool IsBuffer(ITypeSymbol type) =>
        type is IArrayTypeSymbol
        || type.SpecialType == SpecialType.System_Array
        || (type is INamedTypeSymbol named && MetadataName(named.OriginalDefinition) is "System.Span`1" or "System.Memory`1");

    public static bool CopiesItsArguments(ITypeSymbol? type) =>
        type is INamedTypeSymbol named
        && (named.ContainingNamespace.ToDisplayString() == "System.Collections.Generic"
            || MetadataName(named.OriginalDefinition) is "System.Text.StringBuilder" or "System.Collections.ObjectModel.ObservableCollection`1");

    public static bool MakesNewCollection(IMethodSymbol method) =>
        method.ContainingType is { } type
        && ((NewCollections.Contains(method.Name) && NewCollectionNamespaces.Contains(type.ContainingNamespace.ToDisplayString()))
            || (method.Name == "Clone" && type.SpecialType == SpecialType.System_Array));

    // A string's or an object's hash uses a seed that each process draws at random; a number's hash is the number.
    // Int128, UInt128, and Range combine their parts with HashCode, which is seeded too.
    private static bool HasStableHash(INamedTypeSymbol type) =>
        type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
            ? type.TypeArguments[0] is INamedTypeSymbol value && HasStableHash(value)
            : type.TypeKind == TypeKind.Enum
                || type.SpecialType is SpecialType.System_Enum or SpecialType.System_IntPtr or SpecialType.System_UIntPtr
                    or (>= SpecialType.System_Boolean and <= SpecialType.System_Double)
                || (ImmutableTypes.Contains(MetadataName(type))
                    && MetadataName(type) is not ("System.Uri" or "System.StringComparer" or "System.Int128" or "System.UInt128" or "System.Range"));

    // SortedSet.Reverse returns a reversed view; List.Reverse and Array.Reverse reverse in place.
    private static RouteApi ClassifyCollection(ISymbol member, string name) =>
        name == "Reverse" && member is IMethodSymbol { ReturnsVoid: false } ? RouteApi.Pure
        : CollectionWrites.Contains(name) ? RouteApi.Mutates
        : CollectionReads.Contains(name) ? RouteApi.Pure
        : RouteApi.NotKnownPure;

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
