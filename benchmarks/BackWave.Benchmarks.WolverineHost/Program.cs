using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using BackWave.Benchmarks.Targets;
using BackWave.Benchmarks.Workload;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Wolverine;
using Wolverine.Postgresql;
using Wolverine.Runtime;
using Wolverine.Transports;

const string Schema = "wolverine";
const string TransportSchema = "wolverine_queues";

var dsn = Required(WolverineHostProtocol.ConnectionStringEnvVar);
var maxParallel = RequiredInt(WolverineHostProtocol.MaxParallelEnvVar);
var batchSize = RequiredInt(WolverineHostProtocol.BatchSizeEnvVar);
var listenerCount = RequiredInt(WolverineHostProtocol.ListenerCountEnvVar);
var pollingInterval = TimeSpan.FromMilliseconds(RequiredInt(WolverineHostProtocol.PollingMsEnvVar));
var notifications = RequiredInt(WolverineHostProtocol.NotificationsEnvVar) != 0;

var queueTable = $"\"{TransportSchema}\".\"wolverine_queue_{WorkloadSpec.BenchQueue}\"";
var scheduledTable = $"\"{TransportSchema}\".\"wolverine_queue_{WorkloadSpec.BenchQueue}_scheduled\"";
var drainPollInterval = TimeSpan.FromMilliseconds(10);
var completions = new CompletionLog();
var enqueueLatencies = new List<TimeSpan>();
var enqueuedAt = new ConcurrentDictionary<string, DateTimeOffset>();
var sequence = 0;
TimeSpan? producerElapsed = null;
IHost? host = null;
IListeningAgent? agent = null;
NpgsqlConnection? gateConnection = null;
NpgsqlTransaction? gate = null;

await using var dataSource = NpgsqlDataSource.Create(dsn);
var stdout = Console.Out;
Respond(new WolverineHostResponse(true));

string? line;
while ((line = await Console.In.ReadLineAsync().ConfigureAwait(false)) is not null)
{
    WolverineHostResponse response;
    try
    {
        var request = JsonSerializer.Deserialize<WolverineHostRequest>(line, WolverineHostProtocol.Json)
            ?? throw new InvalidOperationException("Empty request.");
        response = request.Op switch
        {
            WolverineHostProtocol.Setup => await SetupAsync().ConfigureAwait(false),
            WolverineHostProtocol.Reset => await ResetAsync().ConfigureAwait(false),
            WolverineHostProtocol.Preload => await PreloadAsync(Spec(request)).ConfigureAwait(false),
            WolverineHostProtocol.Start => await StartAsync().ConfigureAwait(false),
            WolverineHostProtocol.Execute => await ExecuteAsync(Spec(request)).ConfigureAwait(false),
            WolverineHostProtocol.Cooldown => await CooldownAsync().ConfigureAwait(false),
            WolverineHostProtocol.Samples => Samples(),
            _ => new WolverineHostResponse(false, $"Unknown op '{request.Op}'."),
        };
    }
    catch (Exception ex)
    {
        response = new WolverineHostResponse(false, ex.ToString());
    }

    Respond(response);
}

await CooldownAsync().ConfigureAwait(false);
if (host is not null)
{
    await host.StopAsync().ConfigureAwait(false);
    host.Dispose();
}

return 0;

static string Required(string name)
    => Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException($"{name} is not set.");

static int RequiredInt(string name)
    => int.Parse(Required(name), NumberStyles.Integer, CultureInfo.InvariantCulture);

static WorkloadSpec Spec(WolverineHostRequest request)
    => request.Spec ?? throw new InvalidOperationException($"'{request.Op}' needs a workload spec.");

void Respond(WolverineHostResponse response)
{
    stdout.Write(WolverineHostProtocol.ResponsePrefix);
    stdout.WriteLine(JsonSerializer.Serialize(response, WolverineHostProtocol.Json));
    stdout.Flush();
}

