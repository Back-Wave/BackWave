using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BackWave.Pro;
using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Tests.Agents;

/// <summary>
/// The slot outputs of an <c>[Agent]</c> class keep their bytes: each run below, with fixed identities on the harness
/// clock, commits outputs whose hash is the one this test pinned when it was written.
/// </summary>
public sealed class AgentSlotOutputBytesTests
{
    public static TheoryData<string, string, string> Scenarios => new()
    {
        { "research", "completed,continued,rolledOver", "B7122F5C83DCB55ABC66EABE225CC46C8BDFDB0058A24ABEC4C9531472217E65" },
        { "survey", "completed,continued,fannedOut,forked", "B875A5FE5A6E735CAFF9A490D18DCD80DF5997B8F2EC3E07FE889E9B168E510C" },
        { "ticker", "completed,delayed,paused,released", "F7659B87CFABF512A731B55EA8CF976EB84C23974F577E4EBD3D5B9129FFF587" },
        { "collector", "completed,held,suspended", "DD9C5237B8050A1F6C7BF20DBC32364690632AAC9BB64F2CF4C6B0F19168ED41" },
        { "refund", "awaitingApproval,completed,governed,proposed", "EA4C4D6EAB8C7B2CCC7C4A8F9E3F9FE89DDC69B06F77DE2B828D3F1EF33550A4" },
    };

    [Theory]
    [MemberData(nameof(Scenarios))]
    public async Task AnAgentClassCommitsTheOutputBytesItAlwaysHas(string scenario, string kinds, string hash)
    {
        var host = new AgentTestHost(
            entropy: new FixedEntropy(),
            maxAttempts: 1,
            gates: AgentTestHost.AllowEverything,
            governance: scenario == "refund"
                ? g => g.Effect<IssueRefund, RefundReceipt, RefundHandler>()
                    .Policy<IssueRefund>("refund-approval", r => r.Approver is null ? PolicyDecision.RequireApproval("every refund needs an approval") : PolicyDecision.Allow)
                : null,
            agentOptions: (type, options) =>
            {
                if (scenario == "research" && type == typeof(ResearchAgent))
                {
                    options.Limits(l => l.NodesPerSegment = 2);
                }
            });
        var runId = await RunAsync(host, scenario);

        var outputs = await OutputsAsync(host, runId);

        var text = string.Join("\n", outputs.Select(o => $"{o.JobId} {Encoding.UTF8.GetString(o.Bytes)}"));
        Assert.Equal(kinds, string.Join(",", outputs.Select(o => Kind(o.Bytes)).Distinct().Order(StringComparer.Ordinal)));
        var actual = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        Assert.True(actual == hash, $"The outputs of '{scenario}' hash to {actual}:\n{text}");
    }

    [Fact]
    public void AnEndedOutputCommittedBefore_ReadsWithItsNodeExecutions_AndWritesThemBack()
    {
        var committed = """{"kind":"ended","end":1,"reasons":["drained"],"nodes":4,"segmentStart":0}"""u8.ToArray();

        var ended = Assert.IsType<SlotOutput.Ended>(JsonSerializer.Deserialize(committed, AgentJson.Default.SlotOutput));
        var again = Assert.IsType<SlotOutput.Ended>(
            JsonSerializer.Deserialize(JsonSerializer.SerializeToUtf8Bytes<SlotOutput>(ended, AgentJson.Default.SlotOutput), AgentJson.Default.SlotOutput));

        Assert.Equal((RunEnd.Drained, "drained", 4, null), (ended.End, Assert.Single(ended.Reasons), ended.Nodes, ended.Node));
        Assert.Equal((RunEnd.Drained, "drained", 4, null), (again.End, Assert.Single(again.Reasons), again.Nodes, again.Node));
        Assert.False(WrittenBack(committed).TryGetProperty("node", out _));
    }

    [Fact]
    public void AnEndedOutputOfASlotThatRanItsNode_KeepsTheNodeItRan()
    {
        var committed = """{"kind":"ended","end":0,"reasons":["The run was cancelled."],"nodes":1,"segmentStart":0,"node":"Tick"}"""u8.ToArray();

        Assert.Equal("Tick", WrittenBack(committed).GetProperty("node").GetString());
    }

