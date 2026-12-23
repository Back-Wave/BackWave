# Agents run-row lock orders (issue 0337)

`AgentRunLocks.tla` checks the lock orders that BackWave Agents adds (ADR 0063). It was written before any SQL adapter implemented them. Its SQL Server branches now state the locks that `SqlServerJobStore` takes at the merge of #122, op by op, with the file and line in each action's comment. Each step is one row lock or one statement. Writes apply at commit, so a plain read sees only committed rows. The spec header lists the lock modes per adapter and the isolation rules.

The model covers these operations:

- `PostSignalAsync`: the inbox row, the wake of the Wait holds' successors, then the signal insert with its foreign-key lock
- `DecideAsync`
- `ContinueRunAsync`
- the dispatch decision transaction T1: on SQL Server the control epoch row when T1 funds a governance decision, the segment row, the slot's job row with the attempt-live read under it, the budget rows, then the reservation line
- the release of a hold: the Core reschedule of the held successor's job row
- scenario Govern, SQL Server only: the lift of a control, a cancel mark while the control is active, and a run-scoped budget set whose job has the slot as its parent
- a caller transaction that posts a signal and appends a member to the run
- the reclaim sweeper, which locks the budget row and then the reservation line (settle and release lock the same rows in the same order)
- the Core operations that the agents operations race: the slot's append with the issue 0311 marker check, the fenced outcome report with its child latches, CancelJob, ExpireLeases with the issue 0313 fix, the cancel of a segment with the 0311 marker, and purge with the issue 0350 and issue 0330 design

## Run the check

```sh
tests/formal/agents-run-locks/check.sh            # the adapter configs
tests/formal/agents-run-locks/check.sh --mutants  # the planted breaks
tests/formal/agents-run-locks/check.sh --all
```

`tests/formal/tlc.sh` runs one TLC process at a time on the machine. Each config's first line, `\* expect: pass` or `\* expect: <Rule>`, says what the config must end with. The seconds count from when the run takes the TLC lock. The TLC logs are deleted at the end, unless a config did not end as expected or `KEEP_TLC_LOGS=1` is set.

## Rules

| Rule | Property | Harm |
|---|---|---|
| `NoDeadlock` | No cycle of sessions that wait for each other. On SQL Server, a new request also waits for an earlier conflicting request in the row's queue. | The database kills one transaction as a deadlock victim. |
| `OneDecisionPerSlot` | A slot has one decision: at most one claimed signal, and never a claim and a hold. | Two attempts of one slot act on different signals. |
| `SignalConsumedOnce` | Over the whole history, each signal is claimed by at most one slot. A claim that overwrites another slot's `consumed_by` fails it. | A signal is acted on twice, by two slots. |
| `AtMostOneLiveSegment` | A run has one segment without a continue successor, and a continued segment runs only its roll-over slot. | One run does work in two segments. |
| `NoAppendAfterCancel` | No commit adds live work after the cancel marker: an append into a marked segment, a new segment from a marked one, or a retry of a cancel-requested job. | Cancelled work runs. |
| `NoLostWakeup` | A Wait hold never sleeps while its segment has a pending signal. | A run waits for a signal that already arrived. |
| `NoStrandedSignal` | An unconsumed signal never stays in a segment that has a successor. | A signal posted during a roll-over is never consumed. |
| `PostDoesNotBlockAppend` | A signal post or a hold release never blocks the marker read or the foreign-key check of an append, the hold successor's append included (0340 to 0342 acceptance). The locks that a caller's own append took in the post's transaction are tagged and do not count. The post's other locks count. | An append waits for an unrelated inbox operation. |
| `RowsHaveSegment` | Every job, signal, reservation line, and run-scoped budget row points at a segment that exists (issue 0350). | A row is left that refers to a deleted workflow, or a post fails with a foreign-key error. |

The second clause of `AtMostOneLiveSegment` cannot fail in these scenarios. After a roll-over, nothing writes a member into `W1`: the only caller append is in Wait and Drain, and a post re-reads the current segment under the inbox row lock. Only the mutant `ContinueFreshId` makes the first clause fail.

## Lock order per adapter

Every adapter follows one order inside a run:

1. The run's inbox row: a row of its own, keyed by the run, not a `workflows` row (ADR 0063).
2. The segment's `workflows` row. The old segment comes before the new segment.
3. Job rows: a parent before its children, and rows at one level in sorted job id order. This is the Core rule of issue 0032.
4. Signal rows, in `sequence` order.
5. Budget anchor rows, in sorted `budget_key` order, then reservation lines.
6. Inserts of new keys: signals, holds, reservation lines, the decision row, members, and the new segment.

`PostSignalAsync`, `DecideAsync`, `HoldAsync`, `DenySignalAsync`, `ExpireSignalsAsync`, `ContinueRunAsync`, and a run-scoped `SetBudgetAsync` take the inbox row first. `DecideAsync` and `ContinueRunAsync` then read the 0311 marker on the `workflows` row under the append's marker-read lock: `DecideAsync` only on its hold path, where it appends the hold successor. The release of a hold takes no inbox row on any adapter (see the finding below), and never locks a `workflows` row. The signal insert of `PostSignalAsync` has a foreign key to the segment's `workflows` row, and that foreign-key lock is held to commit (0340 to 0342): on Postgres the `FOR KEY SHARE` of the check, and on SQL Server and Oracle the uncommitted signal row, which a delete of the segment row waits for. That lock conflicts only with a delete or a `FOR UPDATE` of the segment row, so it never blocks the append's marker read, the 0311 marker write, or another foreign-key check.

The dispatch transaction T1 locks the segment's `workflows` row before the budget rows (see the finding below). The operations that take no inbox row start at the `workflows` row (the 0311 marker write and the append), at the budget row (reclaim, settle, release), or touch only job rows (claim, the outcome report, expiry, `CancelJob`, the release of a hold, and purge statement 1).

Purge statement 2 locks the run's inbox row, then the candidate `workflows` row, then checks for jobs in a new statement, and skips the row if a job is there (issue 0350, and the inbox row from the finding below). Then it deletes the segment's run-scoped budget row and its reservation lines itself, budget row first, in the order of reclaim and settle (issue 0330). Then it deletes the `workflows` row, which cascades to the segment's signals and holds. It does not delete the inbox row, which belongs to the run.

Inside a caller transaction, `PostSignalAsync` comes before any other write to that run's rows, so the caller takes the inbox row first like every other transaction. A caller that appends to the run and then posts takes the `workflows` row before the inbox row. On Oracle that deadlocks with `DecideAsync` or `ContinueRunAsync`, and on SQL Server with those and a queued marker write (mutant `PostAfterCallerAppend`).

The 0311 cancel commits the marker in its own transaction, a plain `UPDATE` of the `workflows` row. Then it cancels each member in its own `CancelJobAsync` transaction. Do not do the member fan-out in the marker transaction in job id order: it deadlocks with an outcome report that locks the parent and then the child (mutant `CancelInOneTransaction`).

