using System.Collections;
using BackWave.Storage;
using BackWave.Storage.InMemory;

namespace BackWave.Tests;

public sealed class InMemoryRunIndexTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task StartRun_RejectsANullWorkflowOrAttributes()
    {
        var store = new InMemoryJobStore();

        await Assert.ThrowsAsync<ArgumentNullException>(async () =>
            await store.StartRunAsync(null!, T0, new byte[StateBlobAddress.Length], "{}"u8.ToArray(), []));
        await Assert.ThrowsAsync<ArgumentNullException>(async () =>
            await store.StartRunAsync(Run(Guid.NewGuid()), T0, new byte[StateBlobAddress.Length], "{}"u8.ToArray(), null!));
    }

    [Fact]
    public async Task StartRun_ReadsTheAttributesOnce_SoThePurgeRemovesEveryRowItWrote()
    {
        var store = new InMemoryJobStore();
        var runId = Guid.NewGuid();
        var attributes = new ShiftingAttributes();

        Assert.Equal(WorkflowEnqueueResult.Ok, await store.StartRunAsync(
            Run(runId), T0, new byte[StateBlobAddress.Length], "{}"u8.ToArray(), attributes));
        var indexed = await IndexedValuesAsync(store, attributes.Enumerations);
        Assert.Single(indexed);

        var member = Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", ["default"], 1, TimeSpan.FromMinutes(1), T0)));
        await store.ReportOutcomeAsync(member.JobId, "w1", member.Attempt, new JobOutcome.Success(), T0);
        Assert.Equal(1, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddHours(1), 10));

        Assert.Empty(await IndexedValuesAsync(store, attributes.Enumerations));
    }

    private static WorkflowDefinition Run(Guid runId)
        => new() { WorkflowId = runId, Members = [new NewJob(Guid.NewGuid(), "agent-slot", "{}"u8.ToArray(), "default", T0)] };

    private static async Task<List<string>> IndexedValuesAsync(InMemoryJobStore store, int enumerations)
    {
        var indexed = new List<string>();
        for (var i = 1; i <= enumerations; i++)
        {
            if ((await store.FindRunsAsync("tenant", $"t{i}", null, 10)).Count > 0)
            {
                indexed.Add($"t{i}");
            }
        }
        return indexed;
    }

    /// <summary>Yields a different tenant each time it is enumerated.</summary>
    private sealed class ShiftingAttributes : IReadOnlyCollection<RunAttribute>
    {
        public int Enumerations { get; private set; }

        public int Count => 1;

        public IEnumerator<RunAttribute> GetEnumerator()
        {
            Enumerations++;
            yield return new RunAttribute("tenant", $"t{Enumerations}");
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
