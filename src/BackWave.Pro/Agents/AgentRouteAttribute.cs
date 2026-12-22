namespace BackWave.Pro.Agents;

/// <summary>
/// Marks a delegate parameter as a route: a function that decides where an agent goes next from the
/// committed state alone. The BackWave analyzer checks each lambda, anonymous method, or method group
/// passed to the parameter, and fails the build when the route is not a pure function of its arguments.
/// A rerun from a checkpoint then routes the same way, and the stored state explains every edge.
/// </summary>
/// <remarks>
/// <para>
/// The analyzer reports these errors:
/// </para>
/// <list type="bullet">
/// <item><description><c>BW0027</c>: the route captures a local, a parameter of the enclosing method,
/// <c>this</c>, or a static field. A <c>const</c>, an enum member, <c>nameof</c>, a <c>static readonly</c>
/// field that an immutable or frozen collection type declares, such as <c>ImmutableArray&lt;T&gt;.Empty</c>,
/// and a <c>static readonly</c> field of an immutable type are allowed. An immutable type is a primitive,
/// <see cref="string"/>, <see cref="decimal"/>, an enum, <see cref="TimeSpan"/>, <see cref="DateTime"/>,
/// <see cref="DateTimeOffset"/>, <see cref="Guid"/>, <see cref="StringComparer"/>, an immutable or frozen
/// collection, tuple, <c>KeyValuePair</c>, or nullable value whose type arguments are all such types, a struct
/// declared in the same project whose fields are of such types, or a record or sealed class declared in the
/// same project whose fields and properties are all read-only (<c>get</c> or <c>init</c>) and of such types. A
/// field typed as an interface or a base type is checked by the type of its initializer's value, so
/// <c>static readonly IEqualityComparer&lt;string&gt; Names = StringComparer.Ordinal</c> is allowed. A record,
/// struct, or class from a compiled library is not immutable to the analyzer, because a library shows only
/// its public and protected members. Read such a field from a method marked
/// <see cref="AgentPureAttribute"/>, or write the value into the state. In the same project, no static
/// constructor may assign the field, and its initializer, if it has one, must obey the same rules. A parameter
/// of the enclosing method that carries <see cref="AgentRouteAttribute"/> is not a capture, so a wrapper may
/// call its own route parameter, as in
/// <c>g.Until(s =&gt; done(s) &amp;&amp; s.Round &lt; 9)</c>, because the analyzer checks the route that each
/// caller passes. If the wrapper assigns that parameter, a lambda that reads it is <c>BW0027</c>, and passing it
/// on is <c>BW0031</c>.</description></item>
/// <item><description><c>BW0028</c>: the route reads a source of change: the clock
/// (<see cref="DateTime.UtcNow"/>, <see cref="TimeProvider"/>, <c>Stopwatch</c>, <see cref="Environment.TickCount"/>),
/// <see cref="Random"/>, <see cref="Guid.NewGuid"/>, <c>Enumerable.Shuffle</c>, a hash seeded per process
/// (<see cref="HashCode"/>, and <c>GetHashCode</c> except on a primitive, <see cref="decimal"/>,
/// <see cref="Half"/>, an enum, a date, time, <see cref="Guid"/>, <see cref="Index"/>, or <see cref="Version"/>
/// value, or a nullable of one), I/O (files,
/// directories, streams, readers and writers, sockets, <c>HttpClient</c>,
/// <c>Dns</c>, <see cref="Console"/>), or the environment (<see cref="Environment"/>, <see cref="AppContext"/>,
/// <see cref="OperatingSystem"/>, <c>CultureInfo.CurrentCulture</c>, <see cref="TimeZoneInfo.Local"/>,
/// <see cref="DateTime.ToLocalTime"/>, a <see cref="DateTime"/> converted to a <see cref="DateTimeOffset"/>,
/// <c>Activity.Current</c>, <c>Path.GetTempPath</c>,
/// <c>Path.GetFullPath</c>). Constants, enums, and pure helpers in <c>System.IO</c> and <c>System.Net</c> are
/// allowed: <c>HttpStatusCode.TooManyRequests</c>, <c>HttpMethod.Get</c>, <c>MediaTypeNames.Application.Pdf</c>,
/// <c>Path.GetExtension</c>, <c>Path.Combine</c>, <c>WebUtility</c>, and <c>IPAddress.TryParse</c>. Another
/// compiled call that the lists do not name is <c>BW0031</c>.</description></item>
/// <item><description><c>BW0029</c>: the route writes: it assigns a field, a property, an array element, an
/// event, or a <c>ref</c> local, passes one as an <c>out</c> or <c>ref</c> argument, or calls a mutating method
/// such as <c>List.Add</c>, <c>StringBuilder.Append</c>, <c>Array.Sort</c>, <c>Span.Sort</c>, or a copy or read
/// into the state (<c>CopyTo</c>, <c>TryFormat</c>, <c>Convert.ToBase64CharArray</c>, <c>StringReader.Read</c>).
/// A route may change an object that it makes itself: assigning a local, a <c>with</c> expression, an object or
/// collection initializer, a field or property of a struct in a local, a mutating method of a struct in a local
/// or parameter, and a mutating call on a local that starts as a new object and that nothing assigns again are
/// allowed. A new object is a <c>new</c> with no arguments, a <c>new</c> of a
/// <c>System.Collections.Generic</c> collection, an <c>ObservableCollection</c>, or a <c>StringBuilder</c>
/// (these copy their arguments), a <c>new</c> of a class whose constructor and base classes are in the same
/// project, an array, a <c>stackalloc</c>, a collection expression, the result of <c>ToList</c>,
/// <c>ToArray</c>, <c>ToBuilder</c>, <c>CreateBuilder</c>, or <c>Split</c>, the <c>Clone</c> of an array, or a
/// span over one of these. A method or local function in the same project that the route calls on such an
/// object, or passes it to, may change it. It may also change a <c>readonly</c> field, or a get-only
/// auto-property that is not virtual or an override, of such an object, when the member's initializer makes a
/// new object and no constructor or <c>init</c> accessor assigns the member. A write through a local that holds
/// the state, such as <c>var items = s.Items; items.Add(x);</c>, is an error.</description></item>
/// <item><description><c>BW0030</c>: the route blocks: <c>Task.Result</c>, <c>Task.Wait</c>,
/// <c>GetAwaiter().GetResult()</c>, <c>Thread</c>, <c>lock</c>, <c>Interlocked</c>, or another
/// synchronization primitive.</description></item>
/// <item><description><c>BW0031</c>: the route calls code that the analyzer cannot see is pure, or it is a
/// delegate value instead of a lambda or method group. A parameter that itself carries
/// <see cref="AgentRouteAttribute"/> may be passed on, because the analyzer checks the routes passed to
/// it.</description></item>
/// </list>
/// <para>
/// A method, property getter, operator, or constructor in the same project is read and checked by the same
/// rules, to a depth of four calls. A constructor is read with the base constructor and the initializers that
/// it runs. A call to a virtual, abstract, or interface member declared in the same
/// project reads each override and implementation in the project. Inside a body, its own parameters and
/// locals are allowed, and a constructor or setter may assign the object it builds. A call into a compiled
/// library is allowed for the known pure APIs: <c>System.Linq.Enumerable</c> and lookups, <see cref="string"/>,
/// <see cref="Math"/>, <c>BitOperations</c>, the primitive and date and time value types, the immutable and
/// frozen collections, the read members of the collection types (<c>Count</c>, <c>Contains</c>,
/// <c>TryGetValue</c>, an indexer read, <c>ForEach</c>, <c>Clone</c>, and so on), the read members of spans,
/// <c>FormattableString</c>, <c>==</c> and <c>!=</c> of <see cref="Type"/>,
/// <c>JsonElement</c>, <see cref="System.Text.Encoding"/> except the overloads of <c>GetBytes</c> and
/// <c>GetChars</c> that write into a buffer, the members that <c>StringReader</c> declares (<c>ReadLine</c>,
/// <c>ReadToEnd</c>, <c>Read</c>, <c>Peek</c>), <c>Debug.Assert</c>, the guard clauses such
/// as <c>ArgumentNullException.ThrowIfNull</c>, <see cref="IComparable{T}.CompareTo"/> and
/// <see cref="IEquatable{T}.Equals"/> on a constrained type parameter, <c>Equals</c> and <c>ToString</c> of
/// any struct, and the equality members of a record. A new object of a compiled type and a call of a delegate
/// are allowed too, unless a rule above names them. A property read of a compiled type is allowed unless it
/// is a source of change or it blocks, so a route may read the properties of a state type that another
/// assembly declares.
/// </para>
/// <para>
/// A method marked <see cref="AgentPureAttribute"/> is trusted without a check, before the lists above. A mark
/// on a virtual, abstract, or interface member trusts every override and implementation of it, whichever type
/// the call names. A mark on one override or implementation trusts that one and the overrides of it only. A
/// call of a method that a compiled library declares, that carries no mark, and that the lists above do not
/// name, is <c>BW0031</c>, because it can have
/// implementations that the analyzer cannot see; call it from a method marked
/// <see cref="AgentPureAttribute"/>.
/// </para>
/// <para>
/// The analyzer cannot see into reflection, a delegate stored in the state, a method marked
/// <see cref="AgentPureAttribute"/> by mistake, an override in another assembly, an override in the same
/// project of a member that a compiled type declares when the route calls it through the compiled type (such
/// as <c>ToString</c> through <see cref="object"/>, or <see cref="IComparer{T}.Compare"/> of a comparer that a
/// route passes to LINQ), a static abstract member called through a type parameter, a static property of a
/// compiled type that the lists above do not name, the initializer of a <c>static readonly</c> field that a
/// compiled library declares, a derived record with mutable state in a <c>static readonly</c> field whose
/// type is a record that is not sealed, or an item that a collection initializer adds to a compiled collection
/// that keeps the list it is made with (<c>new Collection&lt;T&gt;(list) { x }</c>) or to a member of an object
/// made with arguments. It does not flag formatting or comparison that reads the current culture
/// (<c>ToUpper()</c>, <c>ToString()</c> of a number, ordering strings), a <c>Path</c> result that depends on
/// the directory separator of the operating system (<c>Path.Combine</c>, <c>Path.DirectorySeparatorChar</c>),
/// or the order of an immutable hashed set or dictionary of strings, which changes from process to process;
/// use the invariant overloads, <c>/</c> as the separator, and an ordered collection.
/// It does not read a <c>with</c> clone, a <c>foreach</c> enumerator, or a <c>Deconstruct</c> method, and it does
/// not check a route in generated code. The attribute marks only the parameter that carries it, so a builder
/// that implements or overrides a method with a route parameter must mark its own parameter too. Work around a
/// false positive with <see cref="AgentPureAttribute"/> on a pure helper rather than with
/// <c>#pragma warning disable</c>. Of nested calls that the analyzer cannot see, it reports only the innermost,
/// so a suppressed <c>BW0031</c> also hides the unknown calls around it, though not the other errors there. A
/// suppressed <c>BW0027</c> to <c>BW0030</c> hides the errors of the expression around it. Each message names
/// its fix; most move the impure part into a node that writes its result into the state.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public sealed class RepeatBuilder&lt;TState&gt;
/// {
///     public RepeatBuilder&lt;TState&gt; Until([AgentRoute] Func&lt;TState, bool&gt; done) { /* ... */ return this; }
/// }
///
/// repeat.Until(s =&gt; s.Findings.Count(f =&gt; f.Score &gt; 0.8m) &gt;= 3);   // OK: LINQ over the state
/// repeat.Until(s =&gt; DateTime.UtcNow &gt; s.Deadline);
/// // error BW0028: The route reads the clock (DateTime.UtcNow). A rerun would route differently.
/// //   Compare the time in a node and store the result, or use WaitFor with a timeout.
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Parameter, Inherited = false)]
public sealed class AgentRouteAttribute : Attribute;
