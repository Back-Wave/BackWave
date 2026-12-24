using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using BackWave.Storage;

namespace BackWave.Conformance;

public abstract partial class ConformanceSuite
{
    // ── §5.16 Run index ─────────────────────────────────────────────────────────

    /// <summary>
    /// Gates a run index clause on <see cref="ConformanceCapabilities.RunIndex"/>. Fails the clause when the
    /// declaration and the store disagree, in either direction, or when the store indexes runs but keeps no
    /// state blobs; otherwise writes the "skipped" line when the capability is not declared.
    /// </summary>
    private bool ProvidesRunIndex(
        IJobStore store, [NotNullWhen(true)] out IRunIndexStore? index, [NotNullWhen(true)] out IStateBlobStore? blobs,
        [CallerMemberName] string clause = "")
    {
        index = store as IRunIndexStore;
        blobs = store as IStateBlobStore;
        var declared = Capabilities.HasFlag(ConformanceCapabilities.RunIndex);
        if (declared && index is null)
        {
            Assert.Fail(
                $"{clause}: {nameof(Capabilities)} declares {ConformanceCapabilities.RunIndex}, but the store does "
                + $"not implement {nameof(IRunIndexStore)}. Implement it, or drop "
                + $"{ConformanceCapabilities.RunIndex} from {nameof(Capabilities)}.");
        }
        if (index is not null && !declared)
        {
            Assert.Fail(
                $"{clause}: the store implements {nameof(IRunIndexStore)}, but {nameof(Capabilities)} does not "
                + $"declare {ConformanceCapabilities.RunIndex}. Add {ConformanceCapabilities.RunIndex} to "
                + $"{nameof(Capabilities)}.");
        }
        if (index is not null && blobs is null)
        {
            Assert.Fail(
                $"{clause}: the store implements {nameof(IRunIndexStore)} but not {nameof(IStateBlobStore)}. A run "
                + "start stores the run's initial state blob, so a store that indexes runs must keep state blobs.");
        }
        return Declares(ConformanceCapabilities.RunIndex, clause);
    }