| Step | Postgres | SQL Server | Oracle |
|---|---|---|---|
| Inbox row lock of `PostSignalAsync`, `DecideAsync`, `HoldAsync`, `DenySignalAsync`, `ExpireSignalsAsync`, `ContinueRunAsync`, and a run-scoped `SetBudgetAsync`, held to commit | `FOR NO KEY UPDATE` | `UPDATE agent_inboxes WITH (ROWLOCK) SET takes = takes + 1` (X); the first take inserts the row, and a take that loses the insert goes round, 5 tries. In a caller transaction it runs before the write's savepoint (`TakeInbox`, `SqlServerJobStore.Agents.cs:63-81`; `InSavepointAsync`, `SqlServerJobStore.cs:248-275`) | `FOR UPDATE` |
| `DecideAsync`, `HoldAsync`, `DenySignalAsync`, and `ExpireSignalsAsync` after the inbox row | not checked against the code in this table | plain reads of the slot (`ReadSlotAsync`, `SqlServerJobStore.SignalInbox.cs:397-436`). A claim `UPDATE`s the signal row and upserts its taken key (`:255-292`). A hold appends its successor through the Core append (marker read, then the parent job row `UPDLOCK`), then inserts the hold (`WriteHoldAsync`, `:349-395`); `HoldAsync` then `UPDATE`s the slot's claimed signals and timeouts (`:335-344`). A deny `UPDATE`s one signal row (`:514-526`). A signal expiry `UPDATE`s the run's live signals in one statement (`:542-558`) | not checked against the code in this table |
| The release of a hold: `RescheduleAsync` of the held successor | the job row write, no inbox row | one `UPDATE` of the job row (X), no inbox row (`RescheduleCoreAsync`, `SqlServerJobStore.cs:1912-1940`) | the job row write, no inbox row |
| 0311 marker write (`MarkWorkflowCancelledAsync`), its own transaction | plain `UPDATE`, which takes `FOR NO KEY UPDATE` | plain `UPDATE` (X) (`SqlServerJobStore.cs:3112`) | plain `UPDATE` (X) |
| 0311 marker read (`LockAppendTargetAsync`) of an append, of the hold successor's append in `DecideAsync`, and of `ContinueRunAsync`, held to commit | `FOR SHARE`. It conflicts with the `FOR NO KEY UPDATE` of the plain `UPDATE`. `FOR KEY SHARE` would not (mutant `AppendKeyShare`). | `WITH (REPEATABLEREAD, ROWLOCK)`, a shared lock (`SqlServerJobStore.cs:3094`). READ_COMMITTED_SNAPSHOT takes no lock on a plain read (mutant `AppendNoMarkerLock`). | `FOR UPDATE` |
| The post's wake of the Wait holds' successors, before the signal insert | the job row write | a read of the holds `WITH (READCOMMITTED)`, which takes no lock, then one `UPDATE` (X) per job row in id order (`WakeWaitingSuccessorsAsync`, `SqlServerJobStore.SignalInbox.cs:125-159`) | the job row write |
| Signal insert's foreign-key lock on the segment row, held to commit | `FOR KEY SHARE` | the uncommitted child row: only a delete of the segment row waits for it. Error 547 maps to `RunEnded` (`StoreSignalAsync`, `SqlServerJobStore.SignalInbox.cs:163-194`) | the uncommitted child row: only a delete of the segment row waits for it |
| T1 that funds a governance decision, first lock: the control epoch row | `FOR SHARE`, after the budget rows (not modeled) | `WITH (REPEATABLEREAD, ROWLOCK)`, a shared lock, before the segment row (`EpochShareLock`, `SqlServerJobStore.GovernanceAudit.cs:24-25`, put first by `ReserveCoreAsync`, `SqlServerJobStore.Budgets.cs:105-108`). Scenario Govern | `LOCK TABLE agent_control_epoch IN SHARE MODE`, before the segment row (not modeled, see the finding below) |
| T1, the segment row | `FOR KEY SHARE` | `WITH (REPEATABLEREAD, ROWLOCK)`, a shared lock, not `HOLDLOCK` (`LockSegment`, `SqlServerJobStore.Budgets.cs:21-25`) | `FOR UPDATE` (no shared row lock) |
| T1, the slot's job row, with the attempt-live read under it, held to commit | a plain read in the model (the code takes `FOR SHARE` after the budget rows) | `WITH (REPEATABLEREAD, ROWLOCK)` with the live predicates, a shared lock, in the batch of the segment row and before the budget rows (`LockLiveAttemptAsync`, `SqlServerJobStore.GovernanceAudit.cs:113-130`) | `FOR UPDATE`, before the budget rows |
| T1, budget anchors, then the reservation and its lines | `FOR UPDATE`, sorted | `UPDLOCK, ROWLOCK`, one key per statement in ordinal order, inserted when absent (`LockReserveBudgetsAsync`, `SqlServerJobStore.Budgets.cs:130-194`); the decision's approval row and audit record (`DecideUnderLocksAsync`, `SqlServerJobStore.GovernanceAudit.cs:134-192`); then the reservation and its lines are inserted (`InsertReservationAsync`, `SqlServerJobStore.Budgets.cs:236-275`) | `FOR UPDATE`, sorted |
| Settle, release, and reclaim | budget rows, then the reservation row | a read of the keys `WITH (READCOMMITTEDLOCK)`, which releases its lock at the end of the statement, the budget rows `UPDLOCK, ROWLOCK` in ordinal order, the reservation row `UPDLOCK, ROWLOCK`, then the `UPDATE`s; never a job row. The reclaim finds a dead attempt with a `READCOMMITTED` scan, which takes no lock (`SqlServerJobStore.Budgets.cs:299-306`, `CloseCoreAsync` `:346-408`) | budget rows, then the reservation row |
| `ContinueRunAsync`, after the marker read | the new segment, the signals, the budget rows (the model's order) | the Core create of the new segment and its root, then one batch: one `UPDATE` of the pending signals, the budget rows `UPDLOCK, ROWLOCK` in ordinal order and their `UPDATE`, the continuation insert (`SqlServerJobStore.RunContinuation.cs:74-124`) | the new segment, the signals, the budget rows (the model's order) |
| A run-scoped `SetBudgetAsync` with a job | not modeled | the inbox row, the current segment `WITH (REPEATABLEREAD, ROWLOCK)`, the job's parents `UPDLOCK, ROWLOCK` in id order, then the budget row `UPDLOCK, ROWLOCK`, inserted when absent (`SqlServerJobStore.Budgets.cs:426-532`). Scenario Govern | not modeled |
| Control row of a wake, a mark, or a cancel while the control is active, first lock | `FOR SHARE` (not modeled) | `WITH (REPEATABLEREAD, ROWLOCK)` with `lifted_at IS NULL`, a shared lock (`LockActiveControlAsync`, `SqlServerJobStore.AgentControls.cs:206-214`). The mark then `UPDATE`s the `workflows` row (`:178-185`). Scenario Govern models the mark | `FOR UPDATE` (not modeled) |
| Lift of a control | not modeled | the epoch row `UPDATE` (X), then the control row `UPDATE` (X) (`SqlServerJobStore.AgentControls.cs:107-141`, `:318-324`). Scenario Govern | not modeled |
| Purge statement 2, first lock: the run's inbox row | `FOR NO KEY UPDATE` | `UPDLOCK, ROWLOCK, READPAST` (`LockEmptyWorkflowsAsync`, `SqlServerJobStore.cs:3579`) | `FOR UPDATE` |
| Purge statement 2, second lock: the candidate segment row | `FOR UPDATE` | `XLOCK, ROWLOCK, READPAST` (not `UPDLOCK`: see the finding below), only for a run whose inbox row the sweep took or that has no inbox row. That test reads `agent_inboxes WITH (READUNCOMMITTED)`, so an inbox row that an open post inserted keeps the segment (`SqlServerJobStore.cs:3551-3553`, `:3589`) | `FOR UPDATE` |
| Purge statement 2, after the locks | the job check, the budget rows, the reservation lines, then the `workflows` row (the model's order) | the job check in a new statement (`SqlServerJobStore.cs:3591-3594`); the budget rows `UPDLOCK, ROWLOCK` in ordinal order, the reservation rows `UPDLOCK, ROWLOCK`, the charge, then deletes of the budget rows, the lines, and the reservations (`PurgeSegmentBudgetsAsync`, `SqlServerJobStore.Budgets.cs:653-709`); the taken keys, then the `workflows` row, whose delete cascades (`SqlServerJobStore.cs:3613-3655`) | the job check, the budget rows, the reservation lines, then the `workflows` row (the model's order) |
| Job rows | `FOR UPDATE` | `UPDLOCK`, then `UPDATE`, or a plain `UPDATE`. The parent row of an enqueue or append is `UPDLOCK` only (`SqlServerJobStore.cs:434`). The claim and expiry read `UPDLOCK, READPAST` (`:699`, `:1498`), which passes a row that T1 holds in S, and then wait at their `UPDATE` | `FOR UPDATE` |
| SQLite, In-Memory | one writer (`BEGIN IMMEDIATE`, `_gate`): no lock order | | |

