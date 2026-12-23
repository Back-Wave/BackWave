using BackWave.Storage;

namespace BackWave.Jobs;

/// <summary>
/// Registered by a package whose hosted service keeps rows in step with the store on a timer, such as the run summary
/// refresher of <c>UseAgents</c>. The deterministic harness runs no hosted service, so it binds the pass to its own
/// store and virtual clock once and runs it after each pump.
/// </summary>
/// <param name="Bind">Makes the pass over a store and a clock. The pass reads the time from that clock.</param>
internal sealed record HarnessPass(Func<IJobStore, TimeProvider, Func<CancellationToken, ValueTask>> Bind);
