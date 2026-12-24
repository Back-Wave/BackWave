using BackWave.Pro.Agents;

namespace BackWave.Sample.Api;

public sealed record OnboardingState(string Company, int DatabaseSeconds, string? Note);

[Agent("onboarding")]
public sealed partial class OnboardingAgent
{
    [AgentNode(Start = true)]
    public NodeResult<OnboardingState> Provision(OnboardingState state)
        => StartChild<ProvisionWorkspaceAgent, OnboardingState>(state, state, then: Next.Welcome, ScopeAttributes.Empty.With("plan", "enterprise"));

    [AgentNode]
    public NodeResult<OnboardingState> Welcome(OnboardingState state) => Complete(state with { Note = $"welcomed {state.Company}" });
}

[Agent("provision-workspace")]
public sealed partial class ProvisionWorkspaceAgent
{
    [AgentNode(Start = true)]
    public NodeResult<OnboardingState> CreateDatabase(OnboardingState state)
        => StartChild<CreateTenantDbAgent, OnboardingState>(state, state, then: Next.Done);

    [AgentNode]
    public NodeResult<OnboardingState> Done(OnboardingState state) => Complete(state with { Note = $"workspace ready for {state.Company}" });
}

[Agent("create-tenant-db")]
public sealed partial class CreateTenantDbAgent
{
    [AgentNode(Start = true)]
    public NodeResult<OnboardingState> Create(OnboardingState state)
        => Delay(TimeSpan.FromSeconds(state.DatabaseSeconds), Next.Ready(state));

    [AgentNode]
    public NodeResult<OnboardingState> Ready(OnboardingState state) => Complete(state with { Note = $"database ready for {state.Company}" });
}