The marker rows cite main `2612754`: Postgres `PostgresJobStore.cs:2869` and `2886`, SQL Server `SqlServerJobStore.cs:2956` and `2974`, Oracle `OracleJobStore.cs:3143` and `3160`. Every other SQL Server cite in this file is at the merge of #122. Expiry cites main `0b3c06d`, which has the issue 0313 fix: `ExpireLeasesUntracedAsync` (`PostgresJobStore.cs:1412-1556`). The retry, cancel, and dead-letter rule it applies is `LeaseEnd.Expire` in `src/BackWave/Storage/LeaseEnd.cs`.

On Oracle, T1's first lock is `FOR UPDATE`, because Oracle has no shared row lock. So every dispatch transaction of a segment waits for, and blocks, the appends, the continues, the hold-path decides, and the other dispatch transactions of that segment. Dispatch is serialized per segment on Oracle. The model holds no rule about throughput, so this cost shows only in the lock table, not as a failure.

Because the inbox row is not the `workflows` row, a held signal post never makes an append wait, on any adapter, and the release of a hold holds only the successor's job row. The earlier design locked the segment's `workflows` row as the run row (mutant `RunLockOnWorkflows`). With the merged 0311 code, its post then blocks the append's marker read on Postgres too: `FOR NO KEY UPDATE` conflicts with `FOR SHARE`. On Oracle the append's `FOR UPDATE` waits for it as before.

## Results

TLC 1.7.4 through `tlc.sh` (5 workers on 10 cores, 4 GB heap, Temurin 21), `-deadlock` (deadlock is the `NoDeadlock` invariant) and `-checkpoint 0`, with symmetry over the two operator sessions. Every adapter config checks all nine rules. Measured on 2026-12-22 on a shared Mac with a load average between 190 and 990 from other work, so the wall-clock seconds are only a rough guide. The Postgres and Oracle counts are the same as at the commit before the SQL Server branches changed, so those branches leave the other adapters' state spaces as they were.

| Config | Adapter | Scenario | Expect | Result | Distinct states | Seconds |
|---|---|---|---|---|---|---|
| `postgres-wait.cfg` | Postgres | Wait | pass | pass | 2,505,829 | 245 |
| `sqlserver-wait.cfg` | SQL Server | Wait | pass | pass | 2,897,437 | 399 |
| `oracle-wait.cfg` | Oracle | Wait | pass | pass | 2,269,506 | 415 |
| `postgres-drain.cfg` | Postgres | Drain | pass | pass | 912,499 | 72 |
| `sqlserver-drain.cfg` | SQL Server | Drain | pass | pass | 1,066,860 | 55 |
| `oracle-drain.cfg` | Oracle | Drain | pass | pass | 908,295 | 66 |
| `postgres-rollover.cfg` | Postgres | RollOver | pass | pass | 6,885,696 | 1190 |
| `sqlserver-rollover.cfg` | SQL Server | RollOver | pass | pass | 7,588,687 | 1287 |
| `oracle-rollover.cfg` | Oracle | RollOver | pass | pass | 7,011,311 | 455 |
| `postgres-claim.cfg` | Postgres | Claim | pass | pass | 5,245,302 | 776 |
| `sqlserver-claim.cfg` | SQL Server | Claim | pass | pass | 6,967,719 | 1071 |
| `oracle-claim.cfg` | Oracle | Claim | pass | pass | 4,817,692 | 288 |
| `sqlserver-govern.cfg` | SQL Server | Govern | pass | pass | 3,338,150 | 240 |

Every rule, `PostDoesNotBlockAppend` and `RowsHaveSegment` included, holds on every adapter. A plain `UPDATE` marker write is safe on Postgres because the append reads the marker `FOR SHARE`.

### Finding: the dispatch transaction T1 as designed can deadlock with purge

As designed (agents-0008), T1 first locks the budget rows and then inserts the decision row, whose foreign-key check takes a lock on the segment row. Purge takes the segment row first, then deletes the run-scoped budget row. That is a cycle. Counterexample from `mutants/reserve-budget-first-postgres.cfg`:

1. `N` (attempt 1) decides and claims `g1`.
2. T1 locks the budget row `B`, and its attempt-live read passes.
3. The lease lapses. Expiry retries `N`, attempt 2 lapses too, and expiry ends `N` (dead-lettered, or Cancelled after a cancel). `W1` is now drained.
4. Purge deletes the job rows, locks the inbox row and `W1`, and then waits for `B`, which T1 holds.
5. T1 asks for the foreign-key lock on `W1`, which purge holds. Deadlock.

