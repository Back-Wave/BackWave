using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using BackWave.Storage;

namespace BackWave.Conformance;

public abstract partial class ConformanceSuite
{
    // ── §5.15 State blobs ───────────────────────────────────────────────────────

    /// <summary>
    /// Gates a state blob clause on <see cref="ConformanceCapabilities.StateBlobs"/>. Fails the clause when
    /// the declaration and the store disagree, in either direction; otherwise writes the "skipped" line when
    /// the capability is not declared.
    /// </summary>
    private bool ProvidesStateBlobs(
        IJobStore store, [NotNullWhen(true)] out IStateBlobStore? blobs, [CallerMemberName] string clause = "")
    {
        blobs = store as IStateBlobStore;
        var declared = Capabilities.HasFlag(ConformanceCapabilities.StateBlobs);
        if (declared && blobs is null)
        {
            Assert.Fail(
                $"{clause}: {nameof(Capabilities)} declares {ConformanceCapabilities.StateBlobs}, but the store does "
                + $"not implement {nameof(IStateBlobStore)}. Implement it, or drop "
                + $"{ConformanceCapabilities.StateBlobs} from {nameof(Capabilities)}.");
        }
        if (blobs is not null && !declared)
        {
            Assert.Fail(
                $"{clause}: the store implements {nameof(IStateBlobStore)}, but {nameof(Capabilities)} does not "
                + $"declare {ConformanceCapabilities.StateBlobs}. Add {ConformanceCapabilities.StateBlobs} to "
                + $"{nameof(Capabilities)}.");
        }
        return Declares(ConformanceCapabilities.StateBlobs, clause);
    }

    private static byte[] BlobAddress(byte seed)
    {
        var address = new byte[StateBlobAddress.Length];
        for (var i = 0; i < address.Length; i++)
        {
            address[i] = (byte)(seed + i);
        }
        return address;
    }

    private static byte[] BlobContent(int length, byte seed = 0)
    {
        var content = new byte[length];
        for (var i = 0; i < content.Length; i++)
        {
            content[i] = (byte)(seed + i);
        }
        return content;
    }

