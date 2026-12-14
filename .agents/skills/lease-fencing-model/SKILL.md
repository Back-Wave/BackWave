---
name: lease-fencing-model
description: TLA+ model of lease fencing in the Postgres, SQL Server, and Oracle job stores (Claim, Heartbeat, ExpireLeases, RelinquishLeases, ReportOutcome(s), Reschedule, and the cancel request on a leased job) and the Transition Log ordinals and cap they write, checked with TLC at the level of SQL statements and row locks. Use when a change touches the SQL, locking, or transaction shape of those methods, to check a lease race, or to read a model result.
---

# Lease fencing model

`tests/formal/lease-fencing/LeaseFencing.tla` models the jobs rows, the row locks, and two database sessions working for two workers. Each model step is one statement, or one row lock inside a statement, of the adapter code. Every action carries a comment that cites the file and lines it models. TLC checks every order of those steps within the bounds below.

## Rules

Each rule is a TLA+ invariant. The harm is what a user sees when the rule breaks.

| Rule | Property | Harm |
|---|---|---|
| `SingleLease` | A job has at most one live lease. | Two workers run the job at the same time. |
| `OutcomeFenced` | An outcome write lands only on the reporter's live lease: `Leased`, same owner, same attempt, not expired at the call's `@now`. | A stale or late outcome completes or fails another run of the job. |
| `ClaimOnlyDue` | A claim leases only rows that are due at the claim's `@now`. A claim of a row that is not `Scheduled` breaks `SingleLease` or `TerminalStays` instead. | A job runs before its due time, for example after a Reschedule moved it. |
| `ExpireOnce` | An expiry sweep writes only rows that are `Leased` and lapsed at the sweep's `@now`. | A finished run is reset, or a renewed lease is taken from a running worker. |
| `LeaseEndHonorsCancel` | An expiry sweep, a relinquish, or a Failure outcome writes `Cancelled` to every row whose committed `cancel_requested` is set when it commits. | An operator's cancel is lost: the job retries and runs again after its worker died, stopped cleanly, or failed. |
| `RelinquishOnlyHeld` | A relinquish writes only leases the calling worker holds. | A finished or foreign job goes back to `Scheduled`. |
| `TerminalStays` | A job that reached `Succeeded`, `Cancelled`, or `DeadLettered` stays there. | A finished job runs again. |
| `NoHalt` | The Oracle claim's C# due check (`Invariant.Halt`) never fires. | The node fail-stops. |
| `OwnerOnlyWhileLeased` | `lease_owner` and `lease_expiry` are set exactly when the state is `Leased`. | None by itself. It makes `lease_owner = @owner` imply `Leased`, so the `state = 2` guard in RelinquishLeases is a second guard. |
| `LogOrdered` | A job's Transition Log ordinals rise in commit order. | Job history and the Transition Observer show a job's transitions out of order. |
| `LogCapped` | A job keeps at most `MaxTransitionsPerJob` log rows. | The log grows past its storage bound. |
| `NoOrdinalCollision` | The Postgres one-statement claim never inserts an ordinal that the log already holds. | The claim fails with a primary-key error, because it no longer catches one. |

Bounds: 2 jobs (symmetric), 2 sessions for workers `w1` and `w2`, `MaxAttempts` 2, a lease of 2 ticks, a clock from 0 to 2, a call `@now` that can lag the clock by 1 tick, both outcome paths, and a `MaxTransitionsPerJob` (`TransitionCap`) of 1. The `-cancel` configs (`postgres-cancel.cfg`, `sqlserver-cancel.cfg`, `oracle-cancel.cfg`) set `CancelRequests = TRUE`, so either session can also request a cancel on a leased job, and check the single outcome path only, with both a Success and a Failure outcome, which keeps the state space small enough to run. The `-batch-cancel` configs (`postgres-batch-cancel.cfg`, `sqlserver-batch-cancel.cfg`, `oracle-batch-cancel.cfg`) do the same for the batch path only, so the cancel read of each batch (the Postgres `OutcomeTargets` CTE after the row locks, the SQL Server `UPDLOCK` fence read, and the Oracle `FOR UPDATE` read) is checked under a racing cancel. The three adapter configs set `CancelRequests = FALSE` and keep both outcome paths. A pass covers these bounds and the abstractions in the spec header, not the whole system.

