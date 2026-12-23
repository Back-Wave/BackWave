using BackWave.Agents.Simulation.Agents;
using BackWave.Agents.Simulation.Harness;
using BackWave.Agents.Simulation.Plan;
using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Agents.Simulation;

public sealed class SimulationTests
{
    [Fact]
    public async Task TheGraphRun_TakesEveryRouteOfItsGraph_AcrossTheBattery()
    {
        var routes = new HashSet<string>();
        foreach (var seed in Battery.Seeds.Take(32))
        {
            var scenario = AgentScenario.Generate(seed);
            var graph = scenario.Runs.Index().Single(r => r.Item.Agent == SimAgentKind.Graph).Index;
            var run = (await AgentSimulation.GenerateAsync(scenario)).Runs[graph]!;
            if (run.Status == AgentRunStatus.Completed)
            {
                routes.Add(string.Join(",", run.History.Select(h => h.Node)));
            }
        }

        Assert.Superset(new HashSet<string> { "think", "think,report", "think,act,act-again,report" }, routes);
    }

    [Fact]
    public async Task TheLoopGraphRun_NeverRunsPastItsCap_AndCompletesAfterOneOrEveryPass_AcrossTheBattery()
    {
        var passes = new HashSet<int>();
        foreach (var seed in Battery.Seeds.Take(32))
        {
            var scenario = AgentScenario.Generate(seed);
            var loop = scenario.Runs.Index().Single(r => r.Item.Agent == SimAgentKind.LoopGraph).Index;
            var run = (await AgentSimulation.GenerateAsync(scenario)).Runs[loop]!;
            var thinks = run.History.Count(h => h.Node == "think");
            Assert.InRange(thinks, 0, LoopGraphAgent.Passes);
            if (run.Status == AgentRunStatus.Completed)
            {
                Assert.Equal("report", run.History[^1].Node);
                passes.Add(thinks);
            }
        }

        Assert.Superset(new HashSet<int> { 1, LoopGraphAgent.Passes }, passes);
    }

    [Fact]
    public async Task APlanWithNoFaults_RunsEveryRunToItsEnd()
    {
        var scenario = AgentScenario.Generate(1);
        var signals = new FaultEntry[]
        {
            new SignalFault(TimeSpan.FromSeconds(5), 2, "a", "a"),
            new SignalFault(TimeSpan.FromSeconds(6), 2, "b", "b"),
            new SignalFault(TimeSpan.FromSeconds(7), 3, "a", "a"),
            new SignalFault(TimeSpan.FromSeconds(8), 3, "b", "b"),
        };

        var result = await AgentSimulation.ReplayAsync(new AgentFaultPlan(scenario, signals));

        Assert.Null(result.Violation);
        Assert.All(result.Runs, run => Assert.Equal(AgentRunStatus.Completed, run!.Status));
        Assert.Empty(result.Vetoes);
    }

    /// <summary>
    /// In each seed a node halts again while it resumes, with a release still to run: a pause keeps the release for
    /// the next resume, and a kill drops it. Seeds 78 and 96 pause and kill, and 2462 and 2776 do the same in seeds
    /// whose runs roll over, each without the loop graph run.
    /// </summary>
    [Theory]
    [InlineData(78UL)]
    [InlineData(96UL)]
    [InlineData(2462UL)]
    [InlineData(2776UL)]
    public async Task ANodeThatHaltsAgainWhileItResumes_CompletesNoCallOfAHandlerUntilItIsAlive(ulong seed)
    {
        var result = await AgentSimulation.GenerateAsync(AgentScenario.GenerateWithoutTheLoopGraph(seed), keepTrace: true);

        Assert.True(result.Violation is null, result.ToString());
        var halted = new HashSet<string>();
        var resumedAfterAHalt = false;
        foreach (var words in result.Trace!.Select(line => line.Split(' ')[2..]))
        {
            switch (words)
            {
                case [var node, "Kill" or "Zombie", "at", ..]:
                    halted.Add(node);
                    break;
                case [var node, "resumes"]:
                    resumedAfterAHalt |= halted.Remove(node);
                    break;
                case [.., "call", _, "done"]:
                    Assert.DoesNotContain(words[Array.IndexOf(words, "on") + 1], halted);
                    break;
            }
        }

        Assert.True(resumedAfterAHalt, "no node halted and then resumed");
    }

