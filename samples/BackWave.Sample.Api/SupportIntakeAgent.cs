using BackWave.Pro.Agents;

namespace BackWave.Sample.Api;

public enum TicketSeverity
{
    Question,
    Outage,
    Spam,
}

public sealed record SupportTicket(string TicketId, string Text, TicketSeverity Severity, IReadOnlyList<string> Log);

/// <summary>
/// A support-intake agent written as a graph, with no AI in it: it classifies a ticket, pages the on-call
/// engineer for an outage, fails a spam ticket, drafts a reply to anything else, and closes the ticket. Each step
/// is a small class that takes the ticket and returns it, and never names what runs next. The graph decides.
/// </summary>
public sealed class SupportIntakeAgent : IAgent<SupportTicket>
{
    public static AgentDefinition Definition { get; } = AgentGraph<SupportTicket>
        .Create("support-intake")
        .Then<ClassifyTicketNode>()
        .Branch(branch => branch
            .When(t => t.Severity == TicketSeverity.Outage)
                .Then<PageOnCallNode>()
            .When(t => t.Severity == TicketSeverity.Spam)
                .Fail(t => $"ticket {t.TicketId} is spam")
            .Otherwise()
                .Then<DraftReplyNode>())
        .Then<CloseTicketNode>()
        .Build();
}

/// <summary>Sorts a ticket by keyword. A real app puts a classifier or a model behind this step.</summary>
public sealed class ClassifyTicketNode : IAgentStep<SupportTicket>
{
    public ValueTask<SupportTicket> RunAsync(SupportTicket ticket, AgentContext context)
    {
        var text = ticket.Text.ToLowerInvariant();
        var severity = text.Contains("down") || text.Contains("outage") ? TicketSeverity.Outage
            : text.Contains("free money") ? TicketSeverity.Spam
            : TicketSeverity.Question;
        return ValueTask.FromResult(ticket with { Severity = severity, Log = [.. ticket.Log, $"classified as {severity}"] });
    }
}

public sealed class PageOnCallNode : IAgentStep<SupportTicket>
{
    public ValueTask<SupportTicket> RunAsync(SupportTicket ticket, AgentContext context)
        => ValueTask.FromResult(ticket with { Log = [.. ticket.Log, "paged the on-call engineer"] });
}

public sealed class DraftReplyNode : IAgentStep<SupportTicket>
{
    public ValueTask<SupportTicket> RunAsync(SupportTicket ticket, AgentContext context)
        => ValueTask.FromResult(ticket with { Log = [.. ticket.Log, "drafted a reply from the help center"] });
}

public sealed class CloseTicketNode : IAgentStep<SupportTicket>
{
    public ValueTask<SupportTicket> RunAsync(SupportTicket ticket, AgentContext context)
        => ValueTask.FromResult(ticket with { Log = [.. ticket.Log, "closed the ticket"] });
}