## Does the change touch the model

The model describes the code at the sync commit, the last commit that changed `LeaseFencing.tla`. Find it with `git log -1 --format=%h -- tests/formal/lease-fencing/LeaseFencing.tla`. Compare the change with this coverage record. Line numbers are at the sync commit. Each method is the untraced body unless the table names another.

| Operation | Postgres `PostgresJobStore.cs` | SQL Server `SqlServerJobStore.cs` | Oracle `OracleJobStore.cs` | Model actions |
|---|---|---|---|---|
| Claim | `ClaimUntracedAsync` 487, path choice 503-510; one-statement claim `ClaimInOneStatementAsync` 535, SQL 107-113; transaction claim `ClaimInTransactionAsync` 559, SQL 618, transition insert 625-628; `ClaimCandidates` 633-642, `ClaimUpdate` 649-661 | `ClaimQueueAsync` 495, SQL 567-586 | `ClaimUntracedAsync` 514, SQL 597-608, due check 629-640, write 648-653 | `ClaimBegin`, `ClaimLock`, `ClaimCommit` |
| ReportOutcome | `ReportOutcomeUntracedAsync` 831, Failure SET 870-890, SQL 905-908 | `ReportOutcomeUntracedAsync` 785, Failure SET 825-845, SQL 862-865 | `ReportOutcomeUntracedAsync` 867, Failure SET 905-925, SQL 945-947 | `ReportUpdate`, `ApplyOutcome` |
| ReportOutcomes | `ReportOutcomesUntracedAsync` 970, path choice 997-1000; `TryReportOutcomesInOneRoundTripAsync` 1081; `ReportOutcomesInTransactionAsync` 1202; SQL `OutcomeCommandSql` 1120-1128, `OutcomeFence` 1140-1144, `OutcomeTargets` 1156-1166, `LockOutcomeRows` 1172-1180, `OutcomeWrite` 1184-1200 | `ReportOutcomesUntracedAsync` 928, SQL 1018-1047 | `ReportOutcomesUntracedAsync` 1012, SQL 1084-1086, cancel verdict 1117-1119, MERGE 1143-1166 | `ReportLock`, `ReportCommit`, `ApplyOutcome` |
| Heartbeat | `HeartbeatAsync` 1397, SQL 1406-1408 | `HeartbeatAsync` 1282, SQL 1298-1304 | `HeartbeatAsync` 1429, SQL 1454-1457, 1473 | `HeartbeatUpdate`, `HeartbeatLock`, `HeartbeatCommit` |
| ExpireLeases | `ExpireLeasesUntracedAsync` 1451, SQL 1469-1474, 1536-1538, 1551-1554 | `ExpireLeasesUntracedAsync` 1347, SQL 1367-1370, 1435, 1449-1450 | `ExpireLeasesUntracedAsync` 1506, SQL 1527-1538, 1597-1606, 1618-1628 | `ExpireBegin`, `ExpireLock`, `ExpireCommit` |
| RelinquishLeases | `RelinquishLeasesUntracedAsync` 1615, SQL 1629-1632, 1697-1700, 1720-1724 | `RelinquishLeasesUntracedAsync` 1517, SQL 1534-1537, 1594-1598, 1610-1615 | `RelinquishLeasesUntracedAsync` 1696, SQL 1710-1713, 1775-1782, 1795-1804 | `RelinquishBegin`, `RelinquishLock`, `RelinquishCommit` |
| Reschedule | `RescheduleCoreAsync` 1896, SQL 1911-1918 | `RescheduleCoreAsync` 1793, SQL 1803-1805 | `RescheduleCoreAsync` 1982, SQL 1998-2003 | `RescheduleLock`, `RescheduleCommit` |
| CancelJob (Leased branch) | `CancelJobAsync` 1769, SQL 1779, 1814 | `CancelJobAsync` 1663, SQL 1674, 1709 | `CancelJobAsync` 1857, SQL 1867, 1902 | `CancelLock`, `CancelCommit` |
| Transition Log | `TransitionLogCtes` 672-692, `RecordTransitionsBatchAsync` 2105 | `RecordTransitionsBatchAsync` 2051 | `RecordTransitionsBatchAsync` 2239 | `LogAppend`, `Record`, in `ClaimCommit`, `ApplyOutcome`, `ExpireCommit`, `RelinquishCommit` |

