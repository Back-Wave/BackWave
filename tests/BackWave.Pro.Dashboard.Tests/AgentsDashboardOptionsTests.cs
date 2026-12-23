using System.Text.Json;
using BackWave.Pro.Agents;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace BackWave.Pro.Dashboard.Tests;

/// <summary>
/// The Agents dashboard options deny by default: with nothing configured, no caller sees an agent run,
/// the agent audit, or any control, and no caller approves an action. A host opens each one through
/// <c>AddBackWaveProDashboard(o => ...)</c>.
/// </summary>
public sealed class AgentsDashboardOptionsTests
{
    private static readonly AgentPendingApproval Approval =
        new(Guid.NewGuid(), "refund", "hash", JsonDocument.Parse("{}").RootElement);

    [Fact]
    public async Task EveryDefault_Denies()
    {
        var options = new BackWaveAgentsDashboardOptions();
        var http = new DefaultHttpContext();

        Assert.Null(await options.AuthorizeViewAgents(http));
        Assert.Null(await options.AuthorizeViewAgentGovernance(http));
        foreach (var action in Enum.GetValues<AgentAction>())
        {
            Assert.False(await options.AuthorizeAgentAction(http, action), $"{action} should be denied by default.");
        }
        Assert.False(await options.AuthorizeApprove(http, Approval));
    }

    [Fact]
    public void AgentAction_NamesEveryDashboardControl()
    {
        Assert.Equal(
            ["Cancel", "Quarantine", "Disable", "Drain", "Revoke", "Lift", "Release", "Rerun", "SetBudget"],
            Enum.GetNames<AgentAction>());
    }

    [Fact]
    public async Task AddBackWaveProDashboard_WithoutConfiguration_RegistersTheDefaultDenyOptions()
    {
        await using var provider = new ServiceCollection().AddBackWaveProDashboard().BuildServiceProvider();

        var options = provider.GetRequiredService<BackWaveAgentsDashboardOptions>();
        Assert.Same(options, provider.GetRequiredService<BackWaveAgentsDashboardOptions>());
        Assert.Null(await options.AuthorizeViewAgents(new DefaultHttpContext()));
        Assert.False(await options.AuthorizeAgentAction(new DefaultHttpContext(), AgentAction.Cancel));
    }

    [Fact]
    public async Task AddBackWaveProDashboard_WithConfiguration_RegistersTheConfiguredCallbacks()
    {
        var tenant = AgentViewAccess.Only(ScopeAttributes.Empty.With("tenant", "acme"));
        await using var provider = new ServiceCollection()
            .AddBackWaveProDashboard(o =>
            {
                o.AuthorizeViewAgents = _ => ValueTask.FromResult<AgentViewAccess?>(tenant);
                o.AuthorizeViewAgentGovernance = _ => ValueTask.FromResult<GovernanceAccess?>(GovernanceAccess.Everything);
                o.AuthorizeAgentAction = (_, action) => ValueTask.FromResult(action == AgentAction.Drain);
                o.AuthorizeApprove = (_, approval) => ValueTask.FromResult(approval.Effect == "refund");
            })
            .BuildServiceProvider();

        var options = provider.GetRequiredService<BackWaveAgentsDashboardOptions>();
        var http = new DefaultHttpContext();
        Assert.Same(tenant, await options.AuthorizeViewAgents(http));
        Assert.Same(GovernanceAccess.Everything, await options.AuthorizeViewAgentGovernance(http));
        Assert.True(await options.AuthorizeAgentAction(http, AgentAction.Drain));
        Assert.False(await options.AuthorizeAgentAction(http, AgentAction.Cancel));
        Assert.True(await options.AuthorizeApprove(http, Approval));
    }

    [Fact]
    public void AgentViewAccess_Only_WithEmptyAttributes_Throws()
    {
        Assert.Throws<ArgumentException>(() => AgentViewAccess.Only(ScopeAttributes.Empty));
    }

    [Fact]
    public void AgentViewAccess_Filter_IsEmptyForEverything_AndTheAttributesForOnly()
    {
        var attributes = ScopeAttributes.Empty.With("tenant", "acme");

        Assert.Empty(AgentViewAccess.Everything.Filter);
        Assert.Same(attributes, AgentViewAccess.Only(attributes).Filter);
    }
}