    private static async Task<Guid> CreateBlobWorkflowAsync(IJobStore store)
    {
        var workflowId = Guid.NewGuid();
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(Workflow(workflowId, [WorkflowMember()]), T0));
        return workflowId;
    }

    /// <summary>
    /// Certifies that a state blob is insert-only: a second put of the same address, with the same bytes or
    /// with other bytes, reports AlreadyPresent and leaves the first bytes in place.
    /// </summary>
    [Fact]
    public async Task Clause_5_15_StateBlobs_APutIsIdempotent_TheFirstBytesStay()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesStateBlobs(store, out var blobs))
        {
            return;
        }
        var workflowId = await CreateBlobWorkflowAsync(store);
        var address = BlobAddress(1);
        var first = BlobContent(100, seed: 1);

        Assert.Equal(StateBlobPutResult.Stored, await blobs.PutStateBlobAsync(workflowId, address, first));
        Assert.Equal(StateBlobPutResult.AlreadyPresent, await blobs.PutStateBlobAsync(workflowId, address, first));
        Assert.Equal(StateBlobPutResult.AlreadyPresent, await blobs.PutStateBlobAsync(workflowId, address, BlobContent(100, seed: 2)));

        Assert.Equal(first, (await blobs.GetStateBlobAsync(workflowId, address))!.Value.ToArray());
    }

    /// <summary>
    /// Certifies that a stored blob reads back byte for byte, with every byte value and a length above the
    /// Job Output cap, and that the same address in another workflow is a separate blob.
    /// </summary>
    [Fact]
    public async Task Clause_5_15_StateBlobs_AGetReturnsTheExactBytesStored()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesStateBlobs(store, out var blobs))
        {
            return;
        }
        var workflowId = await CreateBlobWorkflowAsync(store);
        var otherWorkflowId = await CreateBlobWorkflowAsync(store);
        var address = BlobAddress(2);
        var content = BlobContent(store.Bounds.MaxOutputBytes + 4_465, seed: 7);
        var other = BlobContent(3, seed: 200);

        await blobs.PutStateBlobAsync(workflowId, address, content);
        await blobs.PutStateBlobAsync(otherWorkflowId, address, other);

        Assert.Equal(content, (await blobs.GetStateBlobAsync(workflowId, address))!.Value.ToArray());
        Assert.Equal(other, (await blobs.GetStateBlobAsync(otherWorkflowId, address))!.Value.ToArray());
    }

    /// <summary>
    /// Certifies that an address with nothing stored reads as null, in a workflow that holds other blobs and
    /// in a workflow that does not exist.
    /// </summary>
    [Fact]
    public async Task Clause_5_15_StateBlobs_AnUnknownAddressReadsAsNull()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesStateBlobs(store, out var blobs))
        {
            return;
        }
        var workflowId = await CreateBlobWorkflowAsync(store);
        await blobs.PutStateBlobAsync(workflowId, BlobAddress(3), BlobContent(10));

        Assert.Null(await blobs.GetStateBlobAsync(workflowId, BlobAddress(4)));
        Assert.Null(await blobs.GetStateBlobAsync(Guid.NewGuid(), BlobAddress(3)));
    }

    /// <summary>
    /// Certifies that a blob of exactly <see cref="StoreBounds.MaxStateBlobBytes"/> is stored whole, and that
    /// one byte more is rejected with <see cref="StateBlobTooLargeException"/> and stores nothing, never a
    /// truncated prefix.
    /// </summary>
    [Fact]
    public async Task Clause_5_15_StateBlobs_ABlobOverTheCap_IsRejected_AndNothingIsStored()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesStateBlobs(store, out var blobs))
        {
            return;
        }
        var workflowId = await CreateBlobWorkflowAsync(store);
        var max = store.Bounds.MaxStateBlobBytes;
        var atCap = BlobContent(max, seed: 3);

        Assert.Equal(StateBlobPutResult.Stored, await blobs.PutStateBlobAsync(workflowId, BlobAddress(5), atCap));
        Assert.Equal(atCap, (await blobs.GetStateBlobAsync(workflowId, BlobAddress(5)))!.Value.ToArray());

        var rejected = await Assert.ThrowsAsync<StateBlobTooLargeException>(async () =>
            await blobs.PutStateBlobAsync(workflowId, BlobAddress(6), BlobContent(max + 1)));
        Assert.Equal(max + 1, rejected.ActualBytes);
        Assert.Equal(max, rejected.MaxStateBlobBytes);
        Assert.Null(await blobs.GetStateBlobAsync(workflowId, BlobAddress(6)));
        Assert.Equal(StateBlobPutResult.Stored, await blobs.PutStateBlobAsync(workflowId, BlobAddress(6), BlobContent(1)));
    }

    /// <summary>
    /// Certifies that a put into a workflow that does not exist reports WorkflowNotFound and stores nothing,
    /// so a workflow created later with that id holds no blob.
    /// </summary>
    [Fact]
    public async Task Clause_5_15_StateBlobs_APutIntoAMissingWorkflow_ReturnsWorkflowNotFound_AndStoresNothing()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesStateBlobs(store, out var blobs))
        {
            return;
        }
        var workflowId = Guid.NewGuid();
        var address = BlobAddress(7);

        Assert.Equal(StateBlobPutResult.WorkflowNotFound, await blobs.PutStateBlobAsync(workflowId, address, BlobContent(10)));

        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(Workflow(workflowId, [WorkflowMember()]), T0));
        Assert.Null(await blobs.GetStateBlobAsync(workflowId, address));
    }

    /// <summary>
    /// Certifies that concurrent puts of one address store the blob once: exactly one put reports Stored,
    /// every other reports AlreadyPresent, and none surfaces a raw duplicate-key error.
    /// </summary>
    [Fact]
    public async Task Clause_5_15_StateBlobs_ConcurrentPutsOfOneAddress_StoreItOnce()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesStateBlobs(store, out var blobs))
        {
            return;
        }
        var workflowId = await CreateBlobWorkflowAsync(store);
        var address = BlobAddress(8);
        var content = BlobContent(1_000, seed: 9);

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            Task.Run(async () => await blobs.PutStateBlobAsync(workflowId, address, content))));

        Assert.Single(results, r => r == StateBlobPutResult.Stored);
        Assert.All(results.Where(r => r != StateBlobPutResult.Stored), r => Assert.Equal(StateBlobPutResult.AlreadyPresent, r));
        Assert.Equal(content, (await blobs.GetStateBlobAsync(workflowId, address))!.Value.ToArray());
    }

    /// <summary>
    /// Certifies that an address shorter or longer than 32 bytes is rejected with an
    /// <see cref="ArgumentException"/> on put and on get, and that the rejected put stores nothing.
    /// </summary>
    [Fact]
    public async Task Clause_5_15_StateBlobs_AnAddressThatIsNot32Bytes_IsRejected()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesStateBlobs(store, out var blobs))
        {
            return;
        }
        var workflowId = await CreateBlobWorkflowAsync(store);
        var tooLong = BlobContent(StateBlobAddress.Length + 1, seed: 11);

        await Assert.ThrowsAnyAsync<ArgumentException>(async () =>
            await blobs.PutStateBlobAsync(workflowId, BlobContent(StateBlobAddress.Length - 1), BlobContent(10)));
        await Assert.ThrowsAnyAsync<ArgumentException>(async () =>
            await blobs.PutStateBlobAsync(workflowId, tooLong, BlobContent(10)));
        await Assert.ThrowsAnyAsync<ArgumentException>(async () =>
            await blobs.GetStateBlobAsync(workflowId, BlobContent(StateBlobAddress.Length - 1)));
        await Assert.ThrowsAnyAsync<ArgumentException>(async () =>
            await blobs.GetStateBlobAsync(workflowId, tooLong));
        Assert.Null(await blobs.GetStateBlobAsync(workflowId, tooLong.AsMemory(0, StateBlobAddress.Length)));
    }

    /// <summary>
    /// Certifies that a put needs no lease: it succeeds into a workflow whose only member was never claimed,
    /// and into one whose only member already finished, from a caller that holds no job.
    /// </summary>
    [Fact]
    public async Task Clause_5_15_StateBlobs_APutNeedsNoLease()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesStateBlobs(store, out var blobs))
        {
            return;
        }
        var finished = await CreateBlobWorkflowAsync(store);
        var claimed = Assert.Single(await ClaimAsync(store, T0));
        await store.ReportOutcomeAsync(claimed.JobId, "w1", claimed.Attempt, new JobOutcome.Success(), T0);
        Assert.Equal(StateBlobPutResult.Stored, await blobs.PutStateBlobAsync(finished, BlobAddress(13), BlobContent(10)));

        var waiting = Guid.NewGuid();
        await store.EnqueueWorkflowAsync(Workflow(waiting, [WorkflowMember(dueTime: T0.AddDays(1))]), T0);
        Assert.Equal(StateBlobPutResult.Stored, await blobs.PutStateBlobAsync(waiting, BlobAddress(12), BlobContent(10)));

        Assert.NotNull(await blobs.GetStateBlobAsync(waiting, BlobAddress(12)));
        Assert.NotNull(await blobs.GetStateBlobAsync(finished, BlobAddress(13)));
    }

    /// <summary>
    /// Certifies that a workflow's blobs live exactly as long as the workflow: the retention sweep keeps them
    /// while any member remains and deletes them with the last member, after which a put reports
    /// WorkflowNotFound. The blobs of another workflow that is still running stay.
    /// </summary>
    [Fact]
    public async Task Clause_5_15_StateBlobs_BlobsAreDeletedWithTheWorkflowsLastMember()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesStateBlobs(store, out var blobs))
        {
            return;
        }
        var workflowId = Guid.NewGuid();
        await store.EnqueueWorkflowAsync(Workflow(workflowId, [WorkflowMember(), WorkflowMember()]), T0);
        var address = BlobAddress(14);
        await blobs.PutStateBlobAsync(workflowId, address, BlobContent(10));
        var running = Guid.NewGuid();
        await store.EnqueueWorkflowAsync(Workflow(running, [WorkflowMember(dueTime: T0.AddDays(1))]), T0);
        Assert.Equal(StateBlobPutResult.Stored, await blobs.PutStateBlobAsync(running, address, BlobContent(10, seed: 1)));
        foreach (var claimed in await ClaimAsync(store, T0))
        {
            await store.ReportOutcomeAsync(claimed.JobId, "w1", claimed.Attempt, new JobOutcome.Success(), T0);
        }

        Assert.Equal(1, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddHours(1), maxJobs: 1));
        Assert.NotNull(await blobs.GetStateBlobAsync(workflowId, address));

        Assert.Equal(1, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddHours(1), maxJobs: 1));
        Assert.Null(await blobs.GetStateBlobAsync(workflowId, address));
        Assert.Equal(StateBlobPutResult.WorkflowNotFound, await blobs.PutStateBlobAsync(workflowId, address, BlobContent(10)));
        var survivor = await blobs.GetStateBlobAsync(running, address);
        Assert.NotNull(survivor);
        Assert.Equal(BlobContent(10, seed: 1), survivor.Value.ToArray());
    }

    /// <summary>
    /// Certifies that a put interrupted before commit stores nothing: the blob is absent afterwards and a
    /// retried put stores it.
    /// </summary>
    [Fact]
    public async Task Clause_5_15_StateBlobs_APutInterruptedBeforeCommit_StoresNothing()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesStateBlobs(store, out var blobs))
        {
            return;
        }
        var armed = await CreateFaultArmedStoreAsync("state-blob-put");
        if (!Provided(ConformanceCapabilities.FaultInjection, armed, nameof(CreateFaultArmedStoreAsync)))
        {
            return;
        }
        if (armed is not IStateBlobStore armedBlobs)
        {
            Assert.Fail(
                $"{nameof(CreateFaultArmedStoreAsync)} returned a {armed.GetType().Name}, which does not implement "
                + $"{nameof(IStateBlobStore)}. Return a fault-armed store that keeps state blobs.");
            return;
        }
        var workflowId = await CreateBlobWorkflowAsync(store);
        var address = BlobAddress(15);

        await Assert.ThrowsAsync<FaultInjectedException>(async () =>
            await armedBlobs.PutStateBlobAsync(workflowId, address, BlobContent(10)));

        Assert.Null(await blobs.GetStateBlobAsync(workflowId, address));
        Assert.Equal(StateBlobPutResult.Stored, await blobs.PutStateBlobAsync(workflowId, address, BlobContent(10)));
    }

    /// <summary>
    /// Certifies that a put in the caller's transaction is all-or-nothing with it: a rolled-back put stores
    /// nothing, and a committed put becomes visible only at commit, including into a workflow created in the
    /// same transaction.
    /// </summary>
    [Fact]
    public async Task Clause_5_15_StateBlobs_APutCommitsAndRollsBackWithTheCallersTransaction()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesStateBlobs(store, out var blobs) || !store.SupportsTransactionalEnqueue)
        {
            return;
        }
        var existing = await CreateBlobWorkflowAsync(store);
        var rolledBack = BlobAddress(16);
        using (var transaction = BeginTransaction(store))
        {
            Assert.Equal(StateBlobPutResult.Stored, await blobs.PutStateBlobAsync(existing, rolledBack, BlobContent(10), transaction));
            transaction.Rollback();
        }
        Assert.Null(await blobs.GetStateBlobAsync(existing, rolledBack));

        var created = Guid.NewGuid();
        var committed = BlobContent(20, seed: 5);
        using (var transaction = BeginTransaction(store))
        {
            Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(Workflow(created, [WorkflowMember()]), T0, transaction));
            Assert.Equal(StateBlobPutResult.Stored, await blobs.PutStateBlobAsync(created, BlobAddress(17), committed, transaction));
            Assert.Null(await blobs.GetStateBlobAsync(created, BlobAddress(17)));
            transaction.Commit();
        }
        Assert.Equal(committed, (await blobs.GetStateBlobAsync(created, BlobAddress(17)))!.Value.ToArray());
    }
}