The model also depends on these facts. A change to any of them touches the model too:

- `src/BackWave.SqlServer/SqlServerMigrator.cs:260` turns on READ_COMMITTED_SNAPSHOT.
- `src/BackWave/Core/RetryPolicy.cs:56-57` (`RetryPolicy.NextAttemptAt`) and `166-167` (`RetryDisposition.NextAttemptAt`) dead-letter when the failed attempt reaches `MaxAttempts`.
- `src/BackWave/Storage/LeaseEnd.cs` (`LeaseEnd.Expire`, `LeaseEnd.Relinquish`, `LeaseEnd.Fail`, `LeaseEnd.FailedWithACancel`) ends an expired, relinquished, or failed lease with `cancel_requested` set as `Cancelled`, before it asks the retry policy or takes the Core's verdict.
- `src/BackWave/Driver/NodeDriver.cs:174-176` picks the outcome from the run's attempt, through a per-job `[Retry]` override or the Worker Group policy.

To list the commits since the sync commit that touched covered code:

```sh
git log --oneline "$(git log -1 --format=%H -- tests/formal/lease-fencing/LeaseFencing.tla)"..HEAD -- src/BackWave.Postgres/PostgresJobStore.cs src/BackWave.SqlServer/SqlServerJobStore.cs src/BackWave.Oracle/OracleJobStore.cs src/BackWave.SqlServer/SqlServerMigrator.cs src/BackWave/Core/RetryPolicy.cs src/BackWave/Driver/NodeDriver.cs src/BackWave/Storage/LeaseEnd.cs
```

A commit touches the model when it changes a cited statement, its `WHERE`, its lock hints, its transaction, the statements sent as one command, or the order of statements inside one transaction. A change elsewhere in these files needs only new line numbers.

## Run the check

```sh
tests/formal/lease-fencing/check.sh
```

The first run needs network access, and Java 11 or later or mise. `tests/formal/tlc.sh` downloads the pinned tla2tools.jar and checks its hash, and with no Java it installs a JDK with mise.

It runs TLC on every config in `tests/formal/lease-fencing/` and prints one row per config: the expected result, the result, the distinct states, and the seconds. Each config's first line, `\* expect: pass` or `\* expect: <Rule>`, says what it must end with. The script exits 0 only when every row matches. Add `--mutants` for the planted breaks in `mutants/` or `--all` for both. Run `--all` after you change the model. Each config that passes takes about 1 to 7 minutes on Oracle and SQL Server and about 5 to 13 minutes on Postgres, the `-batch-cancel` configs take up to about 17 minutes under load (see the baseline below), and every other config takes a few seconds. With the default 5 workers on a 10-core Mac, `--all` took 31 minutes 28 seconds at a load average of about 7 to 12 (2026-11-26), and `postgres.cfg` alone took 12 minutes 43 seconds of that. Run `uptime` first, because load slows every config. Add `--config <name>` to run one config, for example `--config oracle.cfg` or `--config mutants/claim-no-lock-oracle.cfg`.

`tlc.sh` runs one TLC process at a time on the machine, from any checkout. A second run prints `Waiting for the TLC run of PID <pid> to finish` and starts when the first ends. The seconds the script prints include that wait. Each run uses half the CPU cores and a 4 GiB heap. Set `TLC_WORKERS` (a number, or `auto` for every core) or `TLC_HEAP` (an `-Xmx` value such as `8g`) to change that.

