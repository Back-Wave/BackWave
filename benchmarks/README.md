# Benchmark harness

`BackWave.Benchmarks` is a console app that runs a job stream through a real scheduler against a real
database and writes one JSON result. It measures throughput, enqueue latency, end-to-end latency, peak
database connections, and CPU. It is not a test, and `dotnet test` never runs it.

Local runs on a laptop are indicative only. A publishable number comes only from `--mode official` on the
pinned native x86-64 instance in [cloud/aws-official-run.md](cloud/aws-official-run.md).

## Targets

Every Postgres target uses its own database on the `postgres` service of the repository's
`docker-compose.yml` (port 5499). The harness creates the database when it is missing. Set the environment
variable to use another server.

| `--target` | System | DSN variable | Default database |
|---|---|---|---|
| `postgres` | BackWave | `BACKWAVE_POSTGRES_DSN` | `backwave_test` |
| `sqlserver` | BackWave | `BACKWAVE_SQLSERVER_DSN` | |
| `oracle` | BackWave | `BACKWAVE_ORACLE_DSN` | |
| `hangfire-postgres` | Hangfire 1.8.25, Hangfire.PostgreSql 1.21.1 | `BACKWAVE_HANGFIRE_POSTGRES_DSN` | `hangfire_test` |
| `hangfire-sqlserver` | Hangfire 1.8.25 | `BACKWAVE_HANGFIRE_SQLSERVER_DSN` | |
| `quartz-postgres` | Quartz.NET 4.7.3, ADO.NET job store, clustered | `BACKWAVE_QUARTZ_POSTGRES_DSN` | `quartz_test` |
| `tickerq-postgres` | TickerQ 10.4.0 | `BACKWAVE_TICKERQ_POSTGRES_DSN` | `tickerq_test` |
| `jobmaster-postgres` | JobMaster 0.0.11-alpha | `BACKWAVE_JOBMASTER_POSTGRES_DSN` | `jobmaster_test` |
| `masstransit-postgres` | MassTransit 8.5.12, SQL transport | `BACKWAVE_MASSTRANSIT_POSTGRES_DSN` | `masstransit_test` |
| `acta-postgres` | Acta 1.0.0-rc.15 (release candidate) | `BACKWAVE_ACTA_POSTGRES_DSN` | `acta_test` |
| `wolverine-postgres` | Wolverine 6.67.0, Postgres queue transport | `BACKWAVE_WOLVERINE_POSTGRES_DSN` | `wolverine_test` |

TickerQ, JobMaster, MassTransit, Acta, and Wolverine run in their own host processes, `BackWave.Benchmarks.TickerQHost`,
`BackWave.Benchmarks.JobMasterHost`, `BackWave.Benchmarks.MassTransitHost`, `BackWave.Benchmarks.ActaHost`, and
`BackWave.Benchmarks.WolverineHost`,
so that their package graphs stay apart from the harness. For example, the MassTransit SQL transport needs
Dapper 2.1.89 or later, and Hangfire.PostgreSql in the harness runs on Dapper 2.0.123. Acta.Postgres needs
Npgsql 10.0.3 or later, and the harness runs Npgsql 9.0.3. A build of the harness also builds the five hosts
and copies them next to it. The harness talks to each host over stdin and stdout.

TickerQ and JobMaster get a fresh host process for each run, so their JIT and EF Core query caches are cold
in every measured run. Warmup runs do not warm them. MassTransit and Acta get one host process for each cell,
and a fresh bus or worker host for each run, so their warmup runs warm the JIT, as for the in-process targets.

TickerQ stays on 10.4.0. Version 10.5.0 and later refuse to run jobs without a license certificate.

MassTransit stays on 8.5.12, the last Apache-2.0 release. Version 9 is a commercial product. Without a license
key, 9.3.0 fails at bus start with `ConfigurationException: License must be specified`.

MassTransit is a message bus, not a job scheduler. The target sends one message to one queue for each job, and
one consumer handles it. Messages are durable rows in Postgres. The consumer's concurrent message limit and
the transport's connection limit are both set to the slot count. The connection limit default is 10, which
would leave most consumers waiting for a connection to acknowledge a message. Sends take permits from the same
limit. The prefetch is 1.2 times the limit, the value MassTransit derives when an endpoint definition sets
only the limit. The default for an endpoint configured by hand, two per core and at least 16, is less than the
slot count on hosts with more than 4 cores. The other settings are MassTransit defaults: a 1 s polling
fallback behind LISTEN/NOTIFY, a 1 min lock, and no retry.

Acta runs on 1.0.0-rc.15, a release candidate. Acta has no stable release yet. Acta and Acta.Postgres are
Apache-2.0, and no code in them checks a license key. The Acta host pins Npgsql 10.0.3, the floor that
Acta.Postgres states and the driver major that Acta certifies.