async Task<WolverineHostResponse> SetupAsync()
{
    // One host serves the whole cell. AutoProvision builds the envelope tables and the bench queue table when it
    // starts. The listening agent stops at once and starts again for each run, so the warmup run compiles the
    // generated handler code and warms the send path as the measured runs use them.
    // A cell that was stopped early can leave rows behind. Empty them before the host starts, because its listener
    // starts at once and would pull them into memory before the first reset.
    await using (var clean = dataSource.CreateCommand($$"""
        DO $do$
        DECLARE t text;
        BEGIN
            FOREACH t IN ARRAY ARRAY['{{queueTable}}', '{{scheduledTable}}',
                '"{{Schema}}".wolverine_incoming_envelopes', '"{{Schema}}".wolverine_outgoing_envelopes',
                '"{{Schema}}".wolverine_dead_letters']
            LOOP
                IF to_regclass(t) IS NOT NULL THEN EXECUTE 'TRUNCATE ' || t; END IF;
            END LOOP;
        END $do$
        """))
    {
        await clean.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    host = BuildHost();
    await host.StartAsync().ConfigureAwait(false);
    var runtime = host.Services.GetRequiredService<IWolverineRuntime>();
    agent = runtime.Endpoints.ActiveListeners().SingleOrDefault(a => a.Uri.ToString().Contains(WorkloadSpec.BenchQueue, StringComparison.Ordinal))
        ?? throw new InvalidOperationException("Wolverine started no listener for the bench queue.");
    await agent.StopAndDrainAsync().ConfigureAwait(false);

    await using var command = dataSource.CreateCommand("SHOW server_version");
    var version = await command.ExecuteScalarAsync().ConfigureAwait(false);
    return new WolverineHostResponse(true, ServerVersion: $"PostgreSQL {version}");
}

async Task<WolverineHostResponse> ResetAsync()
{
    enqueueLatencies.Clear();
    enqueuedAt.Clear();
    completions.Clear();
    producerElapsed = null;

    await using var command = dataSource.CreateCommand(
        $"TRUNCATE {queueTable}, {scheduledTable}, \"{Schema}\".wolverine_incoming_envelopes, " +
        $"\"{Schema}\".wolverine_outgoing_envelopes, \"{Schema}\".wolverine_dead_letters");
    await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    return new WolverineHostResponse(true);
}

async Task<WolverineHostResponse> PreloadAsync(WorkloadSpec spec)
{
    if (spec.Arrival == ArrivalMode.Drain)
    {
        await EnqueueAllAsync(spec, paceRatePerSecond: 0).ConfigureAwait(false);
        await WaitForOutboxAsync().ConfigureAwait(false);
    }

    return new WolverineHostResponse(true);
}

async Task<WolverineHostResponse> StartAsync()
{
    // With more than one listener, Wolverine starts them one by one, and the first ones pop messages before
    // StartAsync returns. A table lock that Execute releases holds every pop until the timed window opens, so the
    // listeners are already running at the start of the window, as for the other targets.
    gateConnection = await dataSource.OpenConnectionAsync().ConfigureAwait(false);
    gate = await gateConnection.BeginTransactionAsync().ConfigureAwait(false);
    await using (var command = new NpgsqlCommand($"LOCK TABLE {queueTable} IN EXCLUSIVE MODE", gateConnection, gate))
    {
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    await (agent ?? throw new InvalidOperationException("'setup' has not run.")).StartAsync().ConfigureAwait(false);
    return new WolverineHostResponse(true);
}

async Task<WolverineHostResponse> ExecuteAsync(WorkloadSpec spec)
{
    await ReleaseGateAsync().ConfigureAwait(false);
    if (spec.Arrival == ArrivalMode.Sustained)
    {
        await EnqueueAllAsync(spec, spec.SustainedRatePerSecond).ConfigureAwait(false);
    }

    await WaitForDrainAsync().ConfigureAwait(false);
    return new WolverineHostResponse(true);
}

async Task<WolverineHostResponse> CooldownAsync()
{
    await ReleaseGateAsync().ConfigureAwait(false);
    if (agent is not null)
    {
        await agent.StopAndDrainAsync().ConfigureAwait(false);
    }

    return new WolverineHostResponse(true);
}

WolverineHostResponse Samples()
{
    var completed = completions.CompletedAt;
    if (completed.Count != enqueuedAt.Count || completions.Executions != enqueuedAt.Count)
    {
        return new WolverineHostResponse(false,
            $"Wolverine drained {enqueuedAt.Count} sends with {completed.Count} distinct messages handled " +
            $"over {completions.Executions} handler runs.");
    }

    var endToEnd = new List<long>(enqueuedAt.Count);
    foreach (var (key, sentAt) in enqueuedAt)
    {
        endToEnd.Add((completed[key] - sentAt).Ticks);
    }

    var instants = completed.Values;
    return new WolverineHostResponse(true,
        EnqueueTicks: enqueueLatencies.Select(t => t.Ticks).ToArray(),
        EndToEndTicks: endToEnd.ToArray(),
        Executions: completions.Executions,
        FirstCompletionUtcTicks: instants.Min().UtcTicks,
        LastCompletionUtcTicks: instants.Max().UtcTicks,
        ProducerTicks: producerElapsed?.Ticks);
}

IHost BuildHost()
{
    var builder = Host.CreateApplicationBuilder();
    builder.Logging.ClearProviders();
    builder.Logging.SetMinimumLevel(LogLevel.Warning);
    builder.Services.AddSingleton(completions);

    builder.UseWolverine(opts =>
    {
        opts.ApplicationAssembly = typeof(WolverineBenchMessage).Assembly;
        var persistence = opts.UsePostgresqlPersistenceAndTransport(dsn, Schema, transportSchema: TransportSchema)
            .AutoProvision();
        if (notifications)
        {
            persistence.EnableQueueNotifications();
        }

        opts.PublishMessage<WolverineBenchMessage>().ToPostgresqlQueue(WorkloadSpec.BenchQueue);
        opts.ListenToPostgresqlQueue(WorkloadSpec.BenchQueue)
            .MaximumParallelMessages(maxParallel)
            .MaximumMessagesToReceive(batchSize)
            .ListenerCount(listenerCount)
            .PollingInterval(pollingInterval);
    });

    return builder.Build();
}

async Task EnqueueAllAsync(WorkloadSpec spec, double paceRatePerSecond)
{
    var bus = (host ?? throw new InvalidOperationException("'setup' has not run.")).Services.GetRequiredService<IMessageBus>();
    var latencies = await ParallelProducer.RunAsync(
        spec, paceRatePerSecond,
        async (job, token) =>
        {
            var key = Interlocked.Increment(ref sequence).ToString(CultureInfo.InvariantCulture);
            var calledAt = DateTimeOffset.UtcNow;
            await bus.SendAsync(new WolverineBenchMessage(key, job.Payload, job.DelayMs)).ConfigureAwait(false);
            enqueuedAt[key] = calledAt;
        },
        CancellationToken.None).ConfigureAwait(false);
    enqueueLatencies.AddRange(latencies);
    producerElapsed = ParallelProducer.LastElapsed;
}

async Task WaitForOutboxAsync()
{
    await using var command = dataSource.CreateCommand(
        $"SELECT EXISTS (SELECT 1 FROM \"{Schema}\".wolverine_outgoing_envelopes)");
    while (await command.ExecuteScalarAsync().ConfigureAwait(false) is true)
    {
        await Task.Delay(drainPollInterval).ConfigureAwait(false);
    }
}

async Task WaitForDrainAsync()
{
    await using var command = dataSource.CreateCommand(
        $"SELECT EXISTS (SELECT 1 FROM {queueTable}) " +
        $"OR EXISTS (SELECT 1 FROM \"{Schema}\".wolverine_outgoing_envelopes) " +
        $"OR EXISTS (SELECT 1 FROM \"{Schema}\".wolverine_incoming_envelopes WHERE status <> 'Handled')");
    while (await command.ExecuteScalarAsync().ConfigureAwait(false) is true)
    {
        await Task.Delay(drainPollInterval).ConfigureAwait(false);
    }
}

async Task ReleaseGateAsync()
{
    if (gate is not null)
    {
        await gate.CommitAsync().ConfigureAwait(false);
        await gate.DisposeAsync().ConfigureAwait(false);
        gate = null;
    }

    if (gateConnection is not null)
    {
        await gateConnection.DisposeAsync().ConfigureAwait(false);
        gateConnection = null;
    }
}
