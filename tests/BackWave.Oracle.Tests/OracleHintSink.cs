using System.Collections.Concurrent;
using BackWave.Storage;

namespace BackWave.Oracle.Tests;

/// <summary>
/// Records every hint the store's own DBMS_ALERT subscription delivers, in arrival order. A signal sent before the
/// waiter registers is lost, so StartAsync returns only once a probe hint has come through.
/// </summary>
internal sealed class OracleHintSink : IAsyncDisposable
{
    /// <summary>How long a "no hint" case waits for a hint that should not come.</summary>
    public static readonly TimeSpan QuietWindow = TimeSpan.FromSeconds(2);

    private readonly ConcurrentQueue<string> _hints = new();
    private IAsyncDisposable? _subscription;

    public static async Task<OracleHintSink> StartAsync(OracleJobStore store)
    {
        var sink = new OracleHintSink();
        sink._subscription = await store.SubscribeAsync(sink._hints.Enqueue);

        // A due enqueue on a probe queue signals; repeat it until the waiter is registered and sees one.
        var probeQueue = $"hint-probe-{Guid.NewGuid():N}";
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var now = DateTimeOffset.UtcNow;
            await store.EnqueueAsync(new NewJob(Guid.NewGuid(), "hint-probe", "{}"u8.ToArray(), probeQueue, now), now);
            for (var i = 0; i < 10; i++)
            {
                if (sink.For(probeQueue).Count > 0)
                {
                    return sink;
                }
                await Task.Delay(50);
            }
        }
        await sink.DisposeAsync();
        Assert.Fail("The DBMS_ALERT subscription never delivered the probe hint.");
        return sink;
    }

    public IReadOnlyList<string> For(string queue) => [.. _hints.Where(hint => hint == queue)];

    public async Task WaitForAsync(string queue, int count = 1)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
        while (For(queue).Count < count)
        {
            Assert.True(DateTimeOffset.UtcNow < deadline, $"Fewer than {count} wake hints reached {queue}.");
            await Task.Delay(25);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_subscription is not null)
        {
            await _subscription.DisposeAsync();
        }
    }
}
