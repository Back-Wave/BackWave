using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using BackWave.Core;
using BackWave.Dashboard;
using BackWave.Hosting;
using BackWave.Postgres;
using BackWave.Pro.Agents;
using BackWave.Storage;
using BackWave.Storage.InMemory;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit.Abstractions;

namespace BackWave.Pro.Dashboard.Tests;

public sealed class AgentRunPagePerfTests(ITestOutputHelper output)
{
    private const int Steps = 1_000;
    private const int Warmup = 5;
    private const int Samples = 50;
    private const int CountedTicks = 5;
    private const string HoldReason = "perf hold";
    private static readonly TimeSpan PageP95Ceiling = TimeSpan.FromMilliseconds(500);
    private const double MaxRatioToBaseline = 2.0;
    private static readonly ActivitySource Ticks = new("BackWave.Pro.Dashboard.Tests.PerfTick");

    private sealed record Scenario(string Name, string Query, string Expected, Func<WebApplication, Task<Guid>> StartAsync);

    private static readonly Scenario Completed = new("completed run, Execution tab", "", "", async app =>
    {
        var agents = app.Services.GetRequiredService<IAgentClient>();
        var runId = await agents.StartAsync<PerfLoopAgent, LoopState>(new LoopState(0, Steps));
        using (var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(15)))
        {
            await agents.WaitAsync(runId, TimeSpan.FromMilliseconds(100), timeout.Token);
        }
        var run = (await agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Completed, Steps, 1), (run.Status, run.Totals.NodeExecutions, run.Segments.Count));
        return runId;
    });

    private static readonly Scenario Quarantined = new("quarantined run, Controls tab", "?tab=controls", HoldReason, async app =>
    {
        var agents = app.Services.GetRequiredService<IAgentClient>();
        var runId = await agents.StartAsync<PerfHeldAgent, LoopState>(new LoopState(0, Steps));
        await UntilAsync(agents, runId, AgentWaitReason.Signal);
        await app.Services.GetRequiredService<AgentOperator>().ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Quarantine, Scope = AgentControlScope.Run(runId), Actor = "perf", Reason = HoldReason,
        });
        var run = await UntilAsync(agents, runId, AgentWaitReason.Quarantined);
        Assert.Equal((AgentRunStatus.Waiting, Steps, 1), (run.Status, run.Totals.NodeExecutions, run.Segments.Count));
        return runId;
    });

    [PerfFact]
    public Task RunPage_OnA1000StepSegment_LoadsWithinTwiceGetRunAsync_AndUnder500Ms() => OnStoreAsync(Completed);

    [PerfFact]
    public Task RunPage_OnTheControlsTabOfAQuarantined1000StepRun_LoadsWithinTwiceGetRunAsync_AndUnder500Ms() => OnStoreAsync(Quarantined);

    [PerfFact]
    public async Task RunsList_WithFiftyBudgetHeldRows_IssuesAsManyStoreCommandsAsWithOne()
    {
        const int heldRows = 50;
        const string list = "/backwave/agents/runs?tab=attention";
        var postgres = Environment.GetEnvironmentVariable(PerfFactAttribute.PostgresVariable);
        if (string.IsNullOrEmpty(postgres))
        {
            output.WriteLine($"This test counts Npgsql commands, so it needs {PerfFactAttribute.PostgresVariable}.");
            return;
        }
        var fresh = FreshPostgres(postgres)!.Value;
        try
        {
            await using var host = await PageHost.StartAsync(new PageHostOptions { Store = fresh.Store, PreserveExecutionContext = true });
            Task Render() => host.TextAsync(list);

            await HoldOnARunBudgetAsync(host);
            await ListsHeldRowsAsync(host, list, 1);
            var one = await CountReadsAsync(Render);
            for (var started = 1; started < heldRows; started += 10)
            {
                await Task.WhenAll(Enumerable.Range(0, Math.Min(10, heldRows - started)).Select(_ => HoldOnARunBudgetAsync(host)));
            }
            await ListsHeldRowsAsync(host, list, heldRows);

            output.WriteLine($"runs list perf: {heldRows} budget-held rows on {list} store=Postgres (schema {fresh.Schema})");
            output.WriteLine($"build={BuildConfiguration} os={RuntimeInformation.OSDescription} cores={Environment.ProcessorCount} load={LoadAverage()}");
            output.WriteLine($"GET runs list: {Stats.Of(await TimeAsync(Render))}");
            var fifty = await CountReadsAsync(Render);
            output.WriteLine($"store commands per render: 1 held row {one}; {heldRows} held rows {fifty}");
            output.WriteLine($"load after: {LoadAverage()}");
            Assert.Equal((one.Min, one.Max), (fifty.Min, fifty.Max));
        }
        finally
        {
            await DropAsync(fresh);
        }
    }

    private static async Task HoldOnARunBudgetAsync(PageHost host)
    {
        var run = await host.StartAsync<PageRefundAgent>(ScopeAttributes.From([new("tenant", "acme")]));
        var hash = (await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Approval)).Wait!.Approval!.ActionHash;
        await host.Operator.SetBudgetAsync(new AgentBudgetRequest
        {
            Scope = AgentBudgetScope.Run(run), Unit = PageRefundAgent.Unit, Mode = BudgetMode.Hard, Limit = 10_000, Actor = "dana",
        });
        await host.Agents.ApproveAsync(run, hash, "bob");
        await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.BudgetExhausted);
    }

    private static async Task ListsHeldRowsAsync(PageHost host, string list, int rows)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        string html;
        while (Regex.Count(html = await host.TextAsync(list), ">Budget exhausted</span>") != rows)
        {
            await Task.Delay(200, timeout.Token);
        }
        // The summary write that records the wait also records the budget that holds it, so each held row
        // draws that budget's meter.
        Assert.Equal(rows, Regex.Count(html, "<span class=\"ag-mini-meter\" title=\"Budget exhausted: the run's usd-cents budget has 10,000 left; page.refund needs up to 48,000\">"));
    }

    private async Task OnStoreAsync(Scenario scenario)
    {
        var postgres = Environment.GetEnvironmentVariable(PerfFactAttribute.PostgresVariable);
        var store = string.IsNullOrEmpty(postgres) ? null : FreshPostgres(postgres);
        try
        {
            await MeasureAsync(store, scenario);
        }
        finally
        {
            if (store is not null)
            {
                await DropAsync(store.Value);
            }
        }
    }

    private async Task MeasureAsync((PostgresJobStore Store, string ConnectionString, string Schema)? postgres, Scenario scenario)
    {
        IJobStore store = postgres is { } fresh ? fresh.Store : new InMemoryJobStore();
        var storeName = postgres is { } pg ? $"Postgres (schema {pg.Schema})" : "InMemory";
        await using var app = await StartAsync(store);
        var agents = app.Services.GetRequiredService<IAgentClient>();
        var http = app.GetTestClient();

        var built = Stopwatch.StartNew();
        var runId = await scenario.StartAsync(app);
        built.Stop();

        var page = $"/backwave/agents/runs/{runId}{scenario.Query}";
        var id = runId.ToString();
        using (var probe = await http.GetAsync(page))
        {
            if (probe.StatusCode != HttpStatusCode.OK)
            {
                var baselineOnly = await TimeAsync(async () => await agents.GetRunAsync(runId));
                Report(scenario, storeName, runId, built.Elapsed, baselineOnly, pageTimes: null, pageErrors: 0, pageBytes: 0);
                var refusal = $"GET {page} answered {(int)probe.StatusCode} {probe.StatusCode}, not 200: this build has no agent run page "
                    + "(or its options deny the caller), so the page was not measured.";
                output.WriteLine(refusal);
                Assert.True(postgres is null, refusal);
                return;
            }
        }

        for (var i = 0; i < Warmup; i++)
        {
            await agents.GetRunAsync(runId);
            using var warm = await http.GetAsync(page);
        }

        var baseline = new List<TimeSpan>(Samples);
        var pageTimes = new List<TimeSpan>(Samples);
        var pageErrors = 0;
        long pageBytes = 0;
        for (var i = 0; i < Samples; i++)
        {
            var clock = Stopwatch.StartNew();
            var read = await agents.GetRunAsync(runId);
            baseline.Add(clock.Elapsed);
            Assert.Equal(Steps, read!.Totals.NodeExecutions);

            clock.Restart();
            using var response = await http.GetAsync(page);
            var html = await response.Content.ReadAsStringAsync();
            pageTimes.Add(clock.Elapsed);
            pageBytes = html.Length;
            if (response.StatusCode != HttpStatusCode.OK
                || !html.Contains(id, StringComparison.OrdinalIgnoreCase)
                || !html.Contains(scenario.Expected, StringComparison.Ordinal))
            {
                pageErrors++;
            }
        }

        var (baseP95, pageP95) = Report(scenario, storeName, runId, built.Elapsed, baseline, pageTimes, pageErrors, pageBytes);
        if (postgres is null)
        {
            output.WriteLine("In-Memory: numbers printed, bounds not asserted.");
            return;
        }
        var baselineReads = await CountReadsAsync(async () => await agents.GetRunAsync(runId));
        var pageReads = await CountReadsAsync(async () =>
        {
            using var response = await http.GetAsync(page);
            await response.Content.ReadAsStringAsync();
        });
        output.WriteLine($"store reads per tick ({CountedTicks} ticks each, after the timed samples): GetRunAsync {baselineReads}; GET run page {pageReads}");
        Assert.Equal(0, pageErrors);
        Assert.True(pageP95 <= PageP95Ceiling, $"Run page p95 {Ms(pageP95)} is over {Ms(PageP95Ceiling)}.");
        Assert.True(
            pageP95.TotalMilliseconds <= MaxRatioToBaseline * baseP95.TotalMilliseconds,
            $"Run page p95 {Ms(pageP95)} is over {MaxRatioToBaseline}x the GetRunAsync p95 {Ms(baseP95)}.");
    }

    private static async Task<AgentRun> UntilAsync(IAgentClient agents, Guid runId, AgentWaitReason reason)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        while (true)
        {
            if (await agents.GetRunAsync(runId, timeout.Token) is { Wait.Reason: var waits } run && waits == reason)
            {
                return run;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(100), timeout.Token);
        }
    }

    private static async Task<ReadCount> CountReadsAsync(Func<Task> tick)
    {
        var commands = new ConcurrentDictionary<string, List<TimeSpan>>();
        // Read the tick source before the listener exists: a first read inside ShouldListenTo creates the source too late
        // for this listener to hear it.
        var ticks = Ticks;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql" || source == ticks,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                var root = activity;
                while (root.Parent is { } parent)
                {
                    root = parent;
                }
                if (activity.Source.Name == "Npgsql" && root.Source == ticks)
                {
                    var times = commands.GetOrAdd(root.Id!, _ => []);
                    lock (times)
                    {
                        times.Add(activity.Duration);
                    }
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        var perTick = new List<(int Reads, TimeSpan Tick, TimeSpan InStore)>(CountedTicks);
        for (var i = 0; i < CountedTicks; i++)
        {
            string rootId;
            var clock = Stopwatch.StartNew();
            using (var root = ticks.StartActivity("tick")!)
            {
                rootId = root.Id!;
                await tick();
            }
            var times = commands.GetValueOrDefault(rootId) ?? [];
            perTick.Add((times.Count, clock.Elapsed, times.Aggregate(TimeSpan.Zero, (sum, t) => sum + t)));
        }
        return new ReadCount(
            perTick.Min(t => t.Reads), perTick.Max(t => t.Reads), Stats.Of([.. perTick.Select(t => t.Tick)]).P50,
            Stats.Of([.. perTick.Select(t => t.InStore)]).P50);
    }

    private readonly record struct ReadCount(int Min, int Max, TimeSpan TickP50, TimeSpan InStoreP50)
    {
        public override string ToString()
            => $"{(Min == Max ? $"{Min}" : $"{Min} to {Max}")} commands, tick p50 {Ms(TickP50)} with p50 {Ms(InStoreP50)} in the store";
    }

    private (TimeSpan BaselineP95, TimeSpan PageP95) Report(
        Scenario scenario, string store, Guid runId, TimeSpan built, IReadOnlyList<TimeSpan> baseline, IReadOnlyList<TimeSpan>? pageTimes, int pageErrors, long pageBytes)
    {
        var b = Stats.Of(baseline);
        output.WriteLine($"agent run page perf: scenario={scenario.Name} store={store} run={runId} steps={Steps} segments=1 samples={baseline.Count} warmup={Warmup} {(pageTimes is null ? "baseline only" : "interleaved")}");
        output.WriteLine($"build={BuildConfiguration} os={RuntimeInformation.OSDescription} cores={Environment.ProcessorCount} load={LoadAverage()}");
        output.WriteLine($"run of {Steps} node executions completed in {built.TotalSeconds:F1} s");
        output.WriteLine($"GetRunAsync (baseline): {b}");
        if (pageTimes is null)
        {
            output.WriteLine("GET run page: not measured");
            return (b.P95, TimeSpan.Zero);
        }
        var p = Stats.Of(pageTimes);
        output.WriteLine($"GET run page:           {p}  errors={pageErrors}/{pageTimes.Count} html={pageBytes} chars");
        output.WriteLine(
            $"ratio page/baseline: p50 {p.P50.TotalMilliseconds / b.P50.TotalMilliseconds:F2}x  p95 {p.P95.TotalMilliseconds / b.P95.TotalMilliseconds:F2}x"
            + $"  (bounds: p95 <= {MaxRatioToBaseline}x and <= {Ms(PageP95Ceiling)})");
        output.WriteLine($"load after: {LoadAverage()}");
        return (b.P95, p.P95);
    }

    private static async Task<List<TimeSpan>> TimeAsync(Func<Task> read)
    {
        for (var i = 0; i < Warmup; i++)
        {
            await read();
        }
        var times = new List<TimeSpan>(Samples);
        for (var i = 0; i < Samples; i++)
        {
            var clock = Stopwatch.StartNew();
            await read();
            times.Add(clock.Elapsed);
        }
        return times;
    }

    private static async Task<WebApplication> StartAsync(IJobStore store)
    {
        var builder = WebApplication.CreateBuilder();
        // A request runs in the caller's execution context, so the spans a counted tick's store reads emit have its root.
        builder.WebHost.UseTestServer(server => server.PreserveExecutionContext = true);
        builder.Services.AddAntiforgery();
        builder.Services.AddBackWave(backwave => backwave
            .UseStore(store)
            .AddWorkerGroup(new WorkerGroupOptions
            {
                Name = "agents",
                Policy = new DispatchPolicy.Strict([PerfLoopAgent.Queue]),
                PollInterval = TimeSpan.FromMilliseconds(20),
            }));
        builder.Services.AddBackWavePro(license: null);
        builder.Services.UseAgents(agents =>
        {
            agents.Queue = PerfLoopAgent.Queue;
            var gates = agents.Controls;
            gates.AuthorizeCancel = gates.AuthorizeQuarantine = gates.AuthorizeDisable = gates.AuthorizeDrain =
                gates.AuthorizeRevoke = gates.AuthorizeRelease = gates.AuthorizeBudget = gates.AuthorizeRerun = gates.AuthorizeView =
                    gates.AuthorizeViewRuns = gates.AuthorizeViewRunState = (_, _) => ValueTask.FromResult(true);
            gates.AuthorizeViewGovernance =
                (_, _) => ValueTask.FromResult<GovernanceAccess?>(GovernanceAccess.Everything with { ViewSensitiveData = true });
            agents.Add<PerfLoopAgent>(o => o
                .Json(PerfJson.Default)
                .Limits(l => { l.NodesPerSegment = 2 * Steps; l.MaxNodeExecutions = 2 * Steps; }));
            agents.Add<PerfHeldAgent>(o => o
                .Json(PerfJson.Default)
                .Limits(l => { l.NodesPerSegment = 2 * Steps; l.MaxNodeExecutions = 2 * Steps; }));
        });
        builder.Services.AddBackWaveProDashboard(agents =>
        {
            agents.AuthorizeViewAgents = _ => ValueTask.FromResult<AgentViewAccess?>(AgentViewAccess.Everything);
            agents.AuthorizeViewAgentGovernance =
                _ => ValueTask.FromResult<GovernanceAccess?>(GovernanceAccess.Everything with { ViewSensitiveData = true });
            agents.AuthorizeAgentAction = (_, _) => ValueTask.FromResult(true);
            agents.AuthorizeApprove = (_, _) => ValueTask.FromResult(true);
        });

        var app = builder.Build();
        app.UseBackWaveDashboard("/backwave", new BackWaveDashboardOptions
        {
            AuthorizeView = _ => ValueTask.FromResult(true),
            AuthorizeViewSensitiveData = _ => ValueTask.FromResult(true),
        });
        await app.StartAsync();
        return app;
    }

    private static (PostgresJobStore Store, string ConnectionString, string Schema)? FreshPostgres(string connectionString)
    {
        var schema = $"bwperf_{Guid.NewGuid():N}"[..19];
        var store = new PostgresJobStore(new PostgresStoreOptions
        {
            ConnectionString = connectionString,
            SchemaName = schema,
            AutoMigrate = true,
        });
        return (store, connectionString, schema);
    }

    private static async Task DropAsync((PostgresJobStore Store, string ConnectionString, string Schema) postgres)
    {
        await postgres.Store.DisposeAsync();
        await using var dataSource = NpgsqlDataSource.Create(postgres.ConnectionString);
        await using var drop = dataSource.CreateCommand($"DROP SCHEMA IF EXISTS {postgres.Schema} CASCADE");
        await drop.ExecuteNonQueryAsync();
    }

    private static string LoadAverage()
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                return File.ReadAllText("/proc/loadavg").Trim();
            }
            using var sysctl = Process.Start(new ProcessStartInfo("sysctl", "-n vm.loadavg") { RedirectStandardOutput = true })!;
            var load = sysctl.StandardOutput.ReadToEnd().Trim();
            sysctl.WaitForExit();
            return load;
        }
        catch (Exception e)
        {
            return $"unknown ({e.Message})";
        }
    }

    private static string Ms(TimeSpan time) => $"{time.TotalMilliseconds:F1} ms";