When TLC exits with a code other than 0 or 12, the row reads `error:<code>` and the script prints the last 20 lines of TLC's output under it, which name the reason, such as a Java error.

The baseline at the sync commit: every row matches, and the adapter configs pass with these distinct-state counts. A count that changes without a model change means the bounds or the TLC version changed. On 2026-12-13, at a load average of about 15 to 30 from other work on the machine, TLC itself took 74 seconds on `sqlserver.cfg`, 222 on `oracle.cfg`, 283 on `postgres.cfg`, 73 on `sqlserver-cancel.cfg`, 412 on `oracle-cancel.cfg`, and 535 on `postgres-cancel.cfg`. At a load average of about 25 to 70, `check.sh` took 210 seconds on `sqlserver-batch-cancel.cfg`, 834 on `oracle-batch-cancel.cfg`, and 998 on `postgres-batch-cancel.cfg`, with no wait for another run. After the Postgres batch lock stopped checking `lease_expiry` (2026-12-13), `check.sh` took 1,308 seconds on `postgres.cfg` and 3,147 on `postgres-batch-cancel.cfg` at a load average of about 150 to 800. The seconds that `check.sh` prints also include any wait for another TLC run, which on a shared machine can be tens of minutes. TLC keeps its state queue on disk, so check `df -h /` first: the `-cancel` configs need a few GiB free.

| Config | Distinct states |
|---|---|
| `oracle.cfg` | 14,110,656 |
| `postgres.cfg` | 19,590,206 |
| `sqlserver.cfg` | 2,698,212 |
| `oracle-cancel.cfg` | 36,600,508 |
| `postgres-cancel.cfg` | 33,908,862 |
| `sqlserver-cancel.cfg` | 7,394,420 |
| `oracle-batch-cancel.cfg` | 54,968,116 |
| `postgres-batch-cancel.cfg` | 67,623,314 |
| `sqlserver-batch-cancel.cfg` | 10,308,456 |

Read every result with the pstack `/statechart` skill. A violation comes back as its shortest path in plain steps, and a pass comes back as a chart of the states. The raw TLC output of each config is in the folder that `check.sh` prints last.

## Tell a real bug from a modeling error

Take the shortest path and replay it step by step against the code:

1. For each step, open the lines that its action cites. The step must be one statement, or one row lock inside a statement, of that method.
2. Check the values that the step reads against the isolation rule of that adapter in the spec header. A snapshot read sees only rows committed before the statement started. A locked row is checked again on its latest committed version, with only the predicates that the rule says are checked again. If the path depends on what a lock does with a row that changed after the snapshot, measure that on the database before you trust the rule. For Oracle `FOR UPDATE SKIP LOCKED`, the probe below does it.
3. Check the session rules. One session runs one operation at a time. Locks last until the commit. A rollback can come at any point before the commit.

If any step does what the code cannot do, the model is wrong. Fix the action and its comment, then run `check.sh --all` to confirm that every mutant still fails. If every step is possible, the code is wrong. Confirm it with a two-session run on a real database; documentation and published reproductions are not enough. Label the finding measured or inferred, and report it with the path in code terms. Keep the rule and the model as they are. Until the code is fixed, change the adapter config to expect the rule that breaks.

## Update the model after an intended change

1. Find the actions of the changed statements in the coverage record.
2. Change each action so that each step is again one atomic step of the new code. Update the citation in its comment.
3. Definitions such as `Fence` serve every adapter, and the config's `Adapter` constant picks the adapter. When a change alters a guard in one adapter only, gate the guard on that adapter, so the other adapters' configs keep it. For example, an Oracle outcome that drops `attempt = :attempt` becomes `(r.attempt = a \/ Has("OwnerOnlyFence") \/ Adapter = "Oracle")` in `Fence`.
4. A new guard gets a mutant. Add its name to the `Mutants` `ASSUME`, gate the guard on `Has("<Name>")`, and add a config in `mutants/` that expects the rule the guard protects. When a change removes a guard, find the mutant config that planted the same removal: the real model now ends as that config does.
5. Run `check.sh --all`. Every row must match.
6. Update every file and line citation: in the spec comments, in the probe, and in this skill, including the coverage record. Then move the sync commit, here and in the spec header, to the commit you checked. Move it only after you have confirmed that the model describes the code at that commit.