    [Fact]
    public void ADelayedOutputCommittedBefore_ReadsWithNoDuration_AndWritesNoneBack()
    {
        var committed = """{"kind":"delayed","node":"Tick","until":"2026-01-01T00:00:01+00:00","then":{"node":"Tick","state":"BC85EC919161F6E0829094DA8B63CE674DA307190DDD23FD2F499FC63DC2A32D"},"nodes":1,"segmentStart":0}"""u8.ToArray();

        var delayed = Assert.IsType<SlotOutput.Delayed>(JsonSerializer.Deserialize(committed, AgentJson.Default.SlotOutput));

        Assert.Null(delayed.For);
        Assert.False(WrittenBack(committed).TryGetProperty("for", out _));
    }

    [Fact]
    public void ADelayedOutputOfADuration_KeepsTheDurationTheNodeGave()
    {
        var committed = """{"kind":"delayed","node":"Tick","until":"2026-01-01T00:00:01+00:00","then":{"node":"Tick","state":"BC85EC919161F6E0829094DA8B63CE674DA307190DDD23FD2F499FC63DC2A32D"},"for":"00:00:01.5000000","nodes":1,"segmentStart":0}"""u8.ToArray();

        Assert.Equal(TimeSpan.FromMilliseconds(1500), Assert.IsType<SlotOutput.Delayed>(JsonSerializer.Deserialize(committed, AgentJson.Default.SlotOutput)).For);
        Assert.Equal("00:00:01.5000000", WrittenBack(committed).GetProperty("for").GetString());
    }

    private static JsonElement WrittenBack(byte[] committed)
        => JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(JsonSerializer.Deserialize(committed, AgentJson.Default.SlotOutput)!, AgentJson.Default.SlotOutput))
            .RootElement;

    private static string Kind(byte[] output) => JsonDocument.Parse(output).RootElement.GetProperty("kind").GetString()!;

    private static async Task<Guid> RunAsync(AgentTestHost host, string scenario)
    {
        switch (scenario)
        {
            case "research":
                var research = await host.Agents.StartAsync<ResearchAgent, ResearchState>(new ResearchState("cursor", 0, []));
                await host.DrainAsync();
                return research;
            case "survey":
                var survey = await host.Agents.StartAsync<SurveyAgent, SurveyState>(new SurveyState("", []));
                await host.DrainAsync();
                return survey;
            case "ticker":
                var ticker = await host.Agents.StartAsync<TickerAgent, TickState>(new TickState(0, 2));
                await host.Harness.RunDueAsync();
                var disable = await host.Operator.ApplyControlAsync(
                    new AgentControlRequest
                    {
                        ControlId = Guid.Parse("0193a1b2-0000-7000-8000-0000000000c1"),
                        Verb = ControlVerb.Disable,
                        Scope = AgentControlScope.Run(ticker),
                        Actor = "alice",
                        Reason = "incident",
                    });
                await host.DrainAsync();
                await host.Operator.LiftControlAsync(disable.ControlId, "bob");
                await host.DrainAsync();
                return ticker;
            case "collector":
                var collector = await host.Agents.StartAsync<CollectorAgent, CollectState>(new CollectState([], 1));
                await host.DrainAsync();
                await host.Agents.SignalAsync(collector, new Approve(true, "bob"), "answer-1");
                await host.DrainAsync();
                return collector;
            case "refund":
                var refund = await host.Agents.StartAsync<RefundAgent, RefundState>(new RefundState("order-1", 30m));
                await host.DrainAsync();
                var approval = (await host.Agents.GetRunAsync(refund))!.Wait!.Approval!;
                await host.Agents.ApproveAsync(refund, approval.ActionHash, "bob");
                await host.DrainAsync();
                return refund;
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario));
        }
    }

    private static async Task<IReadOnlyList<(Guid JobId, byte[] Bytes)>> OutputsAsync(AgentTestHost host, Guid runId)
    {
        var outputs = new List<(Guid JobId, byte[] Bytes)>();
        foreach (var segment in await ((IRunIndexStore)host.Harness.Store).FindRunsAsync(RunAttribute.RunKey, runId.ToString("D"), null, 100))
        {
            foreach (var member in (await host.Harness.Store.GetWorkflowAsync(segment))!.Members)
            {
                if (await host.Harness.Store.GetJobOutputAsync(member.JobId) is { Length: > 0 } output)
                {
                    outputs.Add((member.JobId, output.ToArray()));
                }
            }
        }
        return [.. outputs.OrderBy(o => o.JobId)];
    }
}