    /// <summary>
    /// Certifies that a run start writes all of its parts: the workflow with a claimable root member, the
    /// initial state blob, and one index row per distinct attribute, including a key with two values. An
    /// exact duplicate row is indexed once.
    /// </summary>
    [Fact]
    public async Task Clause_5_16_RunIndex_ARunStart_WritesTheWorkflowTheBlobAndTheRows()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunIndex(store, out var index, out var blobs))
        {
            return;
        }
        var runId = Guid.NewGuid();
        var root = WorkflowMember();
        var state = BlobContent(300, seed: 4);
        RunAttribute[] attributes =
            [new("tenant", "acme"), new("$cap", "mail.send"), new("$cap", "files.read"), new("tenant", "acme")];

        Assert.Equal(WorkflowEnqueueResult.Ok, await index.StartRunAsync(Workflow(runId, [root]), T0, BlobAddress(20), state, attributes));

        Assert.Equal(root.JobId, Assert.Single((await store.GetWorkflowAsync(runId))!.Members).JobId);
        Assert.Equal(root.JobId, Assert.Single(await ClaimAsync(store, T0)).JobId);
        Assert.Equal(state, Assert.NotNull(await blobs.GetStateBlobAsync(runId, BlobAddress(20))).ToArray());
        Assert.Equal([runId], await index.FindRunsAsync("tenant", "acme", null, 10));
        Assert.Equal([runId], await index.FindRunsAsync("$cap", "mail.send", null, 10));
        Assert.Equal([runId], await index.FindRunsAsync("$cap", "files.read", null, 10));
    }

    /// <summary>
    /// Certifies that a rejected run start writes nothing: a second start of an existing run leaves the
    /// first run's blob and rows alone and adds none of its own; a workflow the store rejects, a state blob
    /// over the cap, and an append each leave no workflow, no blob, and no index row.
    /// </summary>
    [Fact]
    public async Task Clause_5_16_RunIndex_ARejectedRunStart_WritesNothing()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunIndex(store, out var index, out var blobs))
        {
            return;
        }
        var runId = Guid.NewGuid();
        await index.StartRunAsync(Workflow(runId, [WorkflowMember()]), T0, BlobAddress(21), BlobContent(10), [new("tenant", "first")]);

        Assert.Equal(WorkflowEnqueueResult.DuplicateWorkflow, await index.StartRunAsync(
            Workflow(runId, [WorkflowMember()]), T0, BlobAddress(22), BlobContent(10), [new("tenant", "second")]));
        Assert.Equal([runId], await index.FindRunsAsync("tenant", "first", null, 10));
        Assert.Empty(await index.FindRunsAsync("tenant", "second", null, 10));
        Assert.Null(await blobs.GetStateBlobAsync(runId, BlobAddress(22)));
        Assert.Single((await store.GetWorkflowAsync(runId))!.Members);

        var unknownParent = WorkflowMember() with { Parents = [Guid.NewGuid()] };
        var rejected = Guid.NewGuid();
        Assert.NotEqual(WorkflowEnqueueResult.Ok, await index.StartRunAsync(
            Workflow(rejected, [WorkflowMember(), unknownParent]), T0, BlobAddress(23), BlobContent(10), [new("tenant", "rejected")]));
        await AssertNoRunAsync(store, index, blobs, rejected, BlobAddress(23), "rejected");

        var tooLarge = Guid.NewGuid();
        await Assert.ThrowsAsync<StateBlobTooLargeException>(async () => await index.StartRunAsync(
            Workflow(tooLarge, [WorkflowMember()]), T0, BlobAddress(24), BlobContent(store.Bounds.MaxStateBlobBytes + 1),
            [new("tenant", "too-large")]));
        await AssertNoRunAsync(store, index, blobs, tooLarge, BlobAddress(24), "too-large");

        await Assert.ThrowsAnyAsync<ArgumentException>(async () => await index.StartRunAsync(
            Workflow(runId, [WorkflowMember()], isAppend: true), T0, BlobAddress(25), BlobContent(10), [new("tenant", "append")]));
        Assert.Empty(await index.FindRunsAsync("tenant", "append", null, 10));
        Assert.Null(await blobs.GetStateBlobAsync(runId, BlobAddress(25)));
        Assert.Single((await store.GetWorkflowAsync(runId))!.Members);
    }

    private static async Task AssertNoRunAsync(
        IJobStore store, IRunIndexStore index, IStateBlobStore blobs, Guid runId, byte[] address, string tenant)
    {
        Assert.Null(await store.GetWorkflowAsync(runId));
        Assert.Null(await blobs.GetStateBlobAsync(runId, address));
        Assert.Empty(await index.FindRunsAsync("tenant", tenant, null, 10));
    }

    /// <summary>
    /// Certifies that a run's index rows live exactly as long as its workflow: the retention sweep keeps them
    /// while any member remains and deletes them with the last member, and another run's row under the same
    /// key and value stays.
    /// </summary>
    [Fact]
    public async Task Clause_5_16_RunIndex_RowsAreDeletedWithTheWorkflowsLastMember()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunIndex(store, out var index, out _))
        {
            return;
        }
        var purged = Guid.NewGuid();
        await index.StartRunAsync(
            Workflow(purged, [WorkflowMember(), WorkflowMember()]), T0, BlobAddress(26), BlobContent(10), [new("tenant", "acme")]);
        var kept = Guid.NewGuid();
        await index.StartRunAsync(
            Workflow(kept, [WorkflowMember(dueTime: T0.AddDays(1))]), T0, BlobAddress(26), BlobContent(10), [new("tenant", "acme")]);
        foreach (var claimed in await ClaimAsync(store, T0))
        {
            await store.ReportOutcomeAsync(claimed.JobId, "w1", claimed.Attempt, new JobOutcome.Success(), T0);
        }
        Assert.Equal(1, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddHours(1), maxJobs: 1));
        Assert.True(
            new HashSet<Guid> { purged, kept }.SetEquals(await index.FindRunsAsync("tenant", "acme", null, 10)),
            "Purging one member of a two-member run deleted its index rows before the run's last member.");

        Assert.Equal(1, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddHours(1), maxJobs: 1));
        Assert.Equal([kept], await index.FindRunsAsync("tenant", "acme", null, 10));
    }

    /// <summary>
    /// Certifies that the lookup pages through 10,000 runs of one key and value in the store's own total order
    /// on the workflow id, which need not be <see cref="Guid.CompareTo(Guid)"/>: the walk returns every run
    /// once and none of another value's runs, a page never holds its <c>after</c> id, every page before the
    /// last is full, a page after any id starts at the id that followed it in the walk, and the page after the
    /// last id is empty.
    /// </summary>
    [Fact]
    public async Task Clause_5_16_RunIndex_TheLookupPagesTenThousandRuns_WithNoDuplicateAndNoGap()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunIndex(store, out var index, out _))
        {
            return;
        }
        var acme = new HashSet<Guid>();
        for (var i = 0; i < 10_010; i++)
        {
            var runId = Guid.NewGuid();
            var tenant = i % 1_001 == 0 ? "other" : "acme";
            Assert.Equal(WorkflowEnqueueResult.Ok, await index.StartRunAsync(
                Workflow(runId, [WorkflowMember(dueTime: T0.AddDays(1))]), T0, BlobAddress(27), BlobContent(1), [new("tenant", tenant)]));
            if (tenant == "acme")
            {
                acme.Add(runId);
            }
        }
        Assert.Equal(10_000, acme.Count);
        var pageSize = store.Bounds.MaxMonitorPageSize;

        var found = new List<Guid>();
        var pages = new List<int>();
        Guid? after = null;
        while (await index.FindRunsAsync("tenant", "acme", after, pageSize) is { Count: > 0 } page)
        {
            Assert.True(page.Count <= pageSize, $"A page holds {page.Count} ids, more than the limit {pageSize}.");
            Assert.True(after is null || !page.Contains(after.Value), $"The page after {after} holds {after} itself.");
            found.AddRange(page);
            pages.Add(page.Count);
            Assert.True(found.Count <= acme.Count, $"The walk returned {found.Count} ids for {acme.Count} indexed runs.");
            after = page[^1];
        }
        Assert.Equal(found.Count, found.Distinct().Count());
        Assert.True(acme.SetEquals(found), "The walk did not return exactly the runs indexed under tenant=acme.");
        Assert.All(pages.SkipLast(1), count => Assert.Equal(pageSize, count));

        Assert.Equal([found[5_000]], await index.FindRunsAsync("tenant", "acme", found[4_999], 1));
        Assert.Empty(await index.FindRunsAsync("tenant", "acme", found[^1], pageSize));
    }

    /// <summary>
    /// Certifies that the lookup matches the key and the value exactly: ordinally, case-sensitively, and with
    /// no trimming.
    /// </summary>
    [Fact]
    public async Task Clause_5_16_RunIndex_TheLookupMatchesTheKeyAndTheValueExactly()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunIndex(store, out var index, out _))
        {
            return;
        }
        var lower = Guid.NewGuid();
        var upper = Guid.NewGuid();
        var otherKey = Guid.NewGuid();
        await index.StartRunAsync(Workflow(lower, [WorkflowMember()]), T0, BlobAddress(28), BlobContent(1), [new("tenant", "acme")]);
        await index.StartRunAsync(Workflow(upper, [WorkflowMember()]), T0, BlobAddress(28), BlobContent(1), [new("tenant", "Acme")]);
        await index.StartRunAsync(Workflow(otherKey, [WorkflowMember()]), T0, BlobAddress(28), BlobContent(1), [new("Tenant", "acme")]);

        Assert.Equal([lower], await index.FindRunsAsync("tenant", "acme", null, 10));
        Assert.Equal([upper], await index.FindRunsAsync("tenant", "Acme", null, 10));
        Assert.Equal([otherKey], await index.FindRunsAsync("Tenant", "acme", null, 10));
        Assert.Empty(await index.FindRunsAsync("tenant", "ACME", null, 10));
        Assert.Empty(await index.FindRunsAsync("tenant", "acme ", null, 10));
    }

    /// <summary>
    /// Certifies that a page size below 1 is rejected with an <see cref="ArgumentOutOfRangeException"/>, and
    /// that one above <see cref="StoreBounds.MaxMonitorPageSize"/> is clamped down to it.
    /// </summary>
    [Fact]
    public async Task Clause_5_16_RunIndex_APageSizeBelowOne_IsRejected_AndOneAboveTheCap_IsClamped()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunIndex(store, out var index, out _))
        {
            return;
        }
        var max = store.Bounds.MaxMonitorPageSize;
        for (var i = 0; i <= max; i++)
        {
            await index.StartRunAsync(
                Workflow(Guid.NewGuid(), [WorkflowMember(dueTime: T0.AddDays(1))]), T0, BlobAddress(32), BlobContent(1), [new("tenant", "many")]);
        }

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await index.FindRunsAsync("tenant", "many", null, 0));
        Assert.Equal(max, (await index.FindRunsAsync("tenant", "many", null, max + 1)).Count);
        Assert.Equal(max, (await index.FindRunsAsync("tenant", "many", null, int.MaxValue)).Count);
    }

    /// <summary>
    /// Certifies that a run start interrupted before commit writes nothing, and that a retried start writes
    /// everything.
    /// </summary>
    [Fact]
    public async Task Clause_5_16_RunIndex_ARunStartInterruptedBeforeCommit_WritesNothing()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunIndex(store, out var index, out var blobs))
        {
            return;
        }
        var armed = await CreateFaultArmedStoreAsync("run-start");
        if (!Provided(ConformanceCapabilities.FaultInjection, armed, nameof(CreateFaultArmedStoreAsync)))
        {
            return;
        }
        var runId = Guid.NewGuid();
        var workflow = Workflow(runId, [WorkflowMember()]);

        await Assert.ThrowsAsync<FaultInjectedException>(async () => await ((IRunIndexStore)armed).StartRunAsync(
            workflow, T0, BlobAddress(29), BlobContent(10), [new("tenant", "faulted")]));
        await AssertNoRunAsync(store, index, blobs, runId, BlobAddress(29), "faulted");

        Assert.Equal(WorkflowEnqueueResult.Ok, await index.StartRunAsync(workflow, T0, BlobAddress(29), BlobContent(10), [new("tenant", "faulted")]));
        Assert.Equal([runId], await index.FindRunsAsync("tenant", "faulted", null, 10));
    }

    /// <summary>
    /// Certifies that a run start in the caller's transaction is all-or-nothing with it: a rolled-back start
    /// writes no workflow, no blob, and no index row, and a committed start writes all three.
    /// </summary>
    [Fact]
    public async Task Clause_5_16_RunIndex_ARunStartCommitsAndRollsBackWithTheCallersTransaction()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunIndex(store, out var index, out var blobs) || !store.SupportsTransactionalEnqueue)
        {
            return;
        }
        var rolledBack = Guid.NewGuid();
        using (var transaction = BeginTransaction(store))
        {
            Assert.Equal(WorkflowEnqueueResult.Ok, await index.StartRunAsync(
                Workflow(rolledBack, [WorkflowMember()]), T0, BlobAddress(31), BlobContent(10), [new("tenant", "rolled-back")], transaction: transaction));
            transaction.Rollback();
        }
        await AssertNoRunAsync(store, index, blobs, rolledBack, BlobAddress(31), "rolled-back");

        var disposed = Guid.NewGuid();
        using (var transaction = BeginTransaction(store))
        {
            Assert.Equal(WorkflowEnqueueResult.Ok, await index.StartRunAsync(
                Workflow(disposed, [WorkflowMember()]), T0, BlobAddress(32), BlobContent(10), [new("tenant", "disposed")], transaction: transaction));
        }
        await AssertNoRunAsync(store, index, blobs, disposed, BlobAddress(32), "disposed");

        var committed = Guid.NewGuid();
        using (var transaction = BeginTransaction(store))
        {
            Assert.Equal(WorkflowEnqueueResult.Ok, await index.StartRunAsync(
                Workflow(committed, [WorkflowMember()]), T0, BlobAddress(31), BlobContent(10), [new("tenant", "committed")], transaction: transaction));
            transaction.Commit();
        }
        Assert.Single((await store.GetWorkflowAsync(committed))!.Members);
        Assert.Equal(BlobContent(10), (await blobs.GetStateBlobAsync(committed, BlobAddress(31)))!.Value.ToArray());
        Assert.Equal([committed], await index.FindRunsAsync("tenant", "committed", null, 10));
    }

    /// <summary>
    /// Certifies that concurrent starts of one run write it once: exactly one start reports Ok, every other
    /// reports DuplicateWorkflow, and only the winner's index row exists.
    /// </summary>
    [Fact]
    public async Task Clause_5_16_RunIndex_ConcurrentStartsOfOneRun_WriteItOnce()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunIndex(store, out var index, out _))
        {
            return;
        }
        var runId = Guid.NewGuid();

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(async () => await index.StartRunAsync(
            Workflow(runId, [WorkflowMember()]), T0, BlobAddress(30), BlobContent(10), [new("tenant", $"t{i}")]))));

        var winner = Assert.Single(Enumerable.Range(0, 8), i => results[i] == WorkflowEnqueueResult.Ok);
        Assert.All(results.Where(r => r != WorkflowEnqueueResult.Ok), r => Assert.Equal(WorkflowEnqueueResult.DuplicateWorkflow, r));
        for (var i = 0; i < 8; i++)
        {
            IReadOnlyList<Guid> expected = i == winner ? [runId] : [];
            Assert.Equal(expected, await index.FindRunsAsync("tenant", $"t{i}", null, 10));
        }
    }

    /// <summary>
    /// Certifies that a workflow's rows read back by its id, each once, in ascending ordinal order of key and then
    /// value, and only its own: an unknown workflow and a purged one read as empty, and another run's rows under the
    /// same key and value stay with that run.
    /// </summary>
    [Fact]
    public async Task Clause_5_16_RunIndex_AWorkflowsRows_ReadBackByItsId()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunIndex(store, out var index, out _))
        {
            return;
        }
        var (runId, other) = (Guid.NewGuid(), Guid.NewGuid());
        var member = WorkflowMember(queue: $"rows-{runId:N}");
        Assert.Equal(WorkflowEnqueueResult.Ok, await index.StartRunAsync(
            Workflow(runId, [member]), T0, BlobAddress(32), BlobContent(10),
            [new("tenant", "acme"), new("$cap", "mail.send"), new("Tenant", "acme"), new("$cap", "files.read"), new("tenant", "acme")]));
        Assert.Equal(WorkflowEnqueueResult.Ok, await index.StartRunAsync(
            Workflow(other, [WorkflowMember(dueTime: T0.AddDays(1))]), T0, BlobAddress(32), BlobContent(10), [new("tenant", "acme")]));

        Assert.Equal(
            [("$cap", "files.read"), ("$cap", "mail.send"), ("Tenant", "acme"), ("tenant", "acme")],
            (await index.GetRunAttributesAsync(runId)).Select(row => (row.Key, row.Value)));
        Assert.Equal([("tenant", "acme")], (await index.GetRunAttributesAsync(other)).Select(row => (row.Key, row.Value)));
        Assert.Empty(await index.GetRunAttributesAsync(Guid.NewGuid()));

        await store.ReportOutcomeAsync(
            Assert.Single(await ClaimAsync(store, T0, queue: member.Queue)).JobId, "w1", 1, new JobOutcome.Success(), T0);
        Assert.Equal(1, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddHours(1), maxJobs: 10));

        Assert.Empty(await index.GetRunAttributesAsync(runId));
        Assert.Equal([("tenant", "acme")], (await index.GetRunAttributesAsync(other)).Select(row => (row.Key, row.Value)));
    }

    /// <summary>
    /// Certifies that a run start with a summary row on a store that keeps no run summaries throws a
    /// <see cref="NotSupportedException"/> and writes no workflow, no state blob, and no index row; a store that keeps
    /// run summaries writes the run and its row.
    /// </summary>
    [Fact]
    public async Task Clause_5_16_RunIndex_AStartWithASummary_ThrowsNotSupported_WhenTheStoreKeepsNoRunSummaries()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesRunIndex(store, out var index, out var blobs))
        {
            return;
        }
        var runId = Guid.NewGuid();
        var summary = new RunSummaryValues { RunId = runId, Segment = runId, Agent = "triage", Version = 1, Status = 0, StartedAt = T0 };
        async Task<WorkflowEnqueueResult> StartAsync() => await index.StartRunAsync(
            Workflow(runId, [WorkflowMember(dueTime: T0.AddDays(1))]), T0, BlobAddress(33), BlobContent(10), [new("tenant", "summary")], summary: summary);

        if (store is IAgentRunSummaryStore summaries)
        {
            Assert.Equal(WorkflowEnqueueResult.Ok, await StartAsync());
            Assert.Equal(runId, Assert.Single(await summaries.ListRunSummariesAsync(new() { Limit = 10 })).Summary.RunId);
            return;
        }
        await Assert.ThrowsAsync<NotSupportedException>(StartAsync);
        await AssertNoRunAsync(store, index, blobs, runId, BlobAddress(33), "summary");
    }
}
