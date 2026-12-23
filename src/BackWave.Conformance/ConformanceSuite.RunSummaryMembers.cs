using BackWave.Storage;

namespace BackWave.Conformance;

public abstract partial class ConformanceSuite
{
    private sealed record ExpectedRunMember(Guid RunId, bool HasParent, byte[]? Output);

    private static async Task AssertRunMembersAsync(IJobStore store, IReadOnlyList<RunMember> read, IReadOnlyDictionary<Guid, ExpectedRunMember> expected)
    {
        var ids = read.Select(member => member.Job.JobId).ToList();
        Assert.True(
            ids.Count == ids.Distinct().Count() && expected.Keys.ToHashSet().SetEquals(ids),
            $"The member read returned {ids.Count} members ({ids.Distinct().Count()} distinct), not exactly each of the {expected.Count} members of the runs' workflows once.");
        foreach (var member in read)
        {
            var name = member.Job.WireName;
            var (runId, hasParent, output) = expected[member.Job.JobId];
            Assert.True(member.RunId == runId, $"The member read returned {name} under run {member.RunId}, not under run {runId}.");
            Assert.True(member.Job.Tags.Count == 0, $"The member read returned {name} with {member.Job.Tags.Count} tags, not none.");
            Assert.True(member.Job.Output is null, $"The member read returned {name} with an output on its job record, not in its member output.");
            var job = (await store.GetJobAsync(member.Job.JobId))! with { Tags = JobTags.Empty, Output = null };
            Assert.Equal(job with { Payload = default }, member.Job with { Payload = default });
            Assert.Equal(job.Payload.ToArray(), member.Job.Payload.ToArray());
            Assert.True(member.HasParent == hasParent, $"The member read says an edge {(member.HasParent ? "ends" : "does not end")} at {name}.");
            Assert.True(
                output is null ? member.Output is null : member.Output is { } bytes && bytes.Span.SequenceEqual(output),
                $"The member read returned {(member.Output is { } got ? $"{got.Length} bytes" : "no")} output for {name}, "
                + $"not {(output is null ? "none" : $"its {output.Length} bytes")}.");
        }
        foreach (var workflow in read.GroupBy(member => member.Job.WorkflowId))
        {
            var sequences = workflow.Select(member => member.Job.Sequence).ToList();
            Assert.True(
                sequences.Zip(sequences.Skip(1)).All(pair => pair.First < pair.Second),
                $"The member read returned the members of workflow {workflow.Key} out of enqueue order.");
        }
    }

