using BackWave.Agents.Simulation.Harness;
using BackWave.Agents.Simulation.Plan;
using BackWave.Storage;

namespace BackWave.Agents.Simulation;

public sealed class TraceTests
{
    /// <summary>A value that falls to its type's text, such as a list or a byte payload inside a record, hashes by its type, not its content.</summary>
    [Theory]
    [InlineData(4UL)]
    [InlineData(12UL)]
    [InlineData(46UL)]
    public async Task ATrace_SpellsOutEveryValue_NeverATypeName(ulong seed)
    {
        var result = await AgentSimulation.GenerateAsync(AgentScenario.Generate(seed), keepTrace: true);

        Assert.DoesNotContain(
            result.Trace!.Where(line => !line.Contains(" violation ", StringComparison.Ordinal)),
            line => line.Contains("System.", StringComparison.Ordinal) || line.Contains("<>z__", StringComparison.Ordinal));
    }

    [Fact]
    public void TwoJobsThatDifferOnlyInTheirPayload_TraceDifferently()
    {
        var job = new NewJob(Guid.Empty, "agent-slot", new byte[] { 1, 2, 3 }, "default", DateTimeOffset.UnixEpoch);

        Assert.NotEqual(SimTrace.Of(job), SimTrace.Of(job with { Payload = new byte[] { 1, 2, 4 } }));
        Assert.NotEqual(
            SimTrace.Of(new WaitRequest { WorkflowId = Guid.Empty, SlotId = Guid.Empty, WaitKey = "answer", Successor = job }),
            SimTrace.Of(new WaitRequest { WorkflowId = Guid.Empty, SlotId = Guid.Empty, WaitKey = "answer", Successor = job with { Payload = new byte[] { 9 } } }));
    }
}
