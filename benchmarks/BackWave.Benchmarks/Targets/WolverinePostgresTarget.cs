using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using BackWave.Benchmarks.Workload;
using Npgsql;

namespace BackWave.Benchmarks.Targets;

/// <summary>
/// The Wolverine settings one run uses, each overridable by a <c>BACKWAVE_WOLVERINE_*</c> variable. The defaults are the
/// settings that the battery uses: the best paced-50 latency of a grid over batch size, listener count, polling, and
/// notifications. Wolverine's own defaults (20 messages per poll, one listener, a 5 s poll) drain about 79 jobs/s.
/// </summary>
internal sealed record WolverineTuning(
    int MaximumParallelMessages,
    int MaximumMessagesToReceive,
    int ListenerCount,
    TimeSpan PollingInterval,
    bool QueueNotifications)
{
    public static WolverineTuning FromEnvironment(int workerCount) => new(
        MaximumParallelMessages: ReadInt(WolverineHostProtocol.MaxParallelEnvVar, workerCount),
        MaximumMessagesToReceive: ReadInt(WolverineHostProtocol.BatchSizeEnvVar, 1000),
        ListenerCount: ReadInt(WolverineHostProtocol.ListenerCountEnvVar, 4),
        PollingInterval: TimeSpan.FromMilliseconds(ReadInt(WolverineHostProtocol.PollingMsEnvVar, 25)),
        QueueNotifications: ReadInt(WolverineHostProtocol.NotificationsEnvVar, 1) != 0);

    private static int ReadInt(string name, int fallback)
        => int.TryParse(System.Environment.GetEnvironmentVariable(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : fallback;
}

/// <summary>
/// Wolverine's Postgres queue transport, behind the same fairness seam as the other competitors. Wolverine brings
/// its own JasperFx, Weasel, and Npgsql graph, so this target holds no Wolverine code itself: it spawns one
/// <c>BackWave.Benchmarks.WolverineHost</c> child per cell (staged next to this executable at build time) and
/// drives it over stdin/stdout. The parent keeps the parts that must be identical across targets: the connection
/// probe, the CPU delta around the timed window, and the sample hand-off.
/// </summary>
public sealed class WolverinePostgresTarget : IBenchmarkTarget
{
    /// <summary>Environment variable holding the Wolverine Postgres connection string (DSN).</summary>
    public const string ConnectionStringEnvVar = WolverineHostProtocol.ConnectionStringEnvVar;

    private const string WolverineVersion = "6.67.0";
    private const string Schema = "wolverine";
    private const string TransportSchema = "wolverine_queues";
    private const string HostDirectory = "wolverine-host";
    private const string HostAssembly = "BackWave.Benchmarks.WolverineHost.dll";
    private const string LogTag = "[wolverine-host]";

    private const string DefaultConnectionString =
        "Host=localhost;Port=5499;Username=backwave;Password=backwave;Database=wolverine_test";

    private readonly string _connectionString;
    private readonly WolverineTuning _tuning;
    private readonly TimeSpan _connectionSampleInterval = TimeSpan.FromMilliseconds(20);
    private readonly TimeSpan _readyTimeout = TimeSpan.FromMinutes(2);

    private NpgsqlDataSource? _dataSource;
    private Process? _child;
    private ResourceMetrics _lastResources = ResourceMetrics.None;

    /// <summary>Creates the target using the DSN from the environment, or the local docker-compose default.</summary>
    public WolverinePostgresTarget()
        : this(System.Environment.GetEnvironmentVariable(ConnectionStringEnvVar) ?? DefaultConnectionString)
    {
    }

    /// <summary>Creates the target against an explicit connection string.</summary>
    public WolverinePostgresTarget(string connectionString)
    {
        _connectionString = connectionString;
        _tuning = WolverineTuning.FromEnvironment(BackWaveTarget.WorkerOptions().PoolSize);
    }

    /// <inheritdoc/>
    public string Name => "Wolverine/Postgres";

    /// <inheritdoc/>
    public string Engine => "PostgreSQL";

    /// <inheritdoc/>
    public IReadOnlyDictionary<string, string> TuningDials => new Dictionary<string, string>
    {
        ["worker-pool-size"] = Invariant(_tuning.MaximumParallelMessages),
        ["db-connection-pool-size"] = "100 (ADO.NET default)",
        ["retry-policy"] = "none: the handler never throws and no error policy is configured",
        ["maximum-parallel-messages"] = $"{_tuning.MaximumParallelMessages} (Wolverine default: the core count)",
        ["maximum-messages-to-receive"] = $"{_tuning.MaximumMessagesToReceive} (messages per poll; Wolverine default 20)",
        ["listener-count"] = $"{_tuning.ListenerCount} (Wolverine default 1)",
        ["polling-interval"] = $"{_tuning.PollingInterval.TotalMilliseconds:0}ms (Wolverine default 5s, from DurabilitySettings.ScheduledJobPollingTime)",
        ["queue-notifications"] = _tuning.QueueNotifications
            ? "on: LISTEN/NOTIFY wakes an idle listener (one extra connection per process); Wolverine default off"
            : "off (Wolverine default)",
        ["send-mode"] = "durable outbox (the only durable send mode of a Postgres queue): SendAsync writes an outbox row, and a sending agent moves it to the queue table",
        ["endpoint-mode"] = "Durable (the Postgres queue default): a pop moves rows into the transactional inbox, and the inbox marks them Handled in batches",
        ["full-batch-pause"] = "after a full batch the listener waits 250 ms or a notification before it polls again (architectural)",
        ["window-gate"] = "Start holds an EXCLUSIVE lock on the queue table and Execute releases it, so no pop runs before the timed window opens (several listeners start one by one)",
        ["durability-mode"] = "Balanced (Wolverine default)",
        ["completion-timestamp"] = "stamped by the handler on return, before Wolverine marks the inbox row Handled",
        ["drain-detection"] = $"no row left in the {WorkloadSpec.BenchQueue} queue table, no outbox row, and no inbox row that is not Handled",
        ["schema"] = $"Wolverine {WolverineVersion} AutoProvision: envelope storage in schema \"{Schema}\", queue tables in \"{TransportSchema}\"",
        ["enqueue-shape"] = $"IMessageBus.SendAsync of one message per job, routed to the Postgres queue {WorkloadSpec.BenchQueue}",
        ["wolverine-version"] = WolverineVersion,
        ["process"] = "its own host process (BackWave.Benchmarks.WolverineHost) with one Wolverine host per cell; the listening agent stops after setup and starts again for each run, so warmup runs warm the JIT and compile the generated handler code",
    };

    /// <inheritdoc/>
    public async Task<string> SetupAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(HostPath))
        {
            throw new InvalidOperationException(
                $"The Wolverine host is missing at '{HostPath}'. Build benchmarks/BackWave.Benchmarks (it stages the host).");
        }

        PostgresDatabase.EnsureExists(_connectionString);
        _dataSource = NpgsqlDataSource.Create(_connectionString);
        await SpawnChildAsync(cancellationToken).ConfigureAwait(false);
        var response = await SendAsync(WolverineHostProtocol.Setup, null, cancellationToken).ConfigureAwait(false);
        return response.ServerVersion ?? throw new InvalidOperationException("The Wolverine host sent no server version.");
    }

    /// <inheritdoc/>
    public async Task ResetAsync(CancellationToken cancellationToken)
    {
        _lastResources = ResourceMetrics.None;
        await SendAsync(WolverineHostProtocol.Reset, null, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public Task PreloadAsync(WorkloadSpec spec, CancellationToken cancellationToken)
        => SendAsync(WolverineHostProtocol.Preload, spec, cancellationToken);

    /// <inheritdoc/>
    public Task WarmAsync(WorkloadSpec spec, CancellationToken cancellationToken)
        => SendAsync(WolverineHostProtocol.Start, null, cancellationToken);

    /// <inheritdoc/>
    public async Task ExecuteAsync(WorkloadSpec spec, CancellationToken cancellationToken)
    {
        var child = Child;
        child.Refresh();
        var cpuStart = child.TotalProcessorTime;
        var wall = Stopwatch.StartNew();

        using var samplerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var connectionSampler = SampleConnectionsAsync(samplerCts.Token);

        await SendAsync(WolverineHostProtocol.Execute, spec, cancellationToken).ConfigureAwait(false);

        wall.Stop();
        child.Refresh();
        var cpuSeconds = (child.TotalProcessorTime - cpuStart).TotalSeconds;
        samplerCts.Cancel();
        var peakConnections = await connectionSampler.ConfigureAwait(false);

        var wallSeconds = wall.Elapsed.TotalSeconds;
        var cpuPercent = wallSeconds > 0
            ? cpuSeconds / (wallSeconds * System.Environment.ProcessorCount) * 100d
            : 0d;

        _lastResources = new ResourceMetrics(peakConnections, cpuPercent, default);
    }

    /// <inheritdoc/>
    public async Task CooldownAsync(CancellationToken cancellationToken)
    {
        if (_child is not null)
        {
            await SendAsync(WolverineHostProtocol.Cooldown, null, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    public async Task<TargetSamples> CollectSamplesAsync(CancellationToken cancellationToken)
    {
        var response = await SendAsync(WolverineHostProtocol.Samples, null, cancellationToken).ConfigureAwait(false);
        var enqueue = (response.EnqueueTicks ?? []).Select(TimeSpan.FromTicks).ToArray();
        var endToEnd = (response.EndToEndTicks ?? []).Select(TimeSpan.FromTicks).ToArray();
        var work = new WorkEvidence(
            response.Executions,
            response.FirstCompletionUtcTicks is { } first ? new DateTimeOffset(first, TimeSpan.Zero) : null,
            response.LastCompletionUtcTicks is { } last ? new DateTimeOffset(last, TimeSpan.Zero) : null,
            response.ProducerTicks is { } producer ? TimeSpan.FromTicks(producer) : null);
        return new TargetSamples(enqueue, endToEnd, _lastResources, work);
    }

    /// <inheritdoc/>
    public Task TeardownAsync(CancellationToken cancellationToken) => TerminateChildAsync();

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await TerminateChildAsync().ConfigureAwait(false);
        if (_dataSource is not null)
        {
            await _dataSource.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static string HostPath => Path.Combine(AppContext.BaseDirectory, HostDirectory, HostAssembly);

    private Process Child => _child ?? throw new InvalidOperationException("SetupAsync has not run.");

    private NpgsqlDataSource DataSource => _dataSource ?? throw new InvalidOperationException("SetupAsync has not run.");

    private async Task SpawnChildAsync(CancellationToken cancellationToken)
    {
        var processPath = System.Environment.ProcessPath;
        var muxer = processPath is not null
            && string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase)
            ? processPath
            : "dotnet";

        var startInfo = new ProcessStartInfo
        {
            FileName = muxer,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add(HostPath);
        startInfo.Environment[WolverineHostProtocol.ConnectionStringEnvVar] = _connectionString;
        startInfo.Environment[WolverineHostProtocol.MaxParallelEnvVar] = Invariant(_tuning.MaximumParallelMessages);
        startInfo.Environment[WolverineHostProtocol.BatchSizeEnvVar] = Invariant(_tuning.MaximumMessagesToReceive);
        startInfo.Environment[WolverineHostProtocol.ListenerCountEnvVar] = Invariant(_tuning.ListenerCount);
        startInfo.Environment[WolverineHostProtocol.PollingMsEnvVar] = Invariant((int)_tuning.PollingInterval.TotalMilliseconds);
        startInfo.Environment[WolverineHostProtocol.NotificationsEnvVar] = _tuning.QueueNotifications ? "1" : "0";

        var child = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start the Wolverine host process.");
        _child = child;
        _ = ForwardStandardErrorAsync(child);

        using var readyCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        readyCts.CancelAfter(_readyTimeout);
        try
        {
            await ReadResponseAsync(child, readyCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The Wolverine host did not become ready within {_readyTimeout}.");
        }
    }

    private static string Invariant(int value) => value.ToString(CultureInfo.InvariantCulture);

    private async Task<WolverineHostResponse> SendAsync(string op, WorkloadSpec? spec, CancellationToken cancellationToken)
    {
        var child = Child;
        var request = new WolverineHostRequest(op, spec);
        await child.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request, WolverineHostProtocol.Json).AsMemory(), cancellationToken)
            .ConfigureAwait(false);
        await child.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
        return await ReadResponseAsync(child, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<WolverineHostResponse> ReadResponseAsync(Process child, CancellationToken cancellationToken)
    {
        while (true)
        {
            var line = await child.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                throw new InvalidOperationException(
                    $"The Wolverine host exited (code {(child.HasExited ? child.ExitCode : "?")}) before answering.");
            }

            if (!line.StartsWith(WolverineHostProtocol.ResponsePrefix, StringComparison.Ordinal))
            {
                Console.Error.WriteLine($"{LogTag} {line}");
                continue;
            }

            var response = JsonSerializer.Deserialize<WolverineHostResponse>(
                line.AsSpan(WolverineHostProtocol.ResponsePrefix.Length), WolverineHostProtocol.Json)
                ?? throw new InvalidOperationException("Empty response from the Wolverine host.");
            if (!response.Ok)
            {
                throw new InvalidOperationException($"The Wolverine host failed: {response.Error}");
            }

            return response;
        }
    }

    private static async Task ForwardStandardErrorAsync(Process child)
    {
        try
        {
            string? line;
            while ((line = await child.StandardError.ReadLineAsync().ConfigureAwait(false)) is not null)
            {
                Console.Error.WriteLine($"{LogTag} {line}");
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    private async Task TerminateChildAsync()
    {
        var child = _child;
        _child = null;
        if (child is null)
        {
            return;
        }

        try
        {
            child.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await child.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        child.Dispose();
    }

    private async Task<int> SampleConnectionsAsync(CancellationToken cancellationToken)
    {
        var peak = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using var command = DataSource.CreateCommand(
                    "SELECT count(*) FROM pg_stat_activity " +
                    "WHERE datname = current_database() AND pid <> pg_backend_pid()");
                var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                peak = Math.Max(peak, result is long count ? (int)count : 0);
                await Task.Delay(_connectionSampleInterval, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        return peak;
    }
}
