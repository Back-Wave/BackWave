using BackWave.Pro.Agents;

namespace BackWave.Tests.Agents.Charting;

public sealed record PressDraft(bool Approved = false, bool Escalated = false);

public sealed class WriteDraftNode : IAgentStep<PressDraft>
{
    public ValueTask<PressDraft> RunAsync(PressDraft state, AgentContext context) => ValueTask.FromResult(state);
}

public sealed class EscalateNode : IAgentStep<PressDraft>
{
    public ValueTask<PressDraft> RunAsync(PressDraft state, AgentContext context) => ValueTask.FromResult(state with { Escalated = true });
}

public sealed class PublishNode : IAgentStep<PressDraft>
{
    public ValueTask<PressDraft> RunAsync(PressDraft state, AgentContext context) => ValueTask.FromResult(state);
}

public sealed class ArchiveNode : IAgentStep<PressDraft>
{
    public ValueTask<PressDraft> RunAsync(PressDraft state, AgentContext context) => ValueTask.FromResult(state);
}

public sealed class PressReleaseAgent : IAgent<PressDraft>
{
    public static AgentDefinition Definition { get; } = AgentGraph<PressDraft>
        .Create("press-release")
        .Repeat(revise => revise
            .Then<WriteDraftNode>()
            .WaitFor<EditorReview>(
                timeout: TimeSpan.FromDays(2),
                onSignal: (s, review) => s with { Approved = review.Approved },
                onTimeout: late => late.Then<EscalateNode>())
            .Until(s => s.Approved || s.Escalated)
            .MaxIterations(3))
        .Branch(branch => branch
            .When(s => s.Approved).Then<PublishNode>()
            .Otherwise().Then<ArchiveNode>())
        .Build();
}
