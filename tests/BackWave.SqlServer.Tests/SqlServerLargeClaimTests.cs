using BackWave.Storage;

namespace BackWave.SqlServer.Tests;

/// <summary>
/// SQL Server accepts at most 2,100 parameters in one command. A claim larger than that must still
/// return every job with its tags, and one outcome batch of that size must still apply.
/// </summary>
[Collection("sqlserver")]
public sealed class SqlServerLargeClaimTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_claim_and_an_outcome_batch_past_the_parameter_limit_both_succeed()
    {
        const int batch = 2_200;
        await SqlServerTestDatabase.CreateFreshStoreAsync();
        var store = new SqlServerJobStore(new SqlServerStoreOptions
        {
            ConnectionString = SqlServerTestDatabase.ConnectionString,
            Bounds = new StoreBounds { MaxClaimBatch = batch },
        });
        await Parallel.ForEachAsync(Enumerable.Range(0, batch), new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (i, _) =>
        {
            var job = new NewJob(Guid.NewGuid(), "large-claim-job", "{}"u8.ToArray(), "default", T0)
            {
                Tags = JobTags.Empty.WithTag("index", i.ToString()),
            };
            Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(job, T0));
        });

        var claimed = await store.ClaimAsync(new ClaimRequest("w1", ["default"], batch, TimeSpan.FromMinutes(5), T0));

        Assert.Equal(batch, claimed.Count);
        Assert.All(claimed, job => Assert.Single(job.Tags));

        var results = await store.ReportOutcomesAsync(
            [.. claimed.Select(job => new OutcomeReport(job.JobId, "w1", job.Attempt, new JobOutcome.Success()))], T0);

        Assert.All(results, result => Assert.Equal(OutcomeResult.Applied, result.Result));
    }
}