    [Fact]
    public async Task ACollectorWithNoDeadline_WaitsForTheSignalsItStillNeeds()
    {
        var plan = new AgentFaultPlan(AgentScenario.Generate(1), [new SignalFault(TimeSpan.FromSeconds(5), 3, "a", "a")]);

        var result = await AgentSimulation.ReplayAsync(plan);

        Assert.Null(result.Violation);
        var collector = result.Runs[3]!;
        Assert.Equal(new AgentWait(AgentWaitReason.Signal, null, "answer") { ExecutionId = Assert.Single(collector.Pending).ExecutionId }, collector.Wait);
    }

    [Fact]
    public async Task AKilledNode_ComesBackAsANewProcess_AndItsSlotRunsAgainOnAnother()
    {
        var plan = new AgentFaultPlan(
            AgentScenario.Generate(1),
            [new CrashFault("r0", 1, FaultPoint.AfterCall, CrashKind.Kill, TimeSpan.FromSeconds(20))]);

        var result = await AgentSimulation.ReplayAsync(plan, keepTrace: true);

        Assert.Null(result.Violation);
        Assert.Equal(AgentRunStatus.Completed, result.Runs[0]!.Status);
        Assert.Contains(result.Trace!, line => line.Contains("Kill at crash r0 a1 AfterCall", StringComparison.Ordinal));
        Assert.Contains(result.Trace!, line => line.Contains("r0 attempt 2 on", StringComparison.Ordinal));
        Assert.Contains(result.Trace!, line => line.EndsWith("g2 started", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AZombie_ResumesWhereItStopped_AndItsLateOutcomeIsFencedOut()
    {
        var plan = new AgentFaultPlan(
            AgentScenario.Generate(1),
            [new CrashFault("r0", 1, FaultPoint.AfterStatePut, CrashKind.Zombie, TimeSpan.FromSeconds(90))]);

        var result = await AgentSimulation.ReplayAsync(plan, keepTrace: true);

        Assert.Null(result.Violation);
        var afterResume = result.Trace!.SkipWhile(line => !line.EndsWith(" resumes", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(afterResume);
        Assert.Contains(afterResume, line => line.Contains("Result = StaleLease", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ACancelSweepKilledAfterItsPage_RunsAgain_AndTheRunEndsCancelled()
    {
        var plan = new AgentFaultPlan(
            AgentScenario.Generate(1),
            [
                new ControlFault(TimeSpan.FromSeconds(1), 0, ControlVerb.Cancel, null),
                new CrashFault("sweep:r0-Cancel@1:1/page1", 1, FaultPoint.AfterSweepPage, CrashKind.Kill, TimeSpan.FromSeconds(5)),
            ]);

        var result = await AgentSimulation.ReplayAsync(plan, keepTrace: true);

        Assert.True(result.Violation is null, result.ToString());
        Assert.Equal([new RealizedCrash(SlotKind.SweepFirstPass, FaultPoint.AfterSweepPage, CrashKind.Kill)], result.Crashes);
        Assert.Contains(result.Trace!, line => line.Contains("sweep:r0-Cancel@1:1 attempt 2 on", StringComparison.Ordinal));
        Assert.Contains(result.Trace!, line => line.Contains("sweep:r0-Cancel@1:2 attempt 1 on", StringComparison.Ordinal));
        Assert.Equal(AgentRunStatus.Cancelled, result.Runs[0]!.Status);
    }

    [Fact]
    public async Task AnIllegalFault_IsVetoedAndLeftOutOfTheRealizedPlan()
    {
        var zombieAtWrite = new CrashFault("r0", 1, FaultPoint.BeforeOutcomeWrite, CrashKind.Zombie, TimeSpan.FromSeconds(5));
        var unreached = new CrashFault("r9", 1, FaultPoint.SlotStart, CrashKind.Kill, null);

        var result = await AgentSimulation.ReplayAsync(new AgentFaultPlan(AgentScenario.Generate(1), [zombieAtWrite, unreached]));

        Assert.Null(result.Violation);
        Assert.Equal(
            [$"{zombieAtWrite.Key}: a Zombie is illegal at BeforeOutcomeWrite", $"{unreached.Key}: the run never reached it"],
            result.Vetoes);
        Assert.DoesNotContain(zombieAtWrite, result.Realized.FaultMap);
    }
}
