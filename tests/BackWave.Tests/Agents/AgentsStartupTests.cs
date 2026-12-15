using System.Text.Json;
using BackWave.Core;
using BackWave.Hosting;
using BackWave.Pro.Agents;
using BackWave.Storage;
using BackWave.Storage.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace BackWave.Tests.Agents;

public sealed class AgentsStartupTests
{
    [Fact]
    public async Task HostStart_Fails_WhenTheStoreKeepsNoStateBlobs()
    {
        using var host = BuildHost(new DelegatingJobStore(new InMemoryJobStore()));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());

        Assert.Contains(nameof(IStateBlobStore), error.Message);
        Assert.Contains(nameof(DelegatingJobStore), error.Message);
    }

    [Fact]
    public async Task HostStart_Fails_WhenTheStoreIndexesNoRuns()
    {
        using var host = BuildHost(new BlobsOnlyStore(new InMemoryJobStore()));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());

        Assert.Contains(nameof(IRunIndexStore), error.Message);
        Assert.DoesNotContain(nameof(IStateBlobStore), error.Message);
    }

    [Fact]
    public void ADeploymentIdThatCannotIndexARun_IsRejected()
    {
        var error = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().UseAgents(a =>
        {
            a.DeploymentId = "blue green";
            a.Add<BigAgent>(o => o.Json(AgentTestJson.Default));
        }));

        Assert.Contains("blue green", error.Message);
    }

    [Theory]
    [InlineData(366)]
    [InlineData(-1)]
    public void ASignalRetentionOverAYear_IsRejected_SoNoPostOverflowsItsExpiry(int days)
    {
        var retention = days < 0 ? TimeSpan.MaxValue : TimeSpan.FromDays(days);

        var error = Assert.Throws<ArgumentOutOfRangeException>(() => new ServiceCollection().UseAgents(a =>
        {
            a.SignalRetention = retention;
            a.Add<BigAgent>(o => o.Json(AgentTestJson.Default));
        }));

        Assert.Equal(nameof(AgentsBuilder.SignalRetention), error.ParamName);
    }

    [Fact]
    public void ASignalRetentionOfAYear_IsAccepted()
        => new ServiceCollection().UseAgents(a =>
        {
            a.SignalRetention = TimeSpan.FromDays(365);
            a.Add<BigAgent>(o => o.Json(AgentTestJson.Default));
        });

    [Theory]
    [InlineData(0)]
    [InlineData(36_526)]
    public void AGovernanceAuditRetentionOfNothingOrOverACentury_IsRejected(int days)
    {
        var error = Assert.Throws<ArgumentOutOfRangeException>(() => new ServiceCollection().UseAgents(a =>
        {
            a.GovernanceAuditRetention = TimeSpan.FromDays(days);
            a.Add<BigAgent>(o => o.Json(AgentTestJson.Default));
        }));

        Assert.Equal(nameof(AgentsBuilder.GovernanceAuditRetention), error.ParamName);
    }

    [Fact]
    public void AGovernanceAuditRetentionOfNull_KeepsEveryRecordForever_AndIsAccepted()
        => new ServiceCollection().UseAgents(a =>
        {
            a.GovernanceAuditRetention = null;
            a.Add<BigAgent>(o => o.Json(AgentTestJson.Default));
        });

    [Fact]
    public async Task HostStart_Fails_WhenTheStoreCannotGateAJoinOnItsForkAndEveryBranch()
    {
        using var host = BuildHost(new InMemoryJobStore(new StoreBounds { MaxParentsPerJob = NodeResult<object>.FanOut.MaxBranches }));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());

        Assert.Contains(nameof(StoreBounds.MaxParentsPerJob), error.Message);
    }

    [Fact]
    public async Task HostStart_Fails_WhenTheDeploymentIsLongerThanTheStoresGovernanceTextBound()
    {
        using var host = BuildHost(new InMemoryJobStore(new StoreBounds { MaxGovernanceTextLength = "default".Length - 1 }));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());

        Assert.Contains(nameof(StoreBounds.MaxGovernanceTextLength), error.Message);
        Assert.Contains("'default'", error.Message);
    }

    [Fact]
    public async Task HostStart_Fails_WhenAnAgentNameIsLongerThanTheStoresGovernanceTextBound()
    {
        using var host = BuildHost(new InMemoryJobStore(new StoreBounds { MaxGovernanceTextLength = "big".Length - 1 }), deployment: "d");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());

        Assert.Contains(nameof(StoreBounds.MaxGovernanceTextLength), error.Message);
        Assert.Contains("'big'", error.Message);
    }

    [Fact]
    public async Task HostStart_Fails_WhenAnAuditExporterIdIsLongerThanTheStoresGovernanceTextBound()
    {
        using var host = new HostBuilder()
            .ConfigureServices(services => services
                .AddSingleton<IJobStore>(new InMemoryJobStore(new StoreBounds { MaxGovernanceTextLength = "default".Length }))
                .UseAgents(a =>
                {
                    a.Add<BigAgent>(o => o.Json(AgentTestJson.Default));
                    a.AddAuditExporter<NoSink>("siem-archive");
                }))
            .Build();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());

        Assert.Contains(nameof(StoreBounds.MaxGovernanceTextLength), error.Message);
        Assert.Contains("'siem-archive'", error.Message);
    }

    [Fact]
    public async Task HostStart_Succeeds_WhenTheStoreKeepsStateBlobsAndIndexesRuns()
    {
        using var host = BuildHost(new InMemoryJobStore());

        await host.StartAsync();
        await host.StopAsync();
    }

    [Fact]
    public async Task AHostThatRunsOnlyAgents_NeedsNoJobsOfItsOwn()
    {
        using var host = new HostBuilder()
            .ConfigureServices(services => services
                .AddBackWave(backwave => backwave
                    .UseStore(new InMemoryJobStore())
                    .AddWorkerGroup(new WorkerGroupOptions
                    {
                        Name = "agents",
                        Policy = new DispatchPolicy.Strict(["default"]),
                        PollInterval = TimeSpan.FromMilliseconds(25),
                    }))
                .UseAgents(a => a.Add<BigAgent>(o => o.Json(AgentTestJson.Default))))
            .Build();
        await host.StartAsync();
        var agents = host.Services.GetRequiredService<IAgentClient>();

        var runId = await agents.StartAsync<BigAgent, BigState>(new BigState("hi"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var run = await agents.WaitAsync(runId, TimeSpan.FromMilliseconds(25), timeout.Token);
        await host.StopAsync();

        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal("hi!", run.State.Deserialize(AgentTestJson.Default.BigState)!.Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AHost_ResolvesTheAgentOperator_WhoseGatesDenyUntilUseAgentsSetsThem(bool allow)
    {
        using var host = new HostBuilder()
            .ConfigureServices(services => services
                .AddBackWave(backwave => backwave.UseStore(new InMemoryJobStore()))
                .UseAgents(a =>
                {
                    if (allow)
                    {
                        AgentTestHost.AllowEverything(a.Controls);
                    }
                    a.Add<BigAgent>(o => o.Json(AgentTestJson.Default));
                }))
            .Build();
        var agentOperator = host.Services.GetRequiredService<AgentOperator>();
        var request = new AgentControlRequest
        {
            Verb = ControlVerb.Disable, Scope = AgentControlScope.Definition("big"), Actor = "alice", Reason = "incident",
        };

        if (allow)
        {
            Assert.Equal(ControlVerb.Disable, (await agentOperator.ApplyControlAsync(request)).Verb);
            Assert.Same(agentOperator, host.Services.GetRequiredService<AgentOperator>());
        }
        else
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => agentOperator.ApplyControlAsync(request).AsTask());
        }
    }

    [Fact]
    public void UseAgents_Twice_Throws()
    {
        var services = new ServiceCollection();
        services.UseAgents(a => a.Add<BigAgent>(o => o.Json(AgentTestJson.Default)));

        Assert.Throws<InvalidOperationException>(() => services.UseAgents(a => a.Add<RouteAgent>(o => o.Json(AgentTestJson.Default))));
    }

    [Fact]
    public void AnAgentWithoutASerializer_OrWithOneThatDoesNotListItsState_IsRejected()
    {
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().UseAgents(a => a.Add<BigAgent>(_ => { })));
        var error = Assert.Throws<InvalidOperationException>(
            () => new ServiceCollection().UseAgents(a => a.Add<BigAgent>(o => o.Json(AgentJson.Default))));
        Assert.Contains(nameof(BigState), error.Message);
    }

    private sealed class NoSink : IGovernanceAuditExporter
    {
        public ValueTask ExportAsync(IReadOnlyList<GovernanceRecordRow> records, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    private sealed class BlobsOnlyStore(InMemoryJobStore memory) : DelegatingJobStore(memory), IStateBlobStore
    {
        public ValueTask<StateBlobPutResult> PutStateBlobAsync(
            Guid workflowId, ReadOnlyMemory<byte> address, ReadOnlyMemory<byte> content,
            System.Data.Common.DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => memory.PutStateBlobAsync(workflowId, address, content, transaction, cancellationToken);

        public ValueTask<ReadOnlyMemory<byte>?> GetStateBlobAsync(
            Guid workflowId, ReadOnlyMemory<byte> address, CancellationToken cancellationToken = default)
            => memory.GetStateBlobAsync(workflowId, address, cancellationToken);
    }

    private static IHost BuildHost(IJobStore store, string deployment = "default") => new HostBuilder()
        .ConfigureServices(services => services
            .AddSingleton(store)
            .UseAgents(a =>
            {
                a.DeploymentId = deployment;
                a.Add<BigAgent>(o => o.Json(AgentTestJson.Default));
            }))
        .Build();
}
