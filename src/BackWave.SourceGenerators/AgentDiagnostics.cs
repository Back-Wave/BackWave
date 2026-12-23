using Microsoft.CodeAnalysis;

namespace BackWave.SourceGenerators;

internal static class AgentDiagnostics
{
    private const string Category = "BackWave";

    public static readonly DiagnosticDescriptor InvalidAgentClass = new(
        "BW0020",
        "Invalid [Agent] class",
        "[Agent] class '{0}' {1}",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor StartNode = new(
        "BW0021",
        "An agent needs exactly one start node",
        "Agent '{0}' must mark exactly one [AgentNode] with Start = true, and it marks {1}",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor InvalidAgentMember = new(
        "BW0022",
        "Invalid [AgentNode] method or reserved member name",
        "{0} '{1}' {2}",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor NodeWithoutAgent = new(
        "BW0023",
        "[AgentNode] outside an [Agent] class",
        "[AgentNode] method '{0}' is in a class without [Agent], so it is never a node. Add [Agent(\"name\")] to the class, or remove [AgentNode].",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor InvalidAgentSignal = new(
        "BW0024",
        "Invalid [AgentSignal] record",
        "[AgentSignal] type '{0}' {1}",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor SharedSignalName = new(
        "BW0025",
        "Two [AgentSignal] records share a signal name",
        "[AgentSignal] type '{0}' has the signal name '{1}', and {2} has it too. An agent whose JsonSerializerContext lists both cannot tell them apart, because a waiting node takes a signal by its name. Give each signal its own name, unless each belongs to a different agent.",
        Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor InvalidEffect = new(
        "BW0026",
        "Invalid [Effect] record",
        "[Effect] type '{0}' {1}",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor RouteCaptures = new(
        "BW0027",
        "A route captures nothing",
        "The route captures '{1}'{0}. A route can read only its state. {2}.",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor RouteReadsChange = new(
        "BW0028",
        "A route reads no source of change",
        "The route reads {1} ({2}){0}. A rerun would route differently. {3}.",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor RouteWrites = new(
        "BW0029",
        "A route writes nothing",
        "The route changes state ({1}){0}. Return a new value with 'with' in a node.",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor RouteBlocks = new(
        "BW0030",
        "A route blocks on nothing",
        "The route blocks ({1}){0}. A route must return at once. Await the work in a node and store the result in the state.",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor RouteCallsUnknown = new(
        "BW0031",
        "A route calls only code that the analyzer can see is pure",
        "The route calls '{1}'{0}, which {2}. {3}.",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);
}