## Mutants

Each config in `mutants/` plants one break and must end on the rule named in its first line.

| Config | Planted break | Ends on |
|---|---|---|
| `owner-only-fence-{postgres,sqlserver,oracle}` | Outcome fences without `attempt = @attempt` | `OutcomeFenced` |
| `claim-no-lock-{postgres,sqlserver,oracle}` | Claim read without its row lock | `SingleLease` |
| `claim-no-due-recheck-oracle` | Oracle claim without the outer `due_time <= :now` and the C# due check, as before `6e1db1b` | pass |
| `claim-no-outer-due-oracle` | Oracle claim without the outer `due_time <= :now` | pass |
| `expire-no-outer-where-oracle` | Oracle ExpireLeases without the outer `state = 2 AND lease_expiry <= :now`, as the code was before the outer `WHERE` | pass |
| `expire-no-outer-order-oracle` | Oracle ExpireLeases without its outer `ORDER BY lease_expiry` | pass |
| `expire-no-outer-where-and-order-oracle` | Both of the two above | `ExpireOnce` |
| `relinquish-no-leased-check-postgres` | RelinquishLeases without `state = 2` | pass |
| `outcome-keeps-owner-postgres` | A `Succeeded` write that keeps `lease_owner` | pass |
| `relinquish-no-leased-check-and-outcome-keeps-owner-postgres` | Both of the two above | `RelinquishOnlyHeld` |
| `ordinal-from-snapshot-postgres` | One-statement claim without the row-version filter; a collision rolls back, as the catch before `c0f2e3c` did | `LogOrdered` |
| `no-window-check-postgres` | One-statement claim without the filter, with the ordinal read from the locked row (a per-job counter) and the prune from the snapshot | `LogCapped` |
| `legacy-writer-no-bridge-postgres` | Filter and ordinal on a per-job counter that a release N-1 node (session 2) does not move, with no bridge trigger | `LogOrdered` |
| `expire-ignores-cancel-{postgres,sqlserver,oracle}` | ExpireLeases decides from the attempt alone and ignores `cancel_requested`, as the code was at `4af8ba8` | `LeaseEndHonorsCancel` |
| `relinquish-ignores-cancel-{postgres,sqlserver,oracle}` | RelinquishLeases decides from the attempt alone and ignores `cancel_requested`, as the code was at `b06a1f4` | `LeaseEndHonorsCancel` |
| `outcome-ignores-cancel-{postgres,sqlserver,oracle}` | A Failure outcome writes the Core's retry or dead-letter and ignores `cancel_requested`, as the code was at `b06a1f4` | `LeaseEndHonorsCancel` |
| `batch-cancel-before-lock-{postgres,sqlserver,oracle}` | The batch reads `cancel_requested` in a read without a row lock (`ReportRead`), before its lock statement, so a cancel can commit between the read and the write | `LeaseEndHonorsCancel` |
| `cancel-no-lock-{postgres,sqlserver,oracle}` | CancelJob sets `cancel_requested` without the row lock, so the flag can commit while a sweep, a relinquish, or an outcome holds the row and has already read it unset | `LeaseEndHonorsCancel` |

Some mutant configs leave out a rule that would break first:

- `claim-no-lock-*` leave out `ClaimOnlyDue`. With every rule on, it breaks first, when a reschedule commits between the read and the UPDATE. Without it, TLC shows the double lease.
- `outcome-keeps-owner-postgres` and `relinquish-no-leased-check-and-outcome-keeps-owner-postgres` leave out `OwnerOnlyWhileLeased`, because a set `lease_owner` on a `Succeeded` row is the planted change itself.