    /// <summary>
    /// Certifies that a member read returns every member of every workflow that holds the <c>$run</c> row of a run it
    /// names, and no other: of a run whose first workflow has a member that succeeded with output, one that succeeded
    /// without output, one that failed with output, and one that an edge gates, and whose later segment has two members
    /// joined by an edge, it returns all six. Each comes under its run, as <see cref="IJobStore.GetJobAsync"/> returns
    /// it but with no tags and no output, with whether an edge ends at it, and with its output only when it succeeded
    /// with one; the members of each workflow come in enqueue order. A workflow whose <c>$run</c> value is the run id in
    /// upper case is no segment of the run. A read of another run returns only that run's members, a read of both
    /// returns both under their own runs, a repeated id reads its run once, and an unknown id and an empty list read
    /// nothing.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_AMemberRead_ReturnsEveryMemberOfEveryWorkflowThatHoldsTheRunsRow()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        var (runId, segment, other) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var queue = $"members-{runId:N}";
        var withOutput = WorkflowMember("with-output", queue: $"{queue}-output") with { Tags = JobTags.Empty.WithTag("tenant", "acme") };
        var withoutOutput = WorkflowMember("without-output", queue: $"{queue}-plain");
        var failed = WorkflowMember("failed", queue: $"{queue}-failed");
        var gated = WorkflowMember("gated", queue: queue) with { Parents = [withOutput.JobId] };
        var waiting = WorkflowMember("waiting", queue: queue, dueTime: T0.AddDays(1));
        var next = WorkflowMember("next", queue: queue) with { Parents = [waiting.JobId] };
        var otherMember = WorkflowMember("other", queue: queue, dueTime: T0.AddDays(1));
        async Task StartAsync(Guid workflowId, NewJob[] members, RunAttribute row, bool summarized)
            => Assert.Equal(WorkflowEnqueueResult.Ok, await index.StartRunAsync(
                Workflow(workflowId, members), T0, BlobAddress(81), BlobContent(4), [row], summary: summarized ? StartSummary(workflowId) : null));
        await StartAsync(runId, [withOutput, withoutOutput, failed, gated], RunRow(runId), summarized: true);
        await StartAsync(segment, [waiting, next], RunRow(runId), summarized: false);
        await StartAsync(other, [otherMember], RunRow(other), summarized: true);
        await StartAsync(
            Guid.NewGuid(), [WorkflowMember("upper-case", queue: queue, dueTime: T0.AddDays(1))],
            new(RunAttribute.RunKey, runId.ToString("D").ToUpperInvariant()), summarized: false);
        async Task FinishAsync(NewJob member, JobOutcome outcome, ReadOnlyMemory<byte>? blob)
        {
            var claimed = Assert.Single(await ClaimAsync(store, T0, queue: member.Queue));
            Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(claimed.JobId, "w1", claimed.Attempt, outcome, T0, output: blob));
        }
        var output = Output();
        await FinishAsync(withOutput, new JobOutcome.Success(), output);
        await FinishAsync(withoutOutput, new JobOutcome.Success(), null);
        await FinishAsync(failed, new JobOutcome.Failure(null, "fatal"), Output(8));
        Dictionary<Guid, ExpectedRunMember> run = new()
        {
            [withOutput.JobId] = new(runId, HasParent: false, output),
            [withoutOutput.JobId] = new(runId, HasParent: false, null),
            [failed.JobId] = new(runId, HasParent: false, null),
            [gated.JobId] = new(runId, HasParent: true, null),
            [waiting.JobId] = new(runId, HasParent: false, null),
            [next.JobId] = new(runId, HasParent: true, null),
        };
        Dictionary<Guid, ExpectedRunMember> otherRun = new() { [otherMember.JobId] = new(other, HasParent: false, null) };

        await AssertRunMembersAsync(store, await summaries.ReadRunMembersAsync([runId]), run);
        await AssertRunMembersAsync(store, await summaries.ReadRunMembersAsync([other]), otherRun);
        await AssertRunMembersAsync(store, await summaries.ReadRunMembersAsync([other, runId]), run.Concat(otherRun).ToDictionary());
        await AssertRunMembersAsync(store, await summaries.ReadRunMembersAsync([runId, runId]), run);
        Assert.Empty(await summaries.ReadRunMembersAsync([Guid.NewGuid()]));
        Assert.Empty(await summaries.ReadRunMembersAsync([]));
    }

    /// <summary>
    /// Certifies that a member read of exactly <see cref="StoreBounds.MaxMonitorPageSize"/> ids is accepted and returns
    /// the members of the runs among them, that one of more ids throws an <see cref="ArgumentException"/>, and that a
    /// null list throws an <see cref="ArgumentNullException"/>.
    /// </summary>
    [Fact]
    public async Task Clause_5_22_RunSummary_AMemberRead_TakesUpToTheCap_AndRejectsMoreOrNull()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunSummary(store, out var summaries, out var index))
        {
            return;
        }
        var runId = Guid.NewGuid();
        var member = WorkflowMember("member", dueTime: T0.AddDays(1));
        Assert.Equal(WorkflowEnqueueResult.Ok, await index.StartRunAsync(
            Workflow(runId, [member]), T0, BlobAddress(82), BlobContent(4), [RunRow(runId)], summary: StartSummary(runId)));
        Guid[] full = [runId, .. Enumerable.Range(0, store.Bounds.MaxMonitorPageSize - 1).Select(_ => Guid.NewGuid())];

        IReadOnlyList<RunMember> read = [];
        var thrown = await Record.ExceptionAsync(async () => read = await summaries.ReadRunMembersAsync(full));
        Assert.True(thrown is null, $"A member read of exactly the cap threw {thrown?.GetType().Name}: {thrown?.Message}");
        Assert.Equal([(runId, member.JobId)], read.Select(found => (found.RunId, found.Job.JobId)));
        await Assert.ThrowsAsync<ArgumentException>(async () => await summaries.ReadRunMembersAsync([.. full, Guid.NewGuid()]));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await summaries.ReadRunMembersAsync(null!));
    }
}
