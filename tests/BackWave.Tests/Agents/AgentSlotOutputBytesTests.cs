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
        { "research", "completed,continued,rolledOver", "1C1CC56E76EC47C7E7B8350B9C66E7AB21BAC01BA17674C0E2C08ED08E72F347" },
        { "survey", "completed,continued,fannedOut,forked", "3C5BF94FFD475DAFE8DC8A063798F644A9D1C53C33DD8248A778219622FC134C" },
        { "ticker", "completed,delayed,paused,released", "1875935206DC150CE677A1F8E816C452F396249140711497A9DA7948913EFD06" },
        { "collector", "completed,held,suspended", "8804C664CC4FF44F0E40CBEB87988A04620029BEB68154B60F0A19E895BCA4BC" },
        { "refund", "awaitingApproval,completed,governed,proposed", "B812C05DD048BA02D8239209ADC79E6F22492292CA077167568F141C3078D5A1" },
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