A mutant that passes removes a second guard. `relinquish-no-leased-check-postgres` passes because `OwnerOnlyWhileLeased` holds. The two Oracle claim mutants pass because the claim selects every column but `output`, which is written only with a Success state, so SKIP LOCKED skips any row that changed after the snapshot, and the outer predicates and the C# checks never see a row that is not Scheduled and due. The two single Oracle sweep mutants pass because the outer `WHERE` and the outer `ORDER BY` each read `lease_expiry`, so either one alone makes SKIP LOCKED skip a row that a lease write changed. They are second guards. Keep them: they stop being second guards if the select list or the lock rule changes.

## Oracle SKIP LOCKED rule

The Oracle claim (`OracleJobStore.cs:597-608`) and the Oracle expiry sweep (1527-1538) pick their rows in a `ROWNUM` subquery and lock them in an outer `SELECT ... FOR UPDATE SKIP LOCKED`. The model uses this rule for that lock (`LockLevelCols` and `SnapshotCurrent` in the spec):

- A row that another session holds is skipped.
- A row is skipped when a column that the locking query level reads changed after the statement snapshot. The locking level is the outer select: its select list, its `WHERE`, and its `ORDER BY`.
- A row where only other columns changed is locked, and it returns its latest values. This includes a column that only the `ROWNUM` subquery reads.
- The statement does not restart.

The claim selects every column but `output`, and `output` is written only together with a Success state, so any change makes it skip the row. The sweep selects `job_id, attempt, cancel_requested`, so a cancel request that commits after the snapshot makes it skip the row, and the next sweep takes it. The probe case `cancel` measures that. It repeats `state = 2 AND lease_expiry <= :now` in its outer `WHERE`, and orders by `lease_expiry`. Every write that ends or renews a lease changes `lease_expiry`, so the outer predicates keep the sweep off a row that an outcome, a heartbeat, or another sweep committed after the snapshot. The outer `ORDER BY lease_expiry` does the same on its own. Without both, the sweep locks a row that an outcome wrote after the snapshot and writes it back to `Scheduled`, so a `Succeeded` job can run again. The mutant `expire-no-outer-where-and-order-oracle` shows this, and the probe case `noorder` measures the lock. The probe case `outerwhere` measures that a column read only in the outer `WHERE` also makes SKIP LOCKED skip the row.

Evidence: measured on Oracle XE 21.3 (`gvenzl/oracle-xe:21-slim`) and Oracle Free 23.26 (`gvenzl/oracle-free:23-slim`) on 2026-11-25, and the `cancel` case on Free 23.26 only on 2026-12-14. Inferred for 19c, the oldest version the adapter supports. Each probe container needs about 20 GiB of free disk, so check `df -h /` first. Measure it again with:

```sh
tests/formal/lease-fencing/oracle-skip-locked-probe.sh gvenzl/oracle-xe:21-slim
tests/formal/lease-fencing/oracle-skip-locked-probe.sh gvenzl/oracle-free:23-slim
```

The probe starts a private container, or reuses one that an earlier `--keep` run left. It removes a container it started. It runs the ExpireLeases statement shape on one lapsed row, and a second session commits a change to the row between the snapshot and the lock. Each case states what the rule predicts, lock or skip, and the probe prints the rows locked. A cold run takes about 1 minute on Free 23 and about 2 minutes on XE 21, which runs under amd64 emulation on an arm64 Mac. Exit codes:

- 0: Oracle never locked a changed row where the model skips it. A `NOTE` line marks a case where Oracle did less than the model allows: it skipped a row that the model locks, or it restarted the statement. The Oracle configs still hold then. If `noorder` is a `NOTE`, `expire-no-outer-where-and-order-oracle` no longer matches Oracle.
- 1: Oracle locked a changed row that the model skips. Do not trust an Oracle pass until `LockLevelCols` is fixed and `check.sh --all` matches again.
- 2: no valid measurement. The setup failed, the control row was not locked, the change missed the window, or the subquery did not sleep.

Output of the last cold run on each image. XE 21 ran on 2026-11-25, before the probe had the `cancel` case; Free 23 ran on 2026-12-14:

```text
oracle: Oracle Database 21c Express Edition  21.3.0.0.0
none       locked=1 model=lock elapsed= 4.32s change_at=+1.37s  ok
outcome    locked=0 model=skip elapsed= 4.05s change_at=+1.67s  ok
heartbeat  locked=0 model=skip elapsed= 4.05s change_at=+1.69s  ok
selected   locked=0 model=skip elapsed= 4.04s change_at=+1.75s  ok
outerwhere locked=0 model=skip elapsed= 4.34s change_at=+1.54s  ok
inner      locked=1 model=lock elapsed= 4.05s change_at=+1.63s  ok
unread     locked=1 model=lock elapsed= 4.08s change_at=+1.71s  ok
noorder    locked=1 model=lock elapsed= 4.37s change_at=+1.20s  ok
Every case matches the model's Oracle SKIP LOCKED rule on gvenzl/oracle-xe:21-slim.

oracle: Oracle AI Database 26ai Free 23.26.4.0.0
none       locked=1 model=lock elapsed= 4.03s change_at=+1.47s  ok
outcome    locked=0 model=skip elapsed= 4.00s change_at=+1.52s  ok
heartbeat  locked=0 model=skip elapsed= 4.00s change_at=+1.49s  ok
selected   locked=0 model=skip elapsed= 4.01s change_at=+1.51s  ok
cancel     locked=0 model=skip elapsed= 4.00s change_at=+1.51s  ok
outerwhere locked=0 model=skip elapsed= 4.01s change_at=+1.52s  ok
inner      locked=1 model=lock elapsed= 4.01s change_at=+1.50s  ok
unread     locked=1 model=lock elapsed= 4.01s change_at=+1.51s  ok
noorder    locked=1 model=lock elapsed= 4.00s change_at=+1.50s  ok
Every case matches the model's Oracle SKIP LOCKED rule on gvenzl/oracle-free:23-slim.
```

Run the probe again before you trust the rule in these cases:

- The adapter supports a new Oracle version. Run the probe on an image of that version.
- A change edits the outer select list, `WHERE`, or `ORDER BY` of the claim or the sweep. Update `LockLevelCols`, and add a probe case for the new shape if the rule does not already predict it.
- A change replaces `SKIP LOCKED` with a waiting lock (plain `FOR UPDATE`) in a statement that picks its rows in a subquery. The probe does not measure waiting locks. A published reproduction (dbi-services, "Oracle write consistency bug and multi-thread de-queuing") shows a waiting lock on 18c and 21c that overwrites rows that another session committed. A two-session run on 2026-11-24 reproduced it on XE 21 and not on Free 23. Write a two-session run for that statement.

## Not covered

The Core driver loop, Enqueue, Concurrency Limits and the queue locks of a limited queue, slot accounting, AwaitingParent and the fan-in latches, Cancel of a job that is not Leased and the worker's cooperative Cancelled outcome, Requeue, the transition writes of the child latches, Mint and the trigger schedule, the Commit Horizon, SQLite, and the in-memory store. The model has no child edges, so the child-edge gate of the Postgres outcome command never holds a write back. A write it holds back ends like a rollback, and the caller runs the batch again in a transaction, which the model reaches as a rollback and a new report. Each worker has one database session, so the calls of one worker never overlap, as they can on separate connections. So the model never runs the same worker's heartbeat, stamped with an earlier `@now`, between the two statements of the Postgres batch. Before the lock statement left out `lease_expiry > @now`, that heartbeat could renew a row that had lapsed at the lock, the write then matched the unlocked row and read its `cancel_requested` from its own snapshot, and a cancel that committed after that snapshot left the row `Scheduled` with the flag set. `PostgresOutcomeHeartbeatCancelRaceTests` measured this on Postgres 17 (2026-12-13) and now guards the fix. Hosting stamps each command when it runs, so this needs the wall clock to step back; a store caller with its own clock can hit it directly. Retry backoff is zero ticks, and a Reschedule moves the due time by one tick. Liveness is not checked.

When the code changed without a rerun of this check, use the pstack `/maintain-formal-verification-skill` skill to bring the model back in line.