#if DEBUG
    private const string BuildConfiguration = "Debug (numbers are not representative: run with -c Release)";
#else
    private const string BuildConfiguration = "Release";
#endif

    private readonly record struct Stats(TimeSpan Min, TimeSpan P50, TimeSpan P95, TimeSpan Max)
    {
        public static Stats Of(IReadOnlyList<TimeSpan> times)
        {
            var sorted = times.Order().ToArray();
            return new(sorted[0], NearestRankPercentile(sorted, 0.50), NearestRankPercentile(sorted, 0.95), sorted[^1]);
        }

        private static TimeSpan NearestRankPercentile(TimeSpan[] sorted, double percentile)
            => sorted[Math.Max(0, (int)Math.Ceiling(percentile * sorted.Length) - 1)];

        public override string ToString() => $"min {Ms(Min)}  p50 {Ms(P50)}  p95 {Ms(P95)}  max {Ms(Max)}";
    }
}

public sealed class PerfFactAttribute : FactAttribute
{
    public const string PostgresVariable = "BACKWAVE_PERF_POSTGRES";
    public const string InMemoryVariable = "BACKWAVE_PERF_INMEMORY";

    public PerfFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(PostgresVariable))
            && Environment.GetEnvironmentVariable(InMemoryVariable) != "1")
        {
            Skip = $"A perf test: set {PostgresVariable} to a Postgres connection string, or {InMemoryVariable}=1.";
        }
    }
}

public sealed record LoopState(int Step, int Steps);

[Agent("perf-loop")]
public sealed partial class PerfLoopAgent
{
    public const string Queue = "perf";

    [AgentNode(Start = true)]
    public NodeResult<LoopState> Step(LoopState state)
        => state.Step + 1 >= state.Steps ? Complete(state with { Step = state.Step + 1 }) : Next.Step(state with { Step = state.Step + 1 });
}

[AgentSignal("perf-go")]
public sealed partial record PerfGo(string By);

[Agent("perf-held")]
public sealed partial class PerfHeldAgent
{
    [AgentNode(Start = true)]
    public NodeResult<LoopState> Step(LoopState state)
        => state.Step + 1 >= state.Steps
            ? Suspend.For<PerfGo>(state with { Step = state.Step + 1 }, TimeSpan.FromDays(1))
            : Next.Step(state with { Step = state.Step + 1 });
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(LoopState))]
[JsonSerializable(typeof(PerfGo))]
internal sealed partial class PerfJson : JsonSerializerContext;
