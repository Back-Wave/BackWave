using BackWave.Pro.Agents;

namespace BackWave.Sample.Api;

public sealed record OnboardingState(string Company, int DatabaseSeconds, string? Note);

/// <summary>
/// A customer's onboarding, with no AI in it: starts a <c>provision-workspace</c> child run, waits for it to end,
/// and then welcomes the customer. The child starts its own child, so one onboarding is a tree of three runs.
/// </summary>
[Agent("onboarding")]
public sealed partial class OnboardingAgent
{
    [AgentNode(Start = true)]
    public NodeResult<OnboardingState> Provision(OnboardingState state)
        => StartChild<ProvisionWorkspaceAgent, OnboardingState>(state, state, then: Next.Welcome, ScopeAttributes.Empty.With("plan", "enterprise"));

    [AgentNode]
    public NodeResult<OnboardingState> Welcome(OnboardingState state) => Complete(state with { Note = $"welcomed {state.Company}" });
}

/// <summary>A workspace for one customer: starts a <c>create-tenant-db</c> child run and waits for it to end.</summary>
[Agent("provision-workspace")]
public sealed partial class ProvisionWorkspaceAgent
{
    [AgentNode(Start = true)]
    public NodeResult<OnboardingState> CreateDatabase(OnboardingState state)
        => StartChild<CreateTenantDbAgent, OnboardingState>(state, state, then: Next.Done);

    [AgentNode]
    public NodeResult<OnboardingState> Done(OnboardingState state) => Complete(state with { Note = $"workspace ready for {state.Company}" });
}

/// <summary>
/// A tenant database that takes <see cref="OnboardingState.DatabaseSeconds"/> to create. The run waits on a delay
/// for that time, so its parents read Waiting until it ends.
/// </summary>
[Agent("create-tenant-db")]
public sealed partial class CreateTenantDbAgent
{
    [AgentNode(Start = true)]
    public NodeResult<OnboardingState> Create(OnboardingState state)
        => Delay(TimeSpan.FromSeconds(state.DatabaseSeconds), Next.Ready(state));

    [AgentNode]
    public NodeResult<OnboardingState> Ready(OnboardingState state) => Complete(state with { Note = $"database ready for {state.Company}" });
}
