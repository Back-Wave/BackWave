using BackWave.Storage;
using Npgsql;

namespace BackWave.Postgres.Tests;

/// <summary>
/// The Postgres agent controls beyond the Conformance clauses: concurrent applies of one id apply it once, a
/// job the store rejects in a caller's transaction takes back the whole control write and leaves the
/// transaction usable, the job of an apply or a lift sends its queue a wake-up hint with the commit, and a wake
/// that meets a lift in flight waits for it.
/// </summary>
[Collection("postgres")]
public sealed class PostgresAgentControlsTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ConcurrentAppliesOfOneId_ApplyItOnce_AndTheRestAreAlreadyPresent()
    {
        await using var store = await PostgresTestDatabase.CreateFreshStoreAsync();
        var control = Control();

        var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
            await store.ApplyControlAsync(control, null, T0))));

        Assert.Equal(1, results.Count(r => r == ControlApplyResult.Applied));
        Assert.Equal(15, results.Count(r => r == ControlApplyResult.AlreadyPresent));
        Assert.Equal(1, await store.ReadControlEpochAsync());
    }

    [Fact]
    public async Task ARejectedJobInACallersTransaction_Throws_AndTakesBackOnlyItsControlWrite()
    {
        await using var store = await PostgresTestDatabase.CreateFreshStoreAsync();
        var existing = Job("default");
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(existing, T0));
        var (rejected, kept) = (Control(), Control());
        await using var connection = await OpenAsync();
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await store.ApplyControlAsync(rejected, existing, T0, transaction));
            Assert.Equal(ControlApplyResult.Applied, await store.ApplyControlAsync(kept, null, T0, transaction));
            await transaction.CommitAsync();
        }

        Assert.Null(await store.GetControlAsync(rejected.ControlId));
        Assert.Equal(1, (await store.GetControlAsync(kept.ControlId))!.Epoch);
        Assert.Equal(1, await store.ReadControlEpochAsync());
    }

    [Fact]
    public async Task TheJobOfAnApplyAndALift_SendsItsQueueAHint_WithTheCommit()
    {
        await using var store = await PostgresTestDatabase.CreateFreshStoreAsync();
        var queue = $"controls-{Guid.NewGuid():N}";
        var control = Control();
        await using var listener = await HintListener.StartAsync();

        Assert.Equal(ControlApplyResult.Applied, await store.ApplyControlAsync(control, Job(queue), T0));
        Assert.Equal([queue], For(await listener.DrainAsync(), queue));

        await using var connection = await OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        Assert.Equal(ControlLiftResult.Lifted, await store.LiftControlAsync(control.ControlId, "bob", Job(queue), T0, transaction));
        Assert.Equal([queue], For(await listener.DrainAsync(), queue));
        await transaction.CommitAsync();
        Assert.Equal([queue, queue], For(await listener.DrainAsync(), queue));
    }

    [Fact]
    public async Task AWakeThatMeetsALiftInFlight_WaitsForTheLift_AndThenWakesNothing()
    {
        await using var store = await PostgresTestDatabase.CreateFreshStoreAsync();
        var drain = Control() with { Verb = ControlVerb.Drain };
        Assert.Equal(ControlApplyResult.Applied, await store.ApplyControlAsync(drain, null, T0));
        var waiting = Job("default") with { DueTime = T0.AddDays(30) };
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(waiting, T0));
        await using var connection = await OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        Assert.Equal(ControlLiftResult.Lifted, await store.LiftControlAsync(drain.ControlId, "bob", null, T0.AddSeconds(1), transaction));

        var wake = store.WakeWhileActiveAsync(drain.ControlId, waiting.JobId, "sweeper", T0.AddSeconds(2)).AsTask();
        Assert.NotSame(wake, await Task.WhenAny(wake, Task.Delay(TimeSpan.FromMilliseconds(500))));
        await transaction.CommitAsync();

        Assert.Equal(ControlWakeResult.ControlEnded, await wake);
        Assert.Equal(T0.AddDays(30), (await store.GetJobAsync(waiting.JobId))!.DueTime);
    }

    private static NewControl Control() => new()
    {
        ControlId = Guid.NewGuid(),
        ScopeKind = ControlScopeKind.Attribute,
        ScopeKey = "tenant",
        ScopeValue = "acme",
        Verb = ControlVerb.Disable,
        Actor = "alice",
        Reason = "incident",
    };

    private static NewJob Job(string queue) => new(Guid.NewGuid(), "controls-probe", "{}"u8.ToArray(), queue, T0);

    private static IReadOnlyList<string> For(IReadOnlyList<string> hints, string queue)
        => hints.Where(hint => hint == queue).ToArray();

    private static async Task<NpgsqlConnection> OpenAsync()
    {
        var connection = new NpgsqlConnection(PostgresTestDatabase.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }
}
