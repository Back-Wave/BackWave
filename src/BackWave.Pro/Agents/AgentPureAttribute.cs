namespace BackWave.Pro.Agents;

/// <summary>
/// States that a method is pure: for the same arguments it returns the same result, and it reads no clock,
/// random source, I/O, environment, or mutable static state, writes nothing, and blocks on nothing. A route
/// (a lambda passed to an <see cref="AgentRouteAttribute"/> parameter) may call it, and the BackWave analyzer
/// trusts the mark without reading the method's body.
/// </summary>
/// <remarks>
/// Use it on a method in a compiled library that a route calls, or on a method whose body the analyzer cannot
/// check, such as one that calls a compiled helper that it knows nothing about. The analyzer does not verify
/// the claim, so a reviewer must. A method marked by mistake makes a rerun from a checkpoint route
/// differently from the first run.
/// </remarks>
/// <example>
/// <code>
/// public static class Scoring
/// {
///     // Regex is compiled code the analyzer does not know, so the method states that it is pure.
///     [AgentPure]
///     public static bool LooksLikeOrderId(string text) =&gt; OrderId.IsMatch(text);
///
///     private static readonly Regex OrderId = new("^ord-[0-9]+$");
/// }
///
/// branch.When(s =&gt; Scoring.LooksLikeOrderId(s.Reference));   // OK: the analyzer trusts [AgentPure]
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class AgentPureAttribute : Attribute;