The same cycle shows on SQL Server. On Oracle it no longer shows (`reserve-budget-first-oracle.cfg` passes): the foreign-key check of a child insert waits only for a delete of the parent (inferred from Oracle documentation, not measured, so a measurement can flip this expectation back), and the decided purge holds `W1` `FOR UPDATE` while it deletes `B`, so T1 gets its foreign-key check and commits first. With the earlier purge, which deleted `W1` first, it showed on Oracle too. In practice the T1 transaction must stay open for the purge retention window, so it is rare. The database then picks a victim, and T1 would fail `AttemptNotLive` anyway. The smallest fix is that T1 locks the segment row first, in the foreign-key mode, and holds it to commit (the table row "T1, first lock"). All configs above model the fixed order.

### Finding: purge as written deletes a workflows row that an append is filling (issue 0350)

The real purge statement 2 is one `DELETE FROM workflows w WHERE NOT EXISTS (jobs of w)`. Under READ COMMITTED it evaluates `NOT EXISTS` before it waits on the row lock, and then deletes the row anyway. Mutant `PurgeAsIs` models that statement. `mutants/purge-as-is-postgres.cfg` fails `RowsHaveSegment`:

1. `N` (attempt 1) decides to hold: under the inbox row it reads the marker of `W1` `FOR SHARE` for the append of its hold successor `X`.
2. The lease lapses. Expiry retries `N`, attempt 2 lapses too, and expiry ends `N` (dead-lettered, or Cancelled after a cancel). `W1` is drained.
3. Purge statement 1 deletes `N`. Statement 2 reads `W1` as empty and waits for attempt 1's `FOR SHARE`.
4. Attempt 1 inserts `X` (as Cancelled, because its parent ended) and commits. Purge deletes `W1`. `X` refers to a workflow that no longer exists.

Any append into a drained workflow has this shape, the caller append of `C` included. An append to a drained workflow is allowed, because it reopens the workflow.

The review gate reproduced this on Postgres 17. SQL Server, Oracle, and SQLite are not checked against a database. With the issue 0350 design (lock the row, then check for jobs in a new statement), every adapter config passes `RowsHaveSegment`. Only the Drain configs reach the branch where purge finds a job after its lock, so Drain alone exercises the issue 0350 check.

### Finding: a purge that relies on the cascade deadlocks with reclaim (issue 0330)

Reclaim and settle lock the budget row, then the reservation line. A purge that leaves both rows to the foreign-key cascade deletes them in the cascade's order. On Postgres that is the trigger creation order, and with the reservation lines first, `mutants/purge-by-cascade-postgres.cfg` fails `NoDeadlock`:

1. `N` claims `g1`, and T1 inserts its reservation line `V`. `N` then lapses, and expiry ends `N` (dead-lettered, or Cancelled after a cancel). `W1` is drained.
2. The reclaim sweeper reads `V` as Reserved for a dead attempt and locks `B`.
3. Purge locks and deletes `W1`, and the cascade locks `V` and asks for `B`.
4. Reclaim asks for `V`. Deadlock.

Reclaim targets exactly these dead attempts, so this race is the normal case. With the issue 0330 design, purge deletes `B` and then `V` itself, before the `workflows` row, and every adapter config passes `NoDeadlock`.

### Finding: on SQL Server and Oracle, purge must lock the run's inbox row first

The decided purge (issues 0350 and 0330) starts at the segment's `workflows` row. On SQL Server and Oracle that deadlocks with a caller transaction that posts a signal and then appends to the same segment, the order that the lock-order rule requires. `mutants/purge-no-inbox-lock-oracle.cfg` fails `NoDeadlock`:

1. The caller transaction posts `g1`: it locks the inbox row, inserts `g1`, and leaves the uncommitted signal row under `W1`.
2. `N` lapses twice, and expiry ends `N` (dead-lettered, or Cancelled after a cancel). Purge statement 1 deletes `N`.
3. Purge takes `W1` `FOR UPDATE`, finds no jobs, and deletes `B`. Then its delete of `W1` waits for the uncommitted signal row.
4. The caller's append asks for `W1` `FOR UPDATE` (the 0311 marker read) and waits for purge. Deadlock.

`mutants/purge-no-inbox-lock-sqlserver.cfg` fails the same way, with `XLOCK`. Postgres passes (`purge-no-inbox-lock-postgres.cfg`): the signal insert's `FOR KEY SHARE` conflicts with purge's `FOR UPDATE`, so purge waits at its first lock. All three configs also check `RowsHaveSegment`, and none fails it: without the inbox row, the issue 0350 lock alone still keeps every row's segment, so these configs also stand for the purge of a workflow that is not an agent run. On SQL Server and Oracle that rule holds with `NoDeadlock` left out too (957,721 and 872,265 distinct states), so `NoDeadlock` is the only rule that these two configs can fail. The configs lock the run's inbox row before the `workflows` row, as every other run transaction does. Purge then waits for the whole post, and a post that comes after purge sees the segment gone under the inbox row and returns `RunEnded`. The cost: Core purge must know the inbox row of an agent run's segment. The other fix, a post whose signal insert locks the segment row against `FOR UPDATE`, is not possible on Oracle without blocking appends, because Oracle has no shared row lock.

### Finding: on SQL Server, purge must lock the segment row with XLOCK, not UPDLOCK

The earlier text of issue 0350 named `UPDLOCK, HOLDLOCK` for the first lock of purge on SQL Server. A U lock is compatible with the shared lock that T1 holds on the segment row (`WITH (REPEATABLEREAD, ROWLOCK)`), so both get the row. `mutants/purge-updlock-sqlserver.cfg` fails `NoDeadlock`:

1. `N` claims `g1`, and T1 takes its shared lock on `W1`.
2. The lease lapses, and expiry ends `N` (dead-lettered, or Cancelled after a cancel). Purge statement 1 deletes `N`.
3. Purge takes U on `W1`, finds no jobs, and deletes `B`.
4. T1 asks for `B` and waits for purge. Purge asks to delete `W1` and waits for T1's shared lock. Deadlock.

A purge with no inbox row to wait on, such as the purge of a plain Core workflow, also leaves an append without its workflow under `UPDLOCK`. `mutants/purge-updlock-no-inbox-sqlserver.cfg` (mutants `PurgeNoInboxLock` and `PurgeUpdLock`) fails `RowsHaveSegment`:

1. `N` decides to hold: it reads the marker of `W1` under a shared lock for the append of its hold successor `X`.
2. The lease lapses. Expiry retries `N`, attempt 2 lapses too, and expiry ends `N` (dead-lettered, or Cancelled after a cancel). Purge statement 1 deletes `N`.
3. Purge takes U on `W1`, which the shared lock allows, finds no jobs, and deletes `B`.
4. Attempt 1 inserts `X` and commits. Purge deletes `W1`. `X` refers to a workflow that no longer exists.

So `UPDLOCK` both deadlocks with T1 and, without the inbox row, leaves an append without its workflow. The configs take `XLOCK, ROWLOCK` instead, which conflicts with T1's shared lock and with the append's marker read, so purge and T1 take `W1` one at a time. Postgres `FOR UPDATE` and Oracle `FOR UPDATE` already conflict with T1's lock. The other fix, `UPDLOCK` in T1, would serialize the dispatch transactions of a segment on SQL Server, as on Oracle.

