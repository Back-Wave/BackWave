using System.Threading.Channels;

namespace BackWave.Testing;

/// <summary>
/// The synchronization context the pump starts handlers under. Every continuation a handler awaits is
/// posted here and runs only when the pump drains it, so a handler that is able to finish (its gate was
/// released, its token was cancelled) finishes inside the next pump call instead of racing it on another
/// thread.
/// </summary>
internal sealed class HandlerSynchronizationContext : SynchronizationContext
{
    private readonly Channel<(SendOrPostCallback Callback, object? State)> _posted =
        Channel.CreateUnbounded<(SendOrPostCallback, object?)>();

    public override void Post(SendOrPostCallback d, object? state) => _posted.Writer.TryWrite((d, state));

    public override SynchronizationContext CreateCopy() => this;

    // Starts `start` under this context, so the continuations of its awaits post here.
    public Task<T> Start<T>(Func<Task<T>> start)
    {
        Task<T>? started = null;
        RunHere(_ => started = start(), null);
        return started!;
    }

    // Runs every posted continuation, including the ones those post in turn.
    public void RunPosted()
    {
        while (_posted.Reader.TryRead(out var posted))
        {
            RunHere(posted.Callback, posted.State);
        }
    }

    // Runs posted continuations until `task` completes.
    public async Task RunUntilCompletedAsync(Task task)
    {
        RunPosted();
        while (!task.IsCompleted)
        {
            await Task.WhenAny(task, _posted.Reader.WaitToReadAsync().AsTask()).ConfigureAwait(false);
            RunPosted();
        }
    }

    private void RunHere(SendOrPostCallback callback, object? state)
    {
        var previous = Current;
        SetSynchronizationContext(this);
        try
        {
            callback(state);
        }
        finally
        {
            SetSynchronizationContext(previous);
        }
    }
}
