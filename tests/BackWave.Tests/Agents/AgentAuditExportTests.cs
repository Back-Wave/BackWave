using System.Collections.Concurrent;
using BackWave.Operations;
using BackWave.Pro.Agents;
using BackWave.Storage;
using BackWave.Storage.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BackWave.Tests.Agents;

public sealed class AgentAuditExportTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Retention = TimeSpan.FromDays(400);
    private static readonly byte[] Detail = [0x7B, 0x7D];

    private static GovernanceRecord Record() => new()
    {
        RecordId = Guid.NewGuid(),
        Kind = GovernanceRecordKind.GrantChange,
        ActorKind = GovernanceActorKind.Application,
        Actor = "alice",
        Detail = Detail,
    };

    private static async Task<GovernanceRecord[]> AppendAsync(IGovernanceAuditStore store, int count)
    {
        var records = Enumerable.Range(0, count).Select(_ => Record()).ToArray();
        await store.AppendGovernanceRecordsAsync(records, T0);
        return records;
    }

    private static async Task WaitUntilAsync(Func<bool> done, string what)
    {
        for (var waited = TimeSpan.Zero; waited < TimeSpan.FromSeconds(20); waited += TimeSpan.FromMilliseconds(10))
        {
            if (done())
            {
                return;
            }
            await Task.Delay(10);
        }
        Assert.Fail($"Timed out waiting until {what}.");
    }

    [Fact]
    public async Task AnExporter_GetsEveryRecordOnce_InSequenceOrder_InBatches()
    {
        await using var host = new ExportHost(agents =>
        {
            agents.AuditExport.BatchSize = 7;
            agents.AddAuditExporter<SiemExporter>("siem");
        });
        var records = await AppendAsync(host.Store, 30);

        await host.StartAsync();
        await WaitUntilAsync(() => host.Siem.Exported.Count == 30, "the sink holds 30 records");

        Assert.Equal(records.Select(r => r.RecordId), host.Siem.Exported.Select(r => r.Record.RecordId));
        Assert.All(host.Siem.Batches, batch => Assert.InRange(batch.Count, 1, 7));
        var exporter = Assert.Single(await host.Operator.ListGovernanceExportersAsync());
        Assert.Equal(("siem", host.Siem.Exported.Last().Sequence), (exporter.ExporterId, exporter.Cursor));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnExporter_GetsTheProtectedDetail_OnlyWhenItsRegistrationOptsIn(bool includeDetail)
    {
        await using var host = new ExportHost(agents =>
        {
            agents.AddAuditExporter<SiemExporter>("siem", includeDetail);
            agents.AddAuditExporter<ArchiveExporter>("archive");
        });
        await AppendAsync(host.Store, 3);

        await host.StartAsync();
        await WaitUntilAsync(() => host.Siem.Exported.Count == 3 && host.Archive.Exported.Count == 3, "both sinks hold 3 records");

        Assert.All(host.Siem.Exported, row => Assert.Equal(includeDetail ? Detail : null, row.Record.Detail));
        Assert.All(host.Archive.Exported, row => Assert.Null(row.Record.Detail));
        Assert.All(await host.Store.ListGovernanceRecordsAsync(new GovernanceRecordQuery()), row => Assert.Equal(Detail, row.Record.Detail));
    }

    [Fact]
    public async Task ARecordHeldOpen_WhileALaterOneCommits_IsStillExported_AfterItCommits()
    {
        await using var host = new ExportHost(agents => agents.AddAuditExporter<SiemExporter>("siem"));
        await host.StartAsync();
        await WaitUntilAsync(() => host.Store.ListGovernanceExportersAsync().AsTask().Result.Count == 1, "the exporter registers");
        var held = Record();
        var later = Record();

        using (var transaction = host.Store.BeginTransaction())
        {
            await host.Store.AppendGovernanceRecordsAsync([held], T0, transaction);
            await host.Store.AppendGovernanceRecordsAsync([later], T0);
            await host.WaitForPollTurnsAsync(2);

            Assert.Empty(host.Siem.Exported);
            Assert.Equal(0, Assert.Single(await host.Store.ListGovernanceExportersAsync()).Cursor);
            transaction.Commit();
        }

        await WaitUntilAsync(() => host.Siem.Exported.Count == 2, "the sink holds both records");
        Assert.Equal([held.RecordId, later.RecordId], host.Siem.Exported.Select(r => r.Record.RecordId));
    }

    [Fact]
    public async Task AFailingSink_HoldsTheCursor_AndTheNextGoodBatchResumesFromIt()
    {
        await using var host = new ExportHost(agents =>
        {
            agents.AuditExport.BatchSize = 2;
            agents.AddAuditExporter<SiemExporter>("siem");
        });
        host.Siem.Fails = call => call <= 3;
        var records = await AppendAsync(host.Store, 3);

        await host.StartAsync();
        await WaitUntilAsync(() => host.Siem.Exported.Count == 3, "the sink holds 3 records");

        var firstBatch = new[] { records[0].RecordId, records[1].RecordId };
        Assert.All(host.Siem.Batches.Take(4), batch => Assert.Equal(firstBatch, batch.Select(r => r.Record.RecordId)));
        Assert.Equal(records.Select(r => r.RecordId), host.Siem.Exported.Select(r => r.Record.RecordId));
    }

    [Fact]
    public async Task ASinkThatHangsPastTheTimeout_IsSentTheSameBatchAgain_AndDoesNotHoldAnotherExporter()
    {
        await using var host = new ExportHost(agents =>
        {
            agents.AuditExport.Timeout = TimeSpan.FromMilliseconds(100);
            agents.AuditExport.LeaseDuration = TimeSpan.FromMilliseconds(500);
            agents.AddAuditExporter<SiemExporter>("siem").AddAuditExporter<ArchiveExporter>("archive");
        });
        host.Siem.Hangs = call => call == 1;
        host.Siem.HonorsItsToken = true;
        host.Archive.Hangs = _ => true;
        var records = await AppendAsync(host.Store, 2);

        await host.StartAsync();
        await WaitUntilAsync(() => host.Siem.Exported.Count == 2, "the sink holds 2 records");

        Assert.Equal(records.Select(r => r.RecordId), host.Siem.Exported.Select(r => r.Record.RecordId));
        Assert.Equal(records.Select(r => r.RecordId), host.Siem.Batches[0].Select(r => r.Record.RecordId));
        Assert.Empty(host.Archive.Exported);
    }

    [Fact]
    public async Task ASinkThatIgnoresItsTokenPastTheTimeout_IsNotSentAnotherBatch_UntilItReturns_SoItsLeaseLapses()
    {
        await using var host = new ExportHost(agents =>
        {
            agents.AuditExport.Timeout = TimeSpan.FromMilliseconds(50);
            agents.AuditExport.LeaseDuration = TimeSpan.FromMilliseconds(200);
            agents.AddAuditExporter<SiemExporter>("siem");
        });
        host.Siem.Hangs = call => call == 1;
        var records = await AppendAsync(host.Store, 2);

        await host.StartAsync();
        await WaitUntilAsync(() => host.Siem.Batches.Count == 1, "the sink takes its first batch");
        await WaitUntilAsync(
            () => host.Store.ListGovernanceExportersAsync().AsTask().Result.Single().LeaseExpiry <= DateTimeOffset.UtcNow, "the lease lapses");
        await host.WaitForPollTurnsAsync(2);

        Assert.Single(host.Siem.Batches);
        Assert.True(Assert.Single(await host.Store.ListGovernanceExportersAsync()).LeaseExpiry <= DateTimeOffset.UtcNow);
        host.Siem.Release();
        await WaitUntilAsync(() => host.Siem.Batches.Count == 2 && host.Siem.Exported.Count == 4, "the sink takes the same batch again");
        Assert.Equal(records.Select(r => r.RecordId), host.Siem.Batches[1].Select(r => r.Record.RecordId));
    }

    [Fact]
    public async Task ASinkThatStopsAtItsToken_IsLoggedAsATimeout_AndNotAsStillRunning()
    {
        await using var host = new ExportHost(agents =>
        {
            agents.AuditExport.Timeout = TimeSpan.FromMilliseconds(50);
            agents.AuditExport.LeaseDuration = TimeSpan.FromMilliseconds(200);
            agents.AuditExport.PollInterval = TimeSpan.FromSeconds(2);
            agents.AddAuditExporter<SiemExporter>("siem");
        });
        host.Siem.Hangs = call => call == 1;
        host.Siem.HonorsItsToken = true;
        await AppendAsync(host.Store, 2);

        await host.StartAsync();
        await WaitUntilAsync(() => host.Siem.Exported.Count == 2, "the sink takes the same batch again");

        Assert.Equal(LogLevel.Warning, Assert.Single(host.Logs.Records, log => log.EventId == 3121).Level);
        Assert.DoesNotContain(host.Logs.Records, log => log.EventId == 3122);
        Assert.DoesNotContain(host.Logs.Records, log => log.Message.Contains("has not returned", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ASinkThatIgnoresItsToken_IsLoggedAsNotReturned_OnceForItsSend()
    {
        await using var host = new ExportHost(agents =>
        {
            agents.AuditExport.Timeout = TimeSpan.FromMilliseconds(50);
            agents.AuditExport.LeaseDuration = TimeSpan.FromMilliseconds(200);
            agents.AddAuditExporter<SiemExporter>("siem");
        });
        host.Siem.Hangs = call => call == 1;
        await AppendAsync(host.Store, 2);

        await host.StartAsync();
        await WaitUntilAsync(() => host.Logs.Records.Any(log => log.EventId == 3122), "the pump finds the send still running");
        await host.WaitForPollTurnsAsync(3);
        host.Siem.Release();
        await WaitUntilAsync(() => host.Siem.Exported.Count == 4, "the sink takes the same batch again");

        Assert.Equal(LogLevel.Warning, Assert.Single(host.Logs.Records, log => log.EventId == 3121).Level);
        var stillRunning = Assert.Single(host.Logs.Records, log => log.EventId == 3122);
        Assert.Equal(LogLevel.Error, stillRunning.Level);
        Assert.Contains($"has not returned {PollCountingClock.PollInterval} after its cancellation token was cancelled", stillRunning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("ignores", stillRunning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASinkWhoseConstructorRunsPastTheTimeout_IsStillHandedItsCancelledToken()
    {
        await using var host = new ExportHost(agents =>
        {
            agents.AuditExport.Timeout = TimeSpan.FromMilliseconds(50);
            agents.AddAuditExporter<SlowExporter>("siem");
        });
        await AppendAsync(host.Store, 1);

        await host.StartAsync();
        await WaitUntilAsync(() => host.Logs.Records.Any(log => log.EventId == 3121), "the send times out");
        host.Siem.Release();
        await WaitUntilAsync(() => host.Siem.Exported.Count >= 1, "the sink holds the record");

        Assert.True(host.Siem.TokensCancelledOnArrival.First());
    }

    [Fact]
    public async Task AnAbandonedSendThatFailsAfterTheHostStops_IsStillLogged()
    {
        var host = new ExportHost(agents =>
        {
            agents.AuditExport.Timeout = TimeSpan.FromMinutes(1);
            agents.AuditExport.LeaseDuration = TimeSpan.FromMinutes(2);
            agents.AddAuditExporter<SiemExporter>("siem");
        });
        await using (host)
        {
            host.Siem.Hangs = _ => true;
            host.Siem.Fails = _ => true;
            await AppendAsync(host.Store, 1);
            await host.StartAsync();
            await WaitUntilAsync(() => host.Siem.Batches.Count == 1, "the sink takes its batch");

            await host.StopAsync();
            host.Siem.Release();

            await WaitUntilAsync(() => host.Logs.Records.Any(log => log.EventId == 3120), "the failed send is logged");
        }
    }

    [Fact]
    public async Task EachBatch_ResolvesTheExporterInANewScope()
    {
        await using var host = new ExportHost(agents =>
        {
            agents.AuditExport.BatchSize = 1;
            agents.AddAuditExporter<SiemExporter>("siem");
        });
        await AppendAsync(host.Store, 3);

        await host.StartAsync();
        await WaitUntilAsync(() => host.Siem.Exported.Count == 3, "the sink holds 3 records");

        Assert.Equal(3, host.Siem.Instances.Distinct().Count());
    }

    [Fact]
    public async Task ThePurge_StopsAtTheLowestExporterCursor_UntilTheOperatorRemovesTheExporter()
    {
        var records = Array.Empty<GovernanceRecord>();
        await using var host = new ExportHost(agents =>
        {
            agents.AuditExport.BatchSize = 2;
            agents.AddAuditExporter<SiemExporter>("siem").AddAuditExporter<ArchiveExporter>("archive");
        });
        host.Siem.Fails = call => call > 1;
        records = await AppendAsync(host.Store, 5);
        await host.StartAsync();
        await WaitUntilAsync(() => host.Archive.Exported.Count == 5 && host.Siem.Batches.Count > 1, "archive exports all and siem fails its second batch");
        await host.StopAsync();
        async Task<IEnumerable<Guid>> RemainingAsync()
            => (await host.Store.ListGovernanceRecordsAsync(new GovernanceRecordQuery())).Select(r => r.Record.RecordId);

        await AgentGovernance.PurgeAsync(host.Store, T0 + Retention + TimeSpan.FromDays(1), Retention, CancellationToken.None);
        Assert.Equal(records.Skip(2).Select(r => r.RecordId), await RemainingAsync());

        Assert.True(await host.Operator.RemoveGovernanceExporterAsync("siem", "dave"));
        await AgentGovernance.PurgeAsync(host.Store, T0 + Retention + TimeSpan.FromDays(1), Retention, CancellationToken.None);
        Assert.Empty(await RemainingAsync());
        Assert.Equal("archive", Assert.Single(await host.Operator.ListGovernanceExportersAsync()).ExporterId);
    }

    [Fact]
    public async Task RemovingAnExporter_AsksItsOwnGate_AndAnUnsetGateDenies()
    {
        var asked = new List<AgentOperatorRequest>();
        await using var denied = new ExportHost(agents => agents.AddAuditExporter<SiemExporter>("siem"), gates: _ => { });
        await using var allowed = new ExportHost(
            agents => agents.AddAuditExporter<SiemExporter>("siem"),
            gates: gates => gates.AuthorizeRemoveExporter = (request, _) =>
            {
                asked.Add(request);
                return ValueTask.FromResult(true);
            });
        await denied.Store.ClaimGovernanceExportAsync(new GovernanceExportClaimRequest("siem", "w1", 1, TimeSpan.FromMinutes(1), T0));

        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await denied.Operator.RemoveGovernanceExporterAsync("siem", "dave"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await denied.Operator.ListGovernanceExportersAsync());
        Assert.Single(await denied.Store.ListGovernanceExportersAsync());

        Assert.False(await allowed.Operator.RemoveGovernanceExporterAsync("siem", "dave"));
        Assert.Equal(new AgentOperatorRequest.RemoveExporter("siem", "dave"), Assert.Single(asked));
    }

    [Fact]
    public void AddAuditExporter_RefusesADuplicateId_AndALeaseNoLongerThanTheTimeout()
    {
        Assert.Throws<ArgumentException>(() => new ServiceCollection().UseAgents(agents =>
            agents.AddAuditExporter<SiemExporter>("siem").AddAuditExporter<ArchiveExporter>("siem")));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ServiceCollection().UseAgents(agents =>
        {
            agents.AuditExport.LeaseDuration = agents.AuditExport.Timeout;
            agents.AddAuditExporter<SiemExporter>("siem");
        }));
    }

    [Theory]
    [InlineData(nameof(GovernanceExportOptions.PollInterval))]
    [InlineData(nameof(GovernanceExportOptions.Timeout))]
    [InlineData(nameof(GovernanceExportOptions.LeaseDuration))]
    public void AnExportOptionOverItsCeiling_IsRejected(string option)
    {
        var error = Assert.Throws<ArgumentOutOfRangeException>(() => new ServiceCollection().UseAgents(agents =>
        {
            var export = agents.AuditExport;
            switch (option)
            {
                case nameof(GovernanceExportOptions.PollInterval):
                    export.PollInterval = TimeSpan.FromDays(50);
                    break;
                case nameof(GovernanceExportOptions.Timeout):
                    export.Timeout = TimeSpan.FromHours(1) + TimeSpan.FromTicks(1);
                    export.LeaseDuration = TimeSpan.FromHours(2);
                    break;
                default:
                    export.LeaseDuration = TimeSpan.MaxValue;
                    break;
            }
            agents.AddAuditExporter<SiemExporter>("siem");
        }));

        Assert.Equal(option, error.ParamName);
    }

    [Fact]
    public void ExportOptionsAtTheirCeilings_AreAccepted()
        => new ServiceCollection().UseAgents(agents =>
        {
            agents.AuditExport.PollInterval = GovernanceExportOptions.MaxPollInterval;
            agents.AuditExport.Timeout = GovernanceExportOptions.MaxTimeout;
            agents.AuditExport.LeaseDuration = GovernanceExportOptions.MaxLeaseDuration;
            agents.AddAuditExporter<SiemExporter>("siem");
        });

    private static void AllowEverything(AgentControlGates gates)
    {
        AgentTestHost.AllowEverything(gates);
        gates.AuthorizeRemoveExporter = (_, _) => ValueTask.FromResult(true);
    }

    /// <summary>A host with UseAgents on an In-Memory store, its export pump polling every 20 ms on a clock that counts its poll turns.</summary>
    private sealed class ExportHost : IAsyncDisposable
    {
        private readonly ServiceProvider _services;
        private readonly PollCountingClock _clock = new();
        private List<IHostedService> _started = [];

        public ExportHost(Action<AgentsBuilder> configure, Action<AgentControlGates>? gates = null)
        {
            var services = new ServiceCollection()
                .AddSingleton<ILoggerFactory>(new CapturingLoggerFactory(Logs))
                .AddSingleton(typeof(ILogger<>), typeof(Logger<>))
                .AddSingleton<IJobStore>(Store)
                .AddSingleton<TimeProvider>(_clock)
                .AddKeyedSingleton<Sink>("siem")
                .AddKeyedSingleton<Sink>("archive");
            services.UseAgents(agents =>
            {
                agents.AuditExport.PollInterval = PollCountingClock.PollInterval;
                (gates ?? AllowEverything)(agents.Controls);
                configure(agents);
            });
            _services = services.BuildServiceProvider();
        }

        public InMemoryJobStore Store { get; } = new();

        public LogCapture Logs { get; } = new();

        public Sink Siem => _services.GetRequiredKeyedService<Sink>("siem");

        public Sink Archive => _services.GetRequiredKeyedService<Sink>("archive");

        public AgentOperator Operator => new BackWaveOperator(Store).Agents(_services);

        /// <summary>Waits until the pump starts that many more poll waits, so at least one claim ran wholly after the call.</summary>
        public Task WaitForPollTurnsAsync(int turns)
        {
            var target = _clock.PollTurns + turns;
            return WaitUntilAsync(() => _clock.PollTurns >= target, $"the pump polls {turns} more times");
        }

        public async Task StartAsync()
        {
            _started = [.. _services.GetServices<IHostedService>().OfType<BackgroundService>()];
            foreach (var service in _started)
            {
                await service.StartAsync(CancellationToken.None);
            }
        }

        public async Task StopAsync()
        {
            foreach (var service in _started)
            {
                await service.StopAsync(CancellationToken.None);
            }
            _started = [];
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync();
            Siem.Release();
            Archive.Release();
            await _services.DisposeAsync();
        }
    }

    /// <summary>The system clock, counting each poll wait the export pump starts.</summary>
    private sealed class PollCountingClock : TimeProvider
    {
        public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(20);
        private int _pollTurns;

        public int PollTurns => Volatile.Read(ref _pollTurns);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime == PollInterval)
            {
                Interlocked.Increment(ref _pollTurns);
            }
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }

    /// <summary>What one exporter's sink received: every batch sent, and the records of the batches it took.</summary>
    internal sealed class Sink
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;

        public Func<int, bool> Fails { get; set; } = _ => false;

        public Func<int, bool> Hangs { get; set; } = _ => false;

        /// <summary>Whether a hung batch ends when its token is cancelled. By default it ignores the token.</summary>
        public bool HonorsItsToken { get; set; }

        /// <summary>For each call, whether its token was already cancelled when the sink got it.</summary>
        public ConcurrentQueue<bool> TokensCancelledOnArrival { get; } = [];

        public List<IReadOnlyList<GovernanceRecordRow>> Batches { get; } = [];

        public ConcurrentQueue<GovernanceRecordRow> Exported { get; } = [];

        public ConcurrentQueue<object> Instances { get; } = [];

        public async ValueTask TakeAsync(object instance, IReadOnlyList<GovernanceRecordRow> records, CancellationToken cancellationToken)
        {
            TokensCancelledOnArrival.Enqueue(cancellationToken.IsCancellationRequested);
            var call = Interlocked.Increment(ref _calls);
            lock (Batches)
            {
                Batches.Add(records);
            }
            Instances.Enqueue(instance);
            if (Hangs(call))
            {
                await (HonorsItsToken ? _released.Task.WaitAsync(cancellationToken) : _released.Task);
            }
            if (Fails(call))
            {
                throw new InvalidOperationException("The sink is down.");
            }
            foreach (var record in records)
            {
                Exported.Enqueue(record);
            }
        }

        /// <summary>Ends every hung batch, which ignored its cancellation token.</summary>
        public void Release() => _released.TrySetResult();

        public void WaitUntilReleased() => _released.Task.Wait();
    }

    internal sealed class SiemExporter([FromKeyedServices("siem")] Sink sink) : IGovernanceAuditExporter
    {
        public ValueTask ExportAsync(IReadOnlyList<GovernanceRecordRow> records, CancellationToken cancellationToken) => sink.TakeAsync(this, records, cancellationToken);
    }

    /// <summary>A siem sink that takes until the test releases it to build, so its send outlives the timeout.</summary>
    internal sealed class SlowExporter : IGovernanceAuditExporter
    {
        private readonly Sink _sink;

        public SlowExporter([FromKeyedServices("siem")] Sink sink)
        {
            _sink = sink;
            sink.WaitUntilReleased();
        }

        public ValueTask ExportAsync(IReadOnlyList<GovernanceRecordRow> records, CancellationToken cancellationToken)
            => _sink.TakeAsync(this, records, cancellationToken);
    }

    internal sealed class ArchiveExporter([FromKeyedServices("archive")] Sink sink) : IGovernanceAuditExporter
    {
        public ValueTask ExportAsync(IReadOnlyList<GovernanceRecordRow> records, CancellationToken cancellationToken) => sink.TakeAsync(this, records, cancellationToken);
    }
}
