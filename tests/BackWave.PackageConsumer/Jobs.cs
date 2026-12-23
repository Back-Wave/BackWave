using BackWave.Jobs;

namespace BackWave.PackageConsumer;

[Job("package-check-ping")]
public sealed record Ping(string Id);

public sealed class PingHandler : IJobHandler<Ping>
{
    public Task HandleAsync(Ping job, JobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
}
