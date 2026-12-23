namespace BackWave.Pro.Agents;

/// <summary>
/// Marks a delegate parameter as a route: a function that decides where an agent goes next from the
/// committed state alone. The BackWave analyzer checks each lambda, anonymous method, or method group
/// passed to the parameter, and fails the build when the route is not a pure function of its arguments.
/// A rerun from a checkpoint then routes the same way, and the stored state explains every edge.
/// </summary>
/// <remarks>
/// <para>
/// Every route parameter of the graph builder carries it: the condition of
/// <see cref="AgentBranchBuilder{TState}.When"/>, <see cref="AgentBranchArm{TState}.When"/>, and
/// <see cref="AgentLoop{TState}.Until"/>, the reason of <see cref="AgentBranchArm{TState}.Fail"/> and
/// <see cref="AgentTimeoutPath{TState}.Fail"/>, the <c>onSignal</c> fold of
/// <see cref="AgentChain{TState, TChain}.WaitFor{TSignal}"/>, the effect factory and the <c>onOutcome</c> fold of
/// <see cref="AgentChain{TState, TChain}.Propose{TEffect, TResult}"/>, and the <c>start</c> and <c>onEnd</c> of
/// <see cref="AgentChain{TState, TChain}.Child{TAgent, TChildState}"/>. The predicate of
/// <see cref="AgentGraph{TState}.RequireApproval{TEffect}"/> is a policy, not a route, so it does not carry it: the
/// decision record keeps each answer that a policy gives.
/// </para>
/// <para>
/// The analyzer reports the errors below. Each list of API names in these remarks gives examples. The
/// analyzer holds longer lists, so an API that these remarks do not name can still be an error or be
/// allowed. The same project, in these remarks, is the project that holds the route. A method in another project
/// of your solution is compiled code to the analyzer, as a method of a library is.
/// </para>
/// <list type="bullet">
/// <item><description><c>BW0027</c>: the route captures a value. This includes a local, a parameter of the enclosing
/// method, <c>this</c> (also through a call of an instance method), a static field, a static auto-property in
/// the same project with a setter, or a <c>static readonly</c> field or get-only static auto-property that does
/// not hold an immutable value.</description></item>
/// <item><description><c>BW0028</c>: the route reads or calls a member that the analyzer lists as a source of
/// change. Examples: the clock (<see cref="DateTime.UtcNow"/>, <see cref="DateTime.Now"/>,
/// <see cref="DateTime.Today"/>, <see cref="DateTimeOffset.UtcNow"/>, <see cref="TimeProvider"/>,
/// <c>Stopwatch</c>, <see cref="Environment.TickCount"/>), a random source (<see cref="Random"/>,
/// <c>RandomNumberGenerator</c>, <see cref="Guid.NewGuid"/>, <c>Guid.CreateVersion7</c>,
/// <c>Enumerable.Shuffle</c>, <c>Path.GetRandomFileName</c>), a hash seeded per process
/// (<see cref="HashCode"/>, and <c>GetHashCode</c> of a type whose hash changes from process to process), I/O
/// (<c>File</c>,
/// <c>Directory</c>, <c>FileInfo</c>, <c>DriveInfo</c>, <c>Stream</c>, <c>TextReader</c>, <c>TextWriter</c>,
/// <c>Path.Exists</c>, <see cref="Console"/>, <c>HttpClient</c>, <c>Socket</c>, <c>Dns</c>, <c>WebSocket</c>),
/// and the environment (<see cref="Environment"/>, <see cref="AppContext"/>, <see cref="AppDomain"/>,
/// <see cref="OperatingSystem"/>, <c>RuntimeInformation</c>, <c>CultureInfo.CurrentCulture</c>,
/// <c>CultureInfo.CurrentUICulture</c>, <see cref="TimeZoneInfo.Local"/>, <c>Activity.Current</c>,
/// <c>CredentialCache</c>, <see cref="DateTime.ToLocalTime"/>, <see cref="DateTime.ToUniversalTime"/>,
/// <see cref="DateTimeOffset.LocalDateTime"/>, a <see cref="DateTime"/> converted to a
/// <see cref="DateTimeOffset"/>, <c>Path.GetTempPath</c>, <c>Path.GetFullPath</c>,
/// <c>Path.GetRelativePath</c>, <c>Encoding.GetEncoding</c>, <c>Encoding.GetEncodings</c>,
/// <c>Encoding.RegisterProvider</c>). Some types are listed whole, such as <c>Stream</c>. A type that derives
/// from one is covered too, such as <c>FileStream</c> and <c>StreamReader</c>, unless the analyzer lists the
/// derived type as pure, as it lists the members that <c>StringReader</c> declares itself. A member that
/// <c>StringReader</c> inherits, such as <c>Dispose</c> or <c>ReadBlock(char[], int, int)</c>, is <c>BW0028</c>. A
/// listed member is <c>BW0028</c> also when the rest of
/// its type is known pure, as <see cref="DateTime.Now"/> and <c>Path.Exists</c> are.</description></item>
/// <item><description><c>BW0029</c>: the route writes. This includes an assignment, <c>++</c>, or <c>+=</c> to a
/// <c>ref</c> local, or to a field, a property, or an array element of an object that the route did not make,
/// one of these passed as an <c>out</c> or <c>ref</c> argument, any <c>+=</c> or <c>-=</c> on an event, or a call that
/// the
/// analyzer lists as a write, such as <c>List&lt;T&gt;.Add</c>,
/// <c>StringBuilder.Append</c>, <c>Array.Sort</c>, <c>MemoryExtensions.Sort</c>, or
/// <c>ImmutableArray&lt;T&gt;.Builder.Add</c>, on an object that the route did not make. A call that writes into
/// a buffer argument is a write too, such as <c>int.TryFormat</c>, <c>Array.CopyTo</c>,
/// <c>Convert.ToBase64CharArray</c>, and
/// <c>StringReader.Read</c>, unless the route made the buffer.</description></item>
/// <item><description><c>BW0030</c>: the route blocks. This is any member that a type in
/// <c>System.Threading.Tasks</c> declares, such as <c>Task.Result</c>, <c>Task.Wait</c>,
/// <c>Task.IsCompleted</c>, or <c>Task.FromResult</c>, any member of a type that the analyzer lists as
/// blocking, such as <c>TaskAwaiter.GetResult</c>, <c>Thread</c>, <c>Interlocked</c>, <c>Monitor</c>,
/// <c>SemaphoreSlim</c>, or <c>ImmutableInterlocked</c>, and a <c>lock</c> statement.</description></item>
/// <item><description><c>BW0031</c>: the route calls code that the analyzer cannot see is pure. This includes a call
/// of a compiled method that is not a known pure API and carries no <see cref="AgentPureAttribute"/>, a call
/// of a member in the same project that has no body the analyzer can read, a call more than four calls deep,
/// <c>dynamic</c>, a function pointer, and a delegate value passed in place of a lambda or method group. A
/// member with no body includes an abstract or interface method or property declared in the same project that
/// nothing in the project overrides or implements. So
/// <c>static RepeatBuilder&lt;T&gt; Retry&lt;T&gt;(RepeatBuilder&lt;T&gt; r) where T : IHasRound =&gt; r.Until(s =&gt;
/// s.Round &gt; 3)</c>
/// is <c>BW0031</c> when <c>IHasRound</c> is declared in the project and the state types that implement it are
/// in another assembly. Mark the getter, as in <c>int Round { [AgentPure] get; }</c>, which trusts every
/// implementation of it.</description></item>
/// </list>
/// <para>
/// What a route may read. A route may read the properties of its state, also of a state type that another
/// assembly declares. A property getter in the same project is read and checked like other code of the
/// project, so a computed property such as <c>bool Late =&gt; DateTime.UtcNow &gt; Deadline</c> is
/// <c>BW0028</c>. A read of a property of a compiled type, or of an instance field, is allowed unless the
/// member is a source of change (<c>BW0028</c>) or a blocking type declares it (<c>BW0030</c>). So reads of
/// <c>List&lt;T&gt;.Count</c>, <c>ImmutableArray&lt;T&gt;.Builder.Count</c>, and <c>HttpMethod.Get</c> are
/// allowed, and a read of <c>RuntimeInformation.OSDescription</c> or <see cref="AppDomain.CurrentDomain"/> is
/// <c>BW0028</c>. A <c>const</c>, an enum member such as <c>HttpStatusCode.TooManyRequests</c>, <c>nameof</c>,
/// and a <c>static readonly</c> field that an immutable or frozen collection type declares, such as
/// <c>ImmutableArray&lt;T&gt;.Empty</c>, are allowed. A <c>static readonly</c> field or a get-only static
/// auto-property is allowed when it holds an immutable value. An immutable type is a primitive,
/// <see cref="string"/>, <see cref="decimal"/>, an enum, or a type that the analyzer lists as immutable, such
/// as <see cref="TimeSpan"/>, <see cref="DateTime"/>, <see cref="Guid"/>, <see cref="Version"/>,
/// <see cref="Uri"/>, and <see cref="StringComparer"/>. An immutable or frozen collection, a tuple, a
/// <c>KeyValuePair</c>, or a nullable value is immutable when its type arguments are. A struct in the same
/// project is immutable when its fields and properties, computed ones included, are all of immutable types. A
/// record or sealed class in the same project is immutable when its fields and properties, computed ones
/// included, are all read-only (<c>get</c> or <c>init</c>) and of immutable types, and when each of its base
/// classes is in the same project too. A field in the same project typed as an interface or a base type is checked by
/// the type of its
/// initializer's value, so
/// <c>static readonly IEqualityComparer&lt;string&gt; Names = StringComparer.Ordinal</c> is allowed. In the same
/// project, no static constructor may assign the field, and its initializer, if it has one, must obey the same
/// rules as a route.
/// </para>
/// <para>
/// What a route may make and change. A new local, a <c>with</c> expression, an object or collection
/// initializer, a collection expression, and a pattern are allowed. A route may assign a local, change a field
/// or property of a struct in a local, and call a mutating method that the same project declares on a struct
/// in a local or parameter. It may
/// also call a mutating method on a local that starts as a new object and that nothing assigns again. A new
/// object is one of these: a <c>new</c> with no arguments, a <c>new</c> of a <c>System.Collections.Generic</c>
/// type, <c>ObservableCollection&lt;T&gt;</c>, or <c>StringBuilder</c>, a <c>new</c> of a class whose
/// constructor and base classes are in the same project, an array, a <c>stackalloc</c>, a collection
/// expression, the result of a method that the analyzer lists as making a new collection, such as
/// <c>Enumerable.ToList</c> or <c>ImmutableArray&lt;T&gt;.ToBuilder</c>, an array that a known pure compiled
/// method returns, such as <c>Enumerable.ToArray</c> or <c>string.Split</c>, the <c>Clone</c> of an array, or a
/// span over one of these. A method or local function in the same project that the route passes such an
/// object to, or calls on it, may change it too. So may a <c>readonly</c> field of that object, or a get-only
/// auto-property of it that is not virtual, abstract, or an override, when only its initializer sets it and
/// the initializer makes a new object. A write through a local that holds the state, such as
/// <c>var items = s.Items; items.Add(x);</c>, is <c>BW0029</c>.
/// </para>
/// <para>
/// What a route may call. A method, property getter, operator, or constructor in the same project is read and
/// checked by the same rules, to a depth of four calls. A constructor is read with the base constructor and
/// the initializers that it runs. A call to a virtual, abstract, or interface member declared in the same
/// project reads each override and implementation in the project. Inside a body, its own parameters and
/// locals are allowed, and a constructor or setter may assign the object it builds. A call of a compiled
/// method is allowed only when the analyzer lists it as pure or the method carries
/// <see cref="AgentPureAttribute"/>. A call of any other compiled method is <c>BW0031</c>, or <c>BW0028</c>,
/// <c>BW0029</c>, or <c>BW0030</c> when one of those rules names it. Examples of known pure APIs: the members of
/// <c>Enumerable</c>, <see cref="string"/>, <see cref="Math"/>, <see cref="Convert"/>, <c>BitOperations</c>,
/// <see cref="int"/>, <see cref="double"/>, <see cref="decimal"/>, and the other built-in number types,
/// <see cref="DateTime"/>, <see cref="TimeSpan"/>, <see cref="Guid"/>, <see cref="FormattableString"/>,
/// <c>JsonElement</c>, <c>Path</c>, <c>WebUtility</c>, <c>IPAddress</c>, the members that
/// <c>StringReader</c> declares, <see cref="System.Text.Encoding"/>, <see cref="IEquatable{T}"/>, and <see
/// cref="IComparable{T}"/>, and single
/// members such as <c>Debug.Assert</c> and <c>ArgumentNullException.ThrowIfNull</c>. The members of the
/// immutable and frozen collections, such as <c>ImmutableArray&lt;T&gt;</c> and
/// <c>FrozenDictionary&lt;TKey, TValue&gt;</c>, are pure, and their builders follow the collection rule below. A
/// member of a known pure type is still an error when another rule names it: a source of change, such as
/// <see cref="DateTime.Now"/>, <c>Path.GetTempPath</c>, or <c>Encoding.GetEncoding</c>, is <c>BW0028</c>, and a
/// write into a buffer argument is <c>BW0029</c>. An overload of <c>Encoding.GetBytes</c>,
/// <c>Encoding.GetChars</c>, <c>Encoding.TryGetBytes</c>, or <c>Encoding.TryGetChars</c> that writes into a
/// buffer is <c>BW0031</c>.
/// </para>
/// <para>
/// The collection rule. On an array, a <c>Span&lt;T&gt;</c>, a <c>Memory&lt;T&gt;</c>, a <c>StringBuilder</c>, a
/// builder of an immutable collection, or a type of <c>System.Collections</c>,
/// <c>System.Collections.Generic</c>, <c>System.Collections.ObjectModel</c>, or
/// <c>System.Collections.Concurrent</c>, except the types that the analyzer lists as pure, such as
/// <c>KeyValuePair&lt;TKey, TValue&gt;</c>, <c>EqualityComparer&lt;T&gt;</c>, and <c>Comparer&lt;T&gt;</c>, only
/// the methods on the analyzer's collection read list are pure, such
/// as <c>List&lt;T&gt;.Contains</c>, <c>Dictionary&lt;TKey, TValue&gt;.TryGetValue</c>,
/// <c>List&lt;T&gt;.ForEach</c>, <c>Array.Clone</c>, <c>ImmutableArray&lt;T&gt;.Builder.IndexOf</c>, and
/// <c>ImmutableArray&lt;T&gt;.Builder.ToImmutable</c>. A method on the collection write list, such as
/// <c>ImmutableArray&lt;T&gt;.Builder.Add</c>, is <c>BW0029</c> on an object that the route did not make. Each
/// other method of these types is <c>BW0031</c>, such as
/// <c>ImmutableDictionary&lt;TKey, TValue&gt;.Builder.TryGetKey</c> and
/// <c>ImmutableArray&lt;T&gt;.Builder.ItemRef</c>. Their property reads are allowed.
/// </para>
/// <para>
/// A <c>new</c> of a compiled type and a call of a delegate are allowed, unless another rule names them, as
/// <c>BW0028</c> names <c>new Random()</c>. <c>Equals</c>, <c>==</c>, <c>!=</c>, <c>ToString</c>, and
/// <c>CompareTo</c> of a compiled record or struct are allowed unless another rule names them.
/// <c>ValueTask.Equals</c>, for example, is <c>BW0030</c>. <c>Equals</c>, <c>ReferenceEquals</c>, <c>ToString</c>, and <c>GetType</c> of
/// <see cref="object"/> are allowed too. <c>GetHashCode</c> is allowed
/// only on a type whose hash is the same
/// in each process, such as <see cref="int"/>, <see cref="decimal"/>, <see cref="DateTime"/>,
/// <see cref="Guid"/>, an enum, or a nullable of one. On any other type, such as <see cref="string"/>,
/// <see cref="object"/>, <see cref="Int128"/>, or a type in the same project, it is <c>BW0028</c>, unless the
/// override carries <see cref="AgentPureAttribute"/>.
/// </para>
/// <para>
/// A method marked <see cref="AgentPureAttribute"/> is trusted without a read of its body, before every rule
/// above. The receiver and the arguments of the call are still checked. A mark
/// on a virtual, abstract, or interface member trusts every override and implementation of it, whichever type
/// the call names. A mark on one override or implementation trusts that one and the overrides of it only. A
/// call through an unmarked member that a compiled library declares, and that is not a known pure API, is
/// <c>BW0031</c>, even when the project's implementation of it is marked, because the library can have
/// implementations that the analyzer cannot see. Call it from a method marked
/// <see cref="AgentPureAttribute"/>.
/// </para>
/// <para>
/// A parameter of the enclosing method that carries <see cref="AgentRouteAttribute"/> is not a capture, so a
/// wrapper may call its own route parameter, as in <c>g.Until(s =&gt; done(s) &amp;&amp; s.Round &lt; 9)</c>,
/// or pass it on to another route parameter, because the analyzer checks the route that each caller passes.
/// If the wrapper assigns that parameter, a lambda that reads it is <c>BW0027</c>, and passing it on is
/// <c>BW0031</c>. The attribute marks only the parameter that carries it, so a builder that implements or
/// overrides a method with a route parameter must mark its own parameter too.
/// </para>
/// <para>
/// The analyzer rejects some pure code, because it cannot prove that the code is pure. A mutating call on the
/// result of a factory method in the same project, such as <c>var list = Make(); list.Add(x);</c>, is
/// <c>BW0029</c>. A mutating call on a local that the route assigns again, such as after
/// <c>best ??= new()</c>, is <c>BW0029</c>, and so is a mutating call on a local declared in a <c>for</c>
/// initializer, such as <c>for (var sb = new StringBuilder(); ...)</c>. An overload of <c>Encoding.GetBytes</c> or
/// <c>Encoding.GetChars</c>
/// that writes into a buffer is <c>BW0031</c>, even when the buffer is new. A constructor chain in the same
/// project deeper than four calls is <c>BW0031</c>. A <c>static readonly</c> field whose type is a record,
/// struct, or sealed class from a compiled library, and that the analyzer does not list as immutable, is
/// <c>BW0027</c>, because a library shows only its public
/// and protected members. For each of them, move the code into a pure helper and mark the helper
/// <see cref="AgentPureAttribute"/>, or write the value into the state in a node. Prefer that to
/// <c>#pragma warning disable</c>, because a suppression can hide more than the one error. When a
/// subexpression has an error, the analyzer skips some checks of each operation that contains it, such as the
/// call that takes the subexpression as an argument. After a <c>BW0031</c>, it skips only the <c>BW0031</c>
/// errors that those operations report directly, and still reports their other errors and a <c>BW0031</c> that
/// it finds inside a helper that they call. After a <c>BW0027</c> to <c>BW0030</c>, it skips all their checks.
/// In both cases it still checks the other subexpressions beside the one with the error.
/// </para>
/// <para>
/// The analyzer cannot see into these, among others: reflection, a delegate stored in the state, a method marked
/// <see cref="AgentPureAttribute"/> by mistake, an override in another assembly, or an override in the same
/// project of a member that a compiled type declares when the route calls it through the compiled type, such
/// as <c>ToString</c> through <see cref="object"/>, or <see cref="IComparer{T}.Compare"/> of a comparer that a
/// route passes to LINQ. It does not read the implementation of a static abstract property read through a type
/// parameter, such as <c>T.Max</c> where <c>T : IThreshold</c> and <c>IThreshold</c> declares
/// <c>static abstract int Max { get; }</c>, or <c>T.Zero</c> where <c>T : INumber&lt;T&gt;</c>. A static abstract
/// method or operator is checked, so <c>a + b</c> or <c>T.CreateChecked(x)</c> over <c>T : INumber&lt;T&gt;</c> is
/// <c>BW0031</c>. It cannot see a property of a compiled type that its lists do not name, such as
/// <c>Lazy&lt;T&gt;.Value</c>, which runs its factory, the initializer of a <c>static readonly</c> field that a
/// compiled library declares, a derived record with mutable
/// state in a <c>static readonly</c> field whose type is a record that is not sealed, or an item that a
/// collection initializer adds to a compiled collection that keeps the list it is made with
/// (<c>new Collection&lt;T&gt;(list) { x }</c>) or to a member of an object made with arguments. It treats an array
/// that a known pure method returns from the state as a new object, so <c>var a = s.Arrays.First(); a[0] = 1;</c>
/// writes into the state and passes. It does not read the <c>==</c> that the compiler writes for a record, so a
/// route that compares two records of the same project with <c>==</c> passes even when an <c>Equals</c> that the
/// record declares breaks a rule.
/// </para>
/// <para>
/// It does not flag these sources of change, among others: formatting or comparison that reads the current culture,
/// such as <c>string.ToUpper</c>,
/// <c>int.ToString</c>, or <c>string.Compare</c>, a <c>Path</c> result that depends on the directory separator of
/// the operating system, such as <c>Path.Combine</c> or <c>Path.DirectorySeparatorChar</c>, the order of an
/// immutable hashed set or dictionary of strings, which changes from process to process, and a result that can
/// differ between runtime versions or platforms, such as <c>Math.Sin</c> or Unicode data. Use the invariant
/// overloads, <c>/</c> as the separator, an ordered collection when the order decides the route, and a node
/// that computes a platform-dependent result and stores it in the state. It does
/// not read a <c>with</c> clone, a <c>foreach</c> enumerator, or a <c>Deconstruct</c> method, and it does not
/// check a route in generated code.
/// </para>
/// <para>
/// A finding inside a helper is reported at the route's call, and the message names the path, as in
/// <c>through Window.IsOpen</c>, or <c>through Chain.A &gt; Chain.B</c> for a path of more than one call. Each
/// message names its fix. Most fixes move the impure part into a node that writes its result into the state.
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