### Finding: on Oracle, T1 holds the slot's job row, so no budget holder may lock a job row

Oracle has no shared row lock, so T1 cannot hold its attempt-live read the way Postgres does (`FOR SHARE` on the job row). It locks the slot's job row `FOR UPDATE` after the segment row and before the budget rows, the rank order, and reads the attempt under that lock. All four Oracle configs pass with that lock. It adds a rule for every transaction that holds a budget row: it must not lock a job row after it. `mutants/reclaim-locks-job-oracle.cfg` (mutant `ReclaimLocksJob`) fails `NoDeadlock`:

1. Attempt 1 of `N` claims `g1`, and its T1 inserts the reservation line `V`. Its lease lapses, and expiry retries `N`.
2. The reclaim sweeper sees `V`'s attempt as dead and locks `B`.
3. A worker claims attempt 2 of `N`, which decides again. Its T1 locks `W1` and `N`, then asks for `B`, which the sweeper holds.
4. The sweeper asks for `N` to read the attempt. Deadlock.

Only the store's reclaim reads the attempt, with a plain read before it locks anything. That is safe because a dead attempt never becomes live again. The cost of the job-row lock: while T1 waits for a budget row it holds the job row, so the worker's heartbeat, which locks all of the worker's leased jobs in one statement, waits with it. The store's own calls hold a budget row for milliseconds, so only a caller transaction that holds one for longer delays a heartbeat.

The model has the control epoch and a control row only in scenario Govern, which runs on the SQL Server lock modes (see the finding below), so it does not check the epoch lock of an Oracle T1 that carries a governance decision. On Oracle that lock is a `SHARE` table lock on `agent_control_epoch`, and T1 takes it before the segment row. The model does not prove this; two Oracle tests do. `AFundedReserve_ThatWaitsForTheEpoch_HoldsNoSegmentRow` holds a lift open and fails with ORA-00054 when the segment row is locked first. `AFundedReserve_TakesTheEpochBeforeTheSegmentRow_SoAMarkAndALiftInFlightDoNotDeadlockWithIt` runs the three-way race and fails with ORA-00060 when the epoch lock comes after the reserve's pause. If T1 asked for it while it held the segment row `FOR UPDATE`, a lift (holds the epoch row, waits for the control row), a cancel mark while the control is active (holds the control row, waits for the segment row), and T1 would form a cycle.

With wake-up hints on, Oracle's `DBMS_ALERT.SIGNAL` takes one lock per schema and holds it to the commit. The model has no such lock. A post asks for it after its last row lock. A continuation asks for it in its new segment's enqueue, as every due enqueue does, and then moves the run's signals and budget rows; no store transaction that holds one of those rows waits for the hint lock. Job rows are another matter, as they are on main: a workflow enqueue that sends a hint for one member and then locks the parent job rows of the next can deadlock with a post that has woken one of those parents, and with any caller transaction that sends a hint and then locks rows. Oracle ends one of them with ORA-00060.

### Finding: on SQL Server, T1's shared lock on the job row lets writers queue behind it

On SQL Server T1 holds the slot's job row in S, not in X as on Oracle. The claim and expiry read the job row `UPDLOCK, READPAST`, and U is compatible with S, so they do not skip the row: they take U and then wait at their `UPDATE` for T1's commit. Every SQL Server config passes with that wait. The Oracle rule still applies: a transaction that holds a budget row must not lock a job row after it. `mutants/reclaim-locks-job-sqlserver.cfg` (mutant `ReclaimLocksJob`, the sweeper reads the job row `UPDLOCK`) fails `NoDeadlock`. Its U request does not conflict with T1's S, but it queues behind a writer that does:

1. The lease of attempt 1 of `N` lapses, expiry retries `N`, and a worker claims attempt 2. Attempt 1 then claims `g1` for the slot (the decide checks only that the job row is `Leased`). Both attempts go to T1 and lock `W1` in S.
2. Attempt 2's T1 locks `N` in S and `B`, and passes its live read. Then its lease lapses. Expiry reads `N` `UPDLOCK, READPAST`, gets U, and its `UPDATE` waits for the S holders. Attempt 1's T1, queued before the expiry, also gets `N` in S. Attempt 2's T1 inserts the reservation line `V` and commits.
3. The reclaim sweeper sees `V`'s attempt as dead and locks `B`. It asks for `N` `UPDLOCK` and queues behind the expiry.
4. Attempt 1's T1 asks for `B`, which the sweeper holds. Deadlock.

This is the cycle that the planted test of the reclaim needed a queued heartbeat for. The store's reclaim reads the attempt with a plain scan before it locks anything, so it is safe.

### Finding: on SQL Server, a funded T1 must take the control epoch before the segment row

Scenario Govern adds the control epoch row `E` and one control row `K`. A T1 that funds a governance decision reads `E` in S. A lift writes `E` and then `K`. A cancel mark while the control is active reads `K` in S and then writes `W1`'s marker. With the epoch after the segment row (mutant `EpochAfterSegment`), `mutants/epoch-after-segment-sqlserver.cfg` fails `NoDeadlock`:

1. A lift takes `E` in X.
2. A mark while the control is active takes `K` in S. The lift asks for `K` and waits for the mark.
3. `N`'s T1 takes `W1` in S. The mark asks for `W1` in X and waits for T1.
4. T1 asks for `E` and waits for the lift. Deadlock.

This is the cycle of the Oracle finding above, on the SQL Server lock modes. `sqlserver-govern.cfg`, with the epoch first as the code has it, passes. The planted test that moves the epoch after the segment row failed only its wait observation: its three-way race test passed with the plant in place, so the model is the check that shows this cycle.

The control row adds no cycle of its own. A lift waits only for holders of `E` and `K`. The sessions that wait for a lift ask for `E` or `K` as their first lock, so they hold nothing while they wait. So no cycle goes through a lift. Without a lift, every lock on `K` is S, which never waits for S. This answers the design's question whether an S/S cycle through a queued lift needs `UPDLOCK` on the control row: it does not, as long as every transaction takes `K` or `E` first.

### Finding: on SQL Server, a run-scoped budget set must lock the job's parents before the budget row

A run-scoped `SetBudgetAsync` with a job locks the job's parent rows `UPDLOCK` and then the budget row. With the budget row first (mutant `SetParentsAfterBudget`), `mutants/set-parents-after-budget-sqlserver.cfg` fails `NoDeadlock`:

1. The set takes the inbox row, `W1` in S, and `B` in U.
2. `N`'s T1 takes `E`, `W1`, and `N` in S.
3. The lease lapses. Expiry reads `N` `UPDLOCK, READPAST`, gets U, and waits for T1 at its `UPDATE`.
4. The set asks for `N` `UPDLOCK` and waits for the expiry.
5. T1 asks for `B` and waits for the set. Deadlock.

