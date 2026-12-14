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
}