Acta runs one worker, one `Run` of one namespace, in one process. Its `MaxConcurrentExecutors` is set to the
slot count. Acta's default, four per core between 8 and 64, gives the same value on hosts with up to 16
cores. Every other setting is the Acta default: a 1 s safety poll, a 45 s heartbeat, the in-process wake-up,
`Audit` event recording, system jobs and crash recovery on, 15 attempts, and the reflection-based JSON input
format. The handler never throws, so no retry runs. Before each run the host drops the `acta` schema and
provisions it again through Acta's own migrations: it starts and stops a worker host with `MigrateOnStartup`,
as Acta's own Verify tool does. The measured worker host then starts with `MigrateOnStartup` off. Each enqueue
is one `IJobs.EnqueueAsync` call, one job and one transaction. A drain run enqueues the whole stream through
an enqueue-only host before the worker starts. A sustained run enqueues through the worker host's own `IJobs`,
because Acta's default wake-up reaches only workers in the same host. Across processes a worker learns of new
work from its 1 s safety poll. A run ends when no job of the bench definition is Ready, Suspended, or
Executing. The host then fails the cell unless every enqueued job completed in exactly one handler run, and
Acta's own tables hold exactly the enqueued bench jobs, all Succeeded, each with `execution_number` 1. The
rows of the `sys.alerts` and `sys.retention` system jobs never count. Acta's operator guide recommends a
larger `max_wal_size` and `checkpoint_timeout` for sustained load. The battery runs every system on the same
stock `postgres:17-alpine` server, so Acta runs on the server defaults, as every other system does.

## Run one cell

```sh
docker compose up -d --wait postgres
dotnet run -c Release --project benchmarks/BackWave.Benchmarks -- \
	--target quartz-postgres --mode local --arrival drain --delay-ms 0 --jobs 20000
```

The usage comment at the top of [BackWave.Benchmarks/Program.cs](BackWave.Benchmarks/Program.cs) lists
every option.

Every system gets BackWave's default pool of run slots: four per core, at least 8. That is 40 on a
10-core host. JobMaster rounds its slots up to a multiple of 5, so it gets more on some hosts, for example
50 against 48 on 12 cores. End-to-end latency starts at the enqueue call, for every system. It stops at the
completion instant the system records: the handler's return for TickerQ, Quartz.NET, MassTransit, and Acta, the success state
for Hangfire and JobMaster, and the batched outcome write for BackWave, which comes later than the handler's
return. After each run, a work audit checks three things:

- The number of succeeded jobs equals the number of enqueued jobs.
- Each handler ran exactly once.
- The first and the last completion are inside the timed window.

The harness prints the audit and records it in the result JSON. A failed audit makes the result
unpublishable. The Quartz.NET, TickerQ, MassTransit, and Acta targets stop the cell instead when they see lost
or duplicated work.

## Run the blog battery

[blog/run-blog.sh](blog/run-blog.sh) runs the local comparison: BackWave in two shapes, Hangfire,
Quartz.NET, TickerQ, JobMaster, MassTransit, and Acta, all on one Postgres server. The script header
describes the workloads and the fairness controls. The script uses `top` and `sysctl` from macOS.

```sh
docker compose up -d --wait postgres
OUT_DIR=benchmarks/results/my-run ROUNDS=5 bash benchmarks/blog/run-blog.sh
```

The script skips cells that already have a result, so you can stop it and start it again. A cell that fails
leaves a `.failed` marker next to its log, and a restart skips it too. Set `RETRY_FAILED=1` to run the
marked cells again. At the end,
[blog/summarize.py](blog/summarize.py) writes `summary.md` into `OUT_DIR`, with the median and range of each
cell across rounds. It leaves out a round that failed, whose audit failed, or that ran with a
diagnostic variable engaged, and says so next to the system name. A paced round counts as carried when the
producers delivered 98% of the offered rate and the system completed jobs at 98% of it too, not counting one
median end-to-end latency at the end of the window. `benchmarks/results/` is in `.gitignore`.

Wolverine runs on 6.67.0 (WolverineFx, MIT) with its Postgres queue transport. Wolverine is a message bus with
a durable inbox and outbox, not a job scheduler. The target sends one message to one queue for each job, and one
static handler handles it. A Postgres queue has no inline send mode, so each `IMessageBus.SendAsync` writes an
outbox row, and a sending agent moves it to the queue table. The listener endpoint is Durable, the Postgres queue
default: a poll moves rows into the inbox, and Wolverine marks them Handled in batches. The host compiles the
handler at runtime through `WolverineFx.RuntimeCompilation`.