With the parents first, as the code has it, `sqlserver-govern.cfg` passes.

### A post that loses to purge returns RunEnded

With purge holding the run's inbox row, a post that comes after purge sees the segment gone under the inbox row and returns `RunEnded`, and a post that comes first makes purge wait for its commit. Purge then deletes the segment, and the cascade removes the new signal with it. The run has ended, so no slot is left to consume it.

The post's foreign-key lock is held to commit, and at commit a deleted segment makes the post return `RunEnded`, not a foreign-key error (0340 to 0342). That check matters only for a purge without the inbox row, which Postgres allows. With both breaks (mutants `PostNoSegmentRecheck` and `PurgeNoInboxLock`), `mutants/post-no-segment-recheck-postgres.cfg` fails `RowsHaveSegment`: purge deletes `W1` and cascades `g1`, then the post of `g2` gets its `FOR KEY SHARE` and commits `g2` into the deleted segment. The database refuses that insert with a foreign-key error, which the design maps to `RunEnded`.

### Where the SQL Server code differs from the design and from this README's earlier text

The SQL Server branches now follow the code at the merge of #122. Writing them found these differences. Each is checked by the configs above, and none needs a code change for the rules the model holds:

- The SQL Server design and this README named `WITH (HOLDLOCK)` for T1's segment row. The code reads it `WITH (REPEATABLEREAD, ROWLOCK)` (`LockSegment`, `SqlServerJobStore.Budgets.cs:21-25`), whose comment says that `HOLDLOCK` would also lock the key range when the row is absent. For a row that exists, both take S to the commit, which is what the model has.
- This README named `UPDLOCK, ROWLOCK` for the inbox row lock. The code's take is an `UPDATE` of a `takes` counter (X to the commit), and only purge takes the inbox row `UPDLOCK, READPAST`. The design states the `UPDATE`. The model now asks for X; U was weaker only against other U requests, so every earlier SQL Server result still holds.
- The design and this README said that the release of a hold takes the inbox row. No adapter does: the release is the Core `RescheduleAsync` of the held successor (`AgentSlotRunner.cs:382`, `AgentControlSweep.cs:246`), one job row `UPDATE`. The model now releases that way on every adapter, and `NoLostWakeup` still holds: a post that commits after the release reads the hold and wakes its successor itself.
- The model's `DecideAsync` read the cancel marker before a claim and checked the slot's attempt and lease. Every adapter reads the slot with plain reads, reads no marker before a claim, and checks only that the job row is `Leased` and not cancel-requested (`EarlierHoldOrEnded`, `SqlServerJobStore.SignalInbox.cs:447-463`). The model now does the same.
- The model's `PostSignalAsync` inserted the signal and then woke the Wait holds' successors. Every adapter wakes first and then inserts (`SqlServerJobStore.SignalInbox.cs:22-63`). The model now does the same.
- On Postgres T1 takes the slot's job row `FOR SHARE` after the budget rows, while the Postgres cell of this table still says "a plain read in the model". The Postgres branch of the model was not changed in this pass.
- On SQL Server, the claim and expiry read job rows `UPDLOCK, READPAST`, which does not skip a row that T1 holds in S. The model had them skip it. They now take U and then wait at their `UPDATE` for T1, and every SQL Server config still passes.

## Mutants

Each mutant plants one break, and TLC shows that its rule fails. Each runs on the lock modes of the adapter in its name.

