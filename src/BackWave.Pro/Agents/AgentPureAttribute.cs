namespace BackWave.Pro.Agents;

/// <summary>
/// States that a method is pure: for the same arguments it returns the same result, and it reads no clock,
/// random source, I/O, environment, or mutable static state, writes nothing, and blocks on nothing. A route
/// (a lambda passed to an <see cref="AgentRouteAttribute"/> parameter) may call it, and the BackWave analyzer
/// trusts the mark without reading the method's body.
/// </summary>
/// <remarks>
/// <para>
/// Use it on a method in a compiled library that a route calls, or on a method whose body the analyzer cannot
/// check, such as one that calls a compiled helper that it knows nothing about. The analyzer does not verify
/// the claim, so a reviewer must. A method marked by mistake makes a rerun from a checkpoint route
/// differently from the first run.
/// </para>
/// <para>
/// Put the mark on the method or property getter that the route calls, or on a method that the route reaches
/// through other calls. A constructor cannot carry the mark, so make the object in a marked method. For a
/// property, mark its getter: <c>public bool Ready { [AgentPure] get =&gt; ...; }</c>, also on a
/// static auto-property. The analyzer trusts the mark before it applies its lists, so a marked
/// <c>GetHashCode</c> override is trusted too. A mark on a virtual, abstract, or interface member trusts every
/// override and implementation of it, whichever type the call names. A mark on one override or implementation
/// trusts only that one and the overrides of it, and the analyzer still reads each other override and
/// implementation in the project. Mark the getter of an interface or abstract property that the route reads
/// when nothing in the project implements it, as in <c>int Round { [AgentPure] get; }</c>. Without the mark,
/// the analyzer finds no body to read and reports <c>BW0031</c>.
/// </para>
/// <para>
/// A call through an unmarked member that a compiled library declares, and that the analyzer does not list as
/// a known pure API, is not trusted, even when the project's implementation of it is marked, because the
/// library can have implementations that the analyzer cannot see. Call it from a method marked
/// <see cref="AgentPureAttribute"/> instead.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public static class Scoring
/// {
///     // Regex is compiled code the analyzer does not know, so the method states that it is pure.
///     [AgentPure]
///     public static bool LooksLikeOrderId(string text) =&gt; OrderId.IsMatch(text);
///
///     // Without a timeout argument, Regex reads its default match timeout from the AppContext.
///     private static readonly Regex OrderId = new("^ord-[0-9]+$", RegexOptions.None, Regex.InfiniteMatchTimeout);
/// }
///
/// // repeat is a builder whose Until method takes a parameter marked [AgentRoute].
/// repeat.Until(s =&gt; Scoring.LooksLikeOrderId(s.Reference));   // OK: the analyzer trusts [AgentPure]
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class AgentPureAttribute : Attribute;