Wolverine's defaults drain about 79 jobs/s: a listener takes 20 messages per poll, then waits 250 ms after a full
batch. So the target sets four listener values. A grid over batch size, listener count, polling, and notifications
picked them: 1,000 messages per poll, 4 listeners, a 25 ms poll, and LISTEN/NOTIFY on. These settings gave the best
paced-50 latency. A 5 s poll did not raise the drain throughput, and it raised the paced latency to seconds. All
listeners share one receiver, so `MaximumParallelMessages`, set to the slot count, caps the whole endpoint. Every
other setting is the Wolverine default. The host builds one Wolverine host for each cell. Before the timed window
opens, it holds an EXCLUSIVE lock on the queue table, so no poll takes a message early. A run ends when the queue
table and the outbox are empty and every inbox row is Handled.

## Tuning and diagnostic variables

Every variable is optional. The default is the setting that the battery uses. A diagnostic variable is
recorded in the result's `DiagnosticKnobs` and makes the result unpublishable.

| Variable | Default | Effect |
|---|---|---|
| `BACKWAVE_BENCH_HANGFIRE_POLL_MS` | `200` | Hangfire `QueuePollInterval` |
| `BACKWAVE_BENCH_HANGFIRE_LONG_POLLING` | off | `1` turns on Hangfire.PostgreSql long polling |
| `BACKWAVE_QUARTZ_CLUSTERED` | `true` | Quartz clustered job store. `false` is diagnostic, because the store is then not safe across nodes |
| `BACKWAVE_QUARTZ_MAX_BATCH_SIZE` | slot count | Quartz `MaxBatchSize` |
| `BACKWAVE_QUARTZ_IDLE_WAIT_MS` | `1000` | Quartz `IdleWaitTime` |
| `BACKWAVE_QUARTZ_FIRE_AHEAD_MS` | `0` | Quartz batch trigger acquisition fire-ahead window |
| `BACKWAVE_QUARTZ_ACQUIRE_WITHIN_LOCK` | `false` | Quartz `AcquireTriggersWithinLock` |
| `BACKWAVE_QUARTZ_LOCK_ON_INSERT` | `false` | Quartz `LockOnInsert` |
| `BACKWAVE_QUARTZ_LOCK_FREE_FIRING` | `true` | Quartz lock-free firing rounds |
| `BACKWAVE_QUARTZ_ENQUEUE_SHAPE` | `one-off` | `job-per-enqueue` stores one job and one trigger per enqueue |
| `BACKWAVE_TICKERQ_MAX_CONCURRENCY` | slot count | TickerQ concurrency per function |
| `BACKWAVE_TICKERQ_FALLBACK_MS` | `10` | TickerQ fallback scan period |
| `BACKWAVE_TICKERQ_MIN_POLL_MS` | `0` | TickerQ minimum scheduler wait |
| `BACKWAVE_JOBMASTER_BUCKETS` | `1` | JobMaster bucket count |
| `BACKWAVE_JOBMASTER_PARALLELISM_FACTOR` | slot count / 5, rounded up | JobMaster run slots per bucket, divided by 5 |
| `BACKWAVE_JOBMASTER_BUCKET_BUFFER` | `1000` | Jobs JobMaster takes into memory per bucket on each 3 s tick |
| `BACKWAVE_MASSTRANSIT_CONCURRENT_MESSAGE_LIMIT` | slot count | MassTransit endpoint `ConcurrentMessageLimit` |
| `BACKWAVE_MASSTRANSIT_PREFETCH_COUNT` | limit x 1.2 | MassTransit endpoint `PrefetchCount` |
| `BACKWAVE_MASSTRANSIT_POLLING_MS` | `1000` | MassTransit SQL endpoint `PollingInterval` |
| `BACKWAVE_MASSTRANSIT_CONNECTION_LIMIT` | slot count | MassTransit SQL transport `ConnectionLimit` |
| `BACKWAVE_ACTA_MAX_CONCURRENT_EXECUTORS` | slot count | Acta worker `MaxConcurrentExecutors` |
| `BACKWAVE_WOLVERINE_MAX_PARALLEL` | slot count | Wolverine listener `MaximumParallelMessages` |
| `BACKWAVE_WOLVERINE_BATCH` | `1000` | Wolverine listener `MaximumMessagesToReceive` |
| `BACKWAVE_WOLVERINE_LISTENERS` | `4` | Wolverine listener `ListenerCount` |
| `BACKWAVE_WOLVERINE_POLLING_MS` | `25` | Wolverine listener `PollingInterval` |
| `BACKWAVE_WOLVERINE_NOTIFICATIONS` | `1` | `0` turns off Wolverine `EnableQueueNotifications` (LISTEN/NOTIFY) |
| `BACKWAVE_BENCH_DB_TRACE` | off | A file path. Writes one CSV row for each Npgsql and BackWave Postgres span. Diagnostic, because it slows every call |
