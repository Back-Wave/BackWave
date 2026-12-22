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
/// <c>this</c>, or a static field. A <c>const</c>, an enum member, and a <c>static readonly</c> field of an
/// immutable type (a primitive, <see cref="string"/>, <see cref="decimal"/>, an enum, <see cref="TimeSpan"/>,
/// <see cref="DateTime"/>, <see cref="DateTimeOffset"/>, <see cref="Guid"/>, or an immutable or frozen
/// collection of such types) are allowed. In the same project, the field must have an initializer where it
/// is declared, and the initializer must obey the same rules.</description></item>
/// <item><description><c>BW0028</c>: the route reads a source of change: the clock
/// (<see cref="DateTime.UtcNow"/>, <see cref="TimeProvider"/>, <c>Stopwatch</c>, <see cref="Environment.TickCount"/>),
/// <see cref="Random"/>, <see cref="Guid.NewGuid"/>, a hash seeded per process (<c>GetHashCode</c>, except on a
/// number, an enum, or a date, time, or <see cref="Guid"/> value), I/O (<c>System.IO</c>, <c>System.Net</c>, <see cref="Console"/>), or the environment
/// (<see cref="Environment"/>, <c>CultureInfo.CurrentCulture</c>, <see cref="TimeZoneInfo.Local"/>,
/// <see cref="DateTime.ToLocalTime"/>).</description></item>
/// <item><description><c>BW0029</c>: the route writes: it assigns a field, a property, an array element, or an
/// event, passes one as an <c>out</c> or <c>ref</c> argument, or calls a mutating collection method such as
/// <c>List.Add</c>. Assigning a new local, a <c>with</c> expression, and an object or collection initializer
/// on a new object are allowed.</description></item>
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
/// rules, to a depth of four calls. A call to a virtual, abstract, or interface member declared in the same
/// project reads each override and implementation in the project. Inside a body, its own parameters and locals are allowed, and a
/// constructor or setter may assign the object it builds. A call into a compiled library is allowed for the
/// known pure APIs: <c>System.Linq.Enumerable</c>, <see cref="string"/>, <see cref="Math"/>, the primitive and
/// date and time value types, the immutable and frozen collections, the read members of the collection types
/// (<c>Count</c>, <c>Contains</c>, <c>TryGetValue</c>, an indexer read, and so on), and the equality members
/// of a record or a struct. A new object of a compiled type and a call of a delegate are allowed too, unless a
/// rule above names them. A property read of a compiled type is allowed unless it is a source of change or it
/// blocks, so a route may read the properties of a state type that another assembly declares. A method marked
/// <see cref="AgentPureAttribute"/> is trusted without a check.
/// </para>
/// <para>
/// The analyzer cannot see into reflection, a delegate stored in the state, a method marked
/// <see cref="AgentPureAttribute"/> by mistake, an override in another assembly, or an override in the same
/// project of a member that a compiled type declares, such as <c>ToString</c>. It does not flag formatting
/// or comparison that reads the current culture (<c>ToUpper()</c>, <c>ToString()</c> of a number, ordering
/// strings), or the order of a hashed set or dictionary of strings, which changes from process to process;
/// use the invariant overloads and an ordered collection. It does not read a base class constructor, a
/// <c>with</c> clone, a <c>foreach</c> enumerator, or a <c>Deconstruct</c> method. The fix for each error is the
/// same: move the impure part into a node, and have the node write its result into the state.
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
