using BackWave.Core;
using BackWave.Storage;
using BackWave.Storage.InMemory;

namespace BackWave.Tests;

public sealed class InMemoryGovernanceAuditTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 13, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ABufferedDecisionWhoseAttemptIsNoLongerLive_FailsTheCommit_EvenWhenItsIdWasRecordedMeanwhile()
    {
        var store = new InMemoryJobStore();
        var job = new NewJob(Guid.NewGuid(), "slot", "{}"u8.ToArray(), "default", T0);
        await store.EnqueueAsync(job, T0);
        var leased = Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", ["default"], 1, TimeSpan.FromMinutes(1), T0)));
        var decision = new GovernanceRecord
        {
            RecordId = GovernanceRecordIds.Derive(job.JobId, GovernanceRecordKind.EffectDecision, leased.Attempt),
            Kind = GovernanceRecordKind.EffectDecision,
            ExecutionId = job.JobId,
            Attempt = leased.Attempt,
            Decision = GovernanceDecision.Allow,
            ControlEpoch = 0,
        };
        using var transaction = store.BeginTransaction();
        Assert.Equal(GovernanceWriteResult.Recorded, await store.RecordDecisionAsync(decision, T0, transaction));
        Assert.Equal(GovernanceWriteResult.Recorded, await store.RecordDecisionAsync(decision, T0));

        var afterExpiry = leased.LeaseExpiry!.Value + TimeSpan.FromSeconds(1);
        var retry = new RetryPolicy { MaxAttempts = 3, Backoff = _ => TimeSpan.Zero }.ToDisposition();
        Assert.Equal(1, await store.ExpireLeasesAsync(afterExpiry, 32, ["default"], retry));
        Assert.Single(await store.ClaimAsync(new ClaimRequest("w2", ["default"], 1, TimeSpan.FromMinutes(1), afterExpiry)));

        Assert.Throws<InvalidOperationException>(transaction.Commit);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWriteIntoACompletedTransaction_Throws_AndLeavesTheExportHorizonFree(bool committed)
    {
        var store = new InMemoryJobStore();
        var job = new NewJob(Guid.NewGuid(), "slot", "{}"u8.ToArray(), "default", T0);
        await store.EnqueueAsync(job, T0);
        var leased = Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", ["default"], 1, TimeSpan.FromMinutes(1), T0)));
        var decision = new GovernanceRecord
        {
            RecordId = GovernanceRecordIds.Derive(job.JobId, GovernanceRecordKind.EffectDecision, leased.Attempt),
            Kind = GovernanceRecordKind.EffectDecision,
            ExecutionId = job.JobId,
            Attempt = leased.Attempt,
            Decision = GovernanceDecision.Allow,
            ControlEpoch = 0,
        };
        var append = new GovernanceRecord { RecordId = Guid.NewGuid(), Kind = GovernanceRecordKind.GrantChange, ActorKind = GovernanceActorKind.Application, Actor = "alice" };
        var later = append with { RecordId = Guid.NewGuid() };
        var transaction = store.BeginTransaction();
        if (committed)
        {
            transaction.Commit();
        }
        else
        {
            transaction.Rollback();
        }

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await store.RecordDecisionAsync(decision, T0, transaction));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await store.AppendGovernanceRecordsAsync([append], T0, transaction));
        await store.AppendGovernanceRecordsAsync([later], T0);

        var claim = await store.ClaimGovernanceExportAsync(new GovernanceExportClaimRequest("siem", "w1", 10, TimeSpan.FromMinutes(1), T0));
        Assert.Equal(later.RecordId, Assert.Single(claim.Records).Record.RecordId);
    }

    [Fact]
    public void AHoldScope_RejectsAMissingValue_AlsoThroughWith()
    {
        var capability = new GovernanceHoldScope.Capability("refund");
        var runs = new GovernanceHoldScope.Runs(new RunAttribute("tenant", "acme"));

        Assert.ThrowsAny<ArgumentException>(() => new GovernanceHoldScope.Capability(""));
        Assert.ThrowsAny<ArgumentException>(() => capability with { Name = "" });
        Assert.ThrowsAny<ArgumentException>(() => capability with { Name = null! });
        Assert.ThrowsAny<ArgumentException>(() => new GovernanceHoldScope.Runs(null!));
        Assert.ThrowsAny<ArgumentException>(() => runs with { Attribute = null! });
    }

    [Fact]
    public async Task AHoldOfAScopeTheStoreDoesNotKnow_IsRejected_AndPlacesNothing()
    {
        var store = new InMemoryJobStore();
        var hold = new GovernanceHold { HoldId = Guid.NewGuid(), Scope = new Stranger(), Actor = "alice", Reason = "incident" };

        await Assert.ThrowsAnyAsync<ArgumentException>(async () => await store.PlaceGovernanceHoldAsync(hold, T0));

        Assert.Null(await store.GetGovernanceHoldAsync(hold.HoldId));
    }

    private sealed record Stranger : GovernanceHoldScope
    {
        public Stranger()
            : base((GovernanceHoldScope)null!)
        {
        }

        internal override bool Names(GovernanceRecord record, IReadOnlySet<RunAttribute> runAttributes) => true;
    }
}