| Mutant config | Break | Rule that fails | Distinct states | Seconds |
|---|---|---|---|---|
| `post-reversed-postgres.cfg` | `PostSignalAsync` locks a hold successor's job row before the inbox row | `NoDeadlock` | 51,124 | 17 |
| `post-reversed-sqlserver.cfg` | the same, SQL Server modes | `NoDeadlock` | 57,542 | 9 |
| `post-reversed-oracle.cfg` | the same, Oracle modes | `NoDeadlock` | 50,940 | 42 |
| `decide-no-run-lock-postgres.cfg` | `DecideAsync` does not lock the inbox row | `OneDecisionPerSlot` | 398,320 | 28 |
| `decide-no-claim-check-postgres.cfg` | scenario Claim: the claim drops `consumed_by IS NULL` | none (pass, expected) | 5,245,302 | 419 |
| `decide-no-run-lock-no-claim-check-postgres.cfg` | scenario Claim: no inbox row lock in `DecideAsync`, and the claim drops `consumed_by IS NULL` | `SignalConsumedOnce` | 83,792 | 6 |
| `decide-no-marker-lock-postgres.cfg` | the hold path of `DecideAsync` reads the marker without a held lock | `NoAppendAfterCancel` | 12,623 | 1 |
| `decide-no-marker-lock-oracle.cfg` | the same, Oracle modes | `NoAppendAfterCancel` | 10,921 | 1 |
| `continue-no-marker-check-postgres.cfg` | `ContinueRunAsync` does not read the cancel marker | `NoAppendAfterCancel` | 9,621 | 1 |
| `reserve-budget-first-postgres.cfg` | T1 as designed: budget rows before the segment row | `NoDeadlock` | 365,518 | 37 |
| `reserve-budget-first-sqlserver.cfg` | the same, SQL Server modes | `NoDeadlock` | 393,268 | 114 |
| `reserve-budget-first-oracle.cfg` | the same, Oracle modes | none (pass, expected) | 896,513 | 120 |
| `append-no-marker-lock-postgres.cfg` | the append reads the marker without a held lock | `NoAppendAfterCancel` | 663,409 | 55 |
| `append-key-share-postgres.cfg` | the append reads the marker `FOR KEY SHARE`, with the plain `UPDATE` marker write | `NoAppendAfterCancel` | 14,619 | 7 |
| `expire-ignores-cancel-postgres.cfg` | expiry retries a cancel-requested job (no 0313 fix) | `NoAppendAfterCancel` | 7,931 | 1 |
| `cancel-in-one-transaction-postgres.cfg` | the member fan-out runs in the marker transaction | `NoDeadlock` | 64,082 | 4 |
| `post-no-run-lock-postgres.cfg` | `PostSignalAsync` does not lock the inbox row | `NoLostWakeup` | 74,037 | 9 |
| `post-no-recheck-postgres.cfg` | `PostSignalAsync` does not recheck the current segment under the lock | `NoStrandedSignal` | 66,663 | 8 |
| `post-no-segment-recheck-postgres.cfg` | scenario RollOver: `PostSignalAsync` does not return `RunEnded` at commit when purge deleted the segment, and purge takes no inbox row | `RowsHaveSegment` | 576,178 | 84 |
| `continue-fresh-id-postgres.cfg` | `ContinueRunAsync` mints a fresh segment id, not `Derive(N, "next")` | `AtMostOneLiveSegment` | 193,203 | 7 |
| `run-lock-on-workflows-postgres.cfg` | the earlier design: the run lock is the segment's `workflows` row | `PostDoesNotBlockAppend` | 228,666 | 42 |
| `run-lock-on-workflows-oracle.cfg` | the same, Oracle modes | `PostDoesNotBlockAppend` | 299,969 | 81 |
| `post-after-caller-append-postgres.cfg` | the caller transaction appends to the run before it posts | none (pass, expected) | 2,155,985 | 126 |
| `post-after-caller-append-sqlserver.cfg` | the same, SQL Server modes | `NoDeadlock` | 6,007 | 4 |
| `post-after-caller-append-oracle.cfg` | the same, Oracle modes | `NoDeadlock` | 2,381 | 1 |
| `purge-as-is-postgres.cfg` | purge statement 2 as written: no check for jobs after the row lock (issue 0350) | `RowsHaveSegment` | 99,340 | 7 |
| `purge-by-cascade-postgres.cfg` | purge leaves the reservation line and the budget row to the cascade (issue 0330) | `NoDeadlock` | 673,339 | 100 |
| `purge-updlock-sqlserver.cfg` | purge statement 2 locks the segment row `UPDLOCK`, as the earlier text of issue 0350 named | `NoDeadlock` | 383,849 | 53 |
| `purge-updlock-no-inbox-sqlserver.cfg` | the `UPDLOCK` purge with no inbox row, as in the purge of a plain Core workflow | `RowsHaveSegment` | 122,563 | 14 |
| `purge-no-inbox-lock-postgres.cfg` | purge statement 2 starts at the segment row, without the run's inbox row (also checks `RowsHaveSegment`) | none (pass, expected) | 930,671 | 150 |
| `purge-no-inbox-lock-sqlserver.cfg` | the same, SQL Server modes | `NoDeadlock` | 84,710 | 15 |
| `purge-no-inbox-lock-oracle.cfg` | the same, Oracle modes | `NoDeadlock` | 84,109 | 8 |
| `reclaim-locks-job-oracle.cfg` | scenario Drain, Oracle modes: the reclaim sweeper locks the reservation's job row after the budget row | `NoDeadlock` | 302,444 | 32 |
| `decide-no-marker-lock-sqlserver.cfg` | the hold path of `DecideAsync` reads the marker without a held lock, SQL Server modes | `NoAppendAfterCancel` | 13,531 | 2 |
| `decide-no-run-lock-sqlserver.cfg` | `DecideAsync` does not take the inbox row, SQL Server modes | `OneDecisionPerSlot` | 383,851 | 18 |
| `append-no-marker-lock-sqlserver.cfg` | the append reads the marker with a plain read (no `REPEATABLEREAD`), SQL Server modes | `NoAppendAfterCancel` | 831,952 | 38 |
| `continue-no-marker-lock-sqlserver.cfg` | scenario RollOver: `ContinueRunAsync` reads the marker with a plain read and refuses on it, SQL Server modes | `NoAppendAfterCancel` | 11,271 | 0 |
| `continue-no-run-lock-sqlserver.cfg` | scenario RollOver: `ContinueRunAsync` does not take the inbox row, SQL Server modes | `NoStrandedSignal` | 65,310 | 3 |
| `post-no-run-lock-sqlserver.cfg` | `PostSignalAsync` does not take the inbox row, SQL Server modes | `NoLostWakeup` | 75,299 | 10 |
| `run-lock-on-workflows-sqlserver.cfg` | the earlier design: the run lock is the segment's `workflows` row, SQL Server modes | `PostDoesNotBlockAppend` | 299,910 | 57 |
| `purge-by-cascade-sqlserver.cfg` | purge leaves the reservation line and the budget row to the cascade, SQL Server modes; it stands for a sweep that locks the reservations before the budget rows | `NoDeadlock` | 783,621 | 83 |
| `reclaim-locks-job-sqlserver.cfg` | scenario Drain, SQL Server modes: the reclaim sweeper reads the reservation's job row `UPDLOCK` after the budget row | `NoDeadlock` | 373,301 | 46 |
| `epoch-after-segment-sqlserver.cfg` | scenario Govern: a funded T1 takes the control epoch after the segment row | `NoDeadlock` | 19,850 | 1 |
| `set-parents-after-budget-sqlserver.cfg` | scenario Govern: a run-scoped budget set locks the budget row before the job's parent rows | `NoDeadlock` | 141,262 | 21 |

A failing config stops at the first violation that a TLC worker finds, so its distinct-state count changes from run to run.

`post-after-caller-append-postgres.cfg` passes because on Postgres the caller's `FOR SHARE` and the `FOR SHARE` of `DecideAsync` and `ContinueRunAsync` do not conflict, and Postgres row locks are not queued. The rule still applies on Postgres: a later caller write whose lock conflicts with `DecideAsync` or `ContinueRunAsync`, such as a job row write, can close the same cycle (inferred, not modeled). On SQL Server the cycle goes through the lock queue: the caller holds `W1` in S and waits for the inbox row, `DecideAsync` holds the inbox row and its S request on `W1` queues behind a waiting marker write, which waits for the caller. On Oracle, `W1` `FOR UPDATE` and the inbox row form a direct cycle.

`decide-no-claim-check-postgres.cfg` passes: while every decide holds the inbox row, the pending signals it reads cannot change before its claim, so the `consumed_by IS NULL` clause of the claim is defense in depth. Without the inbox row lock too, two slots claim one signal (`decide-no-run-lock-no-claim-check-postgres.cfg`).

The three faults that issue 0337 names are `post-reversed-*` (reversed lock order), `decide-no-run-lock-postgres` (a decide without the run lock), and `continue-no-marker-check-postgres` (a roll-over without the marker check).

The SQL Server mutants cover every Oracle mutant whose break has a SQL Server form, and the SQL Server lock choices that the model can express. These SQL Server choices are outside the model, and the store's planted tests check them instead:

- T1's segment row `HOLDLOCK` (a key-range lock): the model has no absent rows and no ranges.
- Access paths: `FORCESEEK` and `LOOP JOIN` hints, and scans that lock rows the statement does not need (the budget move, the reservation sums, the line key check). The model locks the rows a statement names, one row per step.
- Isolation levels: `SNAPSHOT` (3960 on a changed row), and the sums under `READCOMMITTEDLOCK`. Under RCSI a plain read in the model sees the latest committed row.
- A caller write that runs its inbox take after its savepoint, or that does not roll back to the savepoint: the model has no savepoints.
- The sweep of orphaned budgets taking a live job's budget rows: the model has one run-scoped budget row, owned by the segment.
- Budget keys locked out of ordinal order: the model has one budget row. `agents-budget` checks the sorted order (its mutant `unsorted-locks`).
- The `READUNCOMMITTED` no-inbox test of purge: `purge-no-inbox-lock-sqlserver.cfg` stands for a purge that skips the inbox row.

## Abstractions

- One run, two segments (`W1`, `W2`, and `W3` under one mutant), the slots `N`, `X = Derive(N, "next")`, `R`, and `Y = Derive(R, "next")`, two signals, one run-scoped budget row, and one reservation line. Two workers and two operator sessions. `MaxAttempts` is 2.
- Scenario `Wait`: `N` decides, dispatches, appends, and reports while two signals are posted, a hold is released, `W1` is cancelled, the lease lapses and expires, and a second attempt runs.
- Scenario `Drain`: the same slot while one signal is posted in a caller transaction that appends member `C`, `W1` is cancelled, the reclaim sweeper charges the reservation line of a dead attempt, and the drained segment is purged. Purge is split from `Wait` to bound the state space.
- Scenario `RollOver`: the roll-over slot `X` continues `W1` into `W2` while a signal is posted, `W1` is cancelled, a second attempt of `X` runs, `R` decides and dispatches, and `W1` is purged. `R` gets one attempt, and the cancel of `W2` is left out: a second attempt of a deciding slot and a cancel race are already checked on `N` in `Wait`.
- Scenario `Claim`: two slots of `W1`, `N` and `P`, decide at once while two signals are posted, and their leases lapse and expire. The woken hold successor `X` cannot be the second decider: it is scheduled only after `N` succeeds, so it never decides at the same time as `N`. `P`'s hold path has `N`'s shape and is not modeled: a `P` with no pending signal ends its attempt.
- A transaction does not roll back in the middle, and a worker crashes only between transactions. A rollback releases locks and creates no new wait. A caller append that the marker rejects rolls back the whole caller transaction, the post included.
- Postgres row locks are not queued, so a compatible request is granted while a conflicting one waits. SQL Server grants new requests in FIFO order and serves a conversion (a session that already holds a lock on the row) before them. Oracle row locks are exclusive, and a child insert waits only for an uncommitted delete of the parent row (inferred from Oracle documentation, not measured).
- On SQL Server and Oracle, a delete of a parent row with `ON DELETE CASCADE` waits for an uncommitted child insert. The model shows this as a lock that the post's signal insert holds on the segment row and that conflicts only with the delete (inferred, not measured). On SQL Server that lock does not make a later request of the post on the segment row a conversion, because the real post holds no lock on that row after its insert.
- Purge waits at its row locks. The issue 0350 fix skips a locked row instead (`READPAST` on SQL Server, `SKIP LOCKED` on Postgres and Oracle) and leaves it to a later sweep. The model keeps the wait, because every run with the skip is already a run of the model: a lock that is free is granted in the same step, and a skipped row is a purge that runs statement 2 for that segment later, which the model also explores. A skip only removes waits, so it cannot add a deadlock or a broken rule. The purge counterexamples of the decided design wait at a later step, the delete or the cascade, which the skip does not change. `PurgeAsIs` models the statement as written, which waits.
- Only the first T1 of a scenario inserts the reservation line `V`. A later attempt's line has the same lock shape. Settle and release lock the budget row and then the reservation line, as reclaim does, so only reclaim is modeled.
- SQLite (`BEGIN IMMEDIATE`) and In-Memory (`_gate`) have one writer at a time. They cannot deadlock, and every operation is atomic, so they are not modeled.
- Signal dedupe, the inbox cap, the per-run HMAC key, the state blobs, the index rows, and the audit rows are not modeled. Only their locks would matter, and the inbox row already serializes them.
- The caller transaction of the post of `g1` appends a member with no parents to the run's current segment. Its member insert takes a new key, and the marker-read lock covers its foreign-key check. In `Drain` the member is the job row `C`. In `Wait` it is not a row, to bound the state space: only its marker-read lock is kept.
- `HoldAsync` has the lock shape of the hold path of `DecideAsync`, and `DenySignalAsync` and `ExpireSignalsAsync` write only signal rows after the inbox row, as the claim of `DecideAsync` does, so the model has no actions of their own for them.
- The inbox row is never deleted: it belongs to the run, and the end of a run is not modeled. Purge locks it but does not delete it.
- An insert of a member that already exists ends at the plain existence read (`JobExistsAsync`) with `DuplicateMember`, before any lock, as the Core append does.
- The Postgres and Oracle branches of the Agents actions cite the design documents. The SQL Server branches state the locks of `SqlServerJobStore` at the merge of #122 and cite its lines. The Core actions and the 0311 marker read and write cite main `2612754`, and expiry cites main `0b3c06d`.
- On SQL Server, a Core job row write reads the row `WITH (UPDLOCK)` and then `UPDATE`s it, or is one plain `UPDATE`. The model asks for X at once. The U request waits for the same X and U holders, in the same queue order, as the X request, and the conversion to X then waits only for S holders, so the two orders reach the same waits, with one exception that the model does state: the claim and expiry read with `UPDLOCK, READPAST`, which passes a row that T1 holds in S. The model gives them U on that row and then queues their conversion to X behind T1.
- On SQL Server, the parent row lock of a Core enqueue or append is `UPDLOCK` only (`EnqueueCoreAsync`, `SqlServerJobStore.cs:434`), so the model gives it U, which T1's shared lock on the job row lets through.
- On SQL Server, T1 reads the job row `WITH (REPEATABLEREAD, ROWLOCK)` with the predicates `state = 2 AND attempt = @attempt AND lease_expiry > @leaseNow`. The model holds the lock whether the row qualifies or not. The store's T1 ends `AttemptNotLive` when the row does not qualify, so the lock is held at most for that short rest of the transaction.
- On SQL Server, the inbox take is an `UPDATE` that inserts the row on its first take and retries a lost insert (2627 or 2601), up to 5 times. The model's inbox row always exists, so the insert and the retry are left out. Purge takes the inbox row `UPDLOCK, READPAST`, and the segment row `XLOCK, READPAST`. The model keeps the wait, as the purge bullet above says. The `READUNCOMMITTED` no-inbox test of purge is modeled as the purge that always takes the inbox row, and mutant `PurgeNoInboxLock` stands for a purge that does not.
- On SQL Server, the post's wake finds the Wait holds with a read that takes no lock and then writes each successor's job row in id order. In a caller transaction every Agents write runs its inbox take first and then a savepoint, so a rejected write rolls back to the savepoint and keeps the inbox row; the model rolls back the whole caller transaction instead, which releases more locks and adds no wait.
- Scenario Govern runs only on the SQL Server lock modes. It has the control epoch row `E` and one control row `K`, and leaves out the apply of a control, the job that a lift or an apply enqueues, the wake and the cancel while the control is active (their job row writes have the shape of the hold release and `CancelJob`, and the control row they take first adds no cycle: see the finding below), and the approval and audit rows of a decision, which are new keys under T1's locks. Every T1 in Govern funds a decision. The run-scoped budget set's job is a child of `N`, and its enqueue after the set, which locks `N` again and inserts a new key, is left out.
- On SQL Server, expiry writes its transition rows before its `UPDATE`s, and their foreign-key check scans `jobs` with short S locks (the comment at `SqlServerJobStore.cs:1548-1553`). The model leaves that scan out. It keeps no lock, but it can wait for any session that holds a job row in X, so a cycle through it is not checked here.
