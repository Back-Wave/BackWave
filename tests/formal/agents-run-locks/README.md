# Agents run-row lock orders (issue 0337)

`AgentRunLocks.tla` checks the lock orders that BackWave Agents adds (ADR 0063), before any SQL adapter implements them. Each step is one row lock or one statement. Writes apply at commit, so a plain read sees only committed rows. The spec header lists the lock modes per adapter and the isolation rules.

The model covers these operations:

- `PostSignalAsync`
- `DecideAsync`
- `ContinueRunAsync`
- the dispatch decision transaction T1: the budget rows, then the decision insert with its attempt-live read
- the release of a hold by reschedule
- a caller transaction that posts a signal and appends a member to the run
- the Core operations that the agents operations race: the slot's append with the issue 0311 marker check, the fenced outcome report with its child latches, CancelJob, ExpireLeases with the issue 0313 fix, the cancel of a segment with the 0311 marker, and purge

## Run the check

```sh
tests/formal/agents-run-locks/check.sh            # the adapter configs
tests/formal/agents-run-locks/check.sh --mutants  # the planted breaks
tests/formal/agents-run-locks/check.sh --all
```

`tests/formal/tlc.sh` runs one TLC process at a time on the machine. Each config's first line, `\* expect: pass` or `\* expect: <Rule>`, says what the config must end with.

## Rules

| Rule | Property | Harm |
|---|---|---|
| `NoDeadlock` | No cycle of sessions that wait for each other. On SQL Server, a request also waits for an earlier conflicting request in the row's queue. | The database kills one transaction as a deadlock victim. |
| `SignalConsumedOnce` | A slot has one decision: at most one claimed signal, and never a claim and a hold. A signal has one `consumed_by`. | A signal is consumed and then lost, or two attempts act on different signals. |
| `AtMostOneLiveSegment` | A run has one segment without a continue successor, and a continued segment runs only its roll-over slot. | One run does work in two segments. |
| `NoAppendAfterCancel` | No commit adds live work after the cancel marker: an append into a marked segment, a new segment from a marked one, or a retry of a cancel-requested job. | Cancelled work runs. |
| `NoLostWakeup` | A Wait hold never sleeps while its segment has a pending signal. | A run waits for a signal that already arrived. |
| `NoStrandedSignal` | An unconsumed signal never stays in a segment that has a successor. | A signal posted during a roll-over is never consumed. |
| `PostDoesNotBlockAppend` | A signal post or a hold release never blocks the marker read or the foreign-key check of an append, the hold successor's append included (0340 to 0342 acceptance). The locks of a caller's own append in the post's transaction do not count. | An append waits for an unrelated inbox operation. |

## Lock order per adapter

Every adapter follows one order inside a run:

1. The run's inbox row: a row of its own, keyed by the run, not a `workflows` row (ADR 0063).
2. The segment's `workflows` row. The old segment comes before the new segment.
3. Job rows: a parent before its children, and rows at one level in sorted job id order. This is the Core rule of issue 0032.
4. Signal rows, in `sequence` order.
5. Budget anchor rows, in sorted `budget_key` order.
6. Inserts of new keys: signals, holds, reservation lines, the decision row, members, and the new segment.

`PostSignalAsync`, `DecideAsync`, `ContinueRunAsync`, and hold release take the inbox row first. `DecideAsync` and `ContinueRunAsync` then read the 0311 marker on the `workflows` row under the append's marker-read lock: `DecideAsync` only on its hold path, where it appends the hold successor. `PostSignalAsync` and hold release never lock a `workflows` row. The dispatch transaction T1 locks the segment's `workflows` row before the budget rows (see the finding below). The operations that take no inbox row start at the `workflows` row (the 0311 marker write, the append, and purge statement 2) or touch only job rows (claim, the outcome report, expiry, `CancelJob`, and purge statement 1). Purge statement 2 deletes the `workflows` row first, and the delete cascades into the segment's signals, holds, reservation lines, and run-scoped budget row. It does not touch the inbox row, which belongs to the run.

Inside a caller transaction, `PostSignalAsync` comes before any other write to that run's rows, so the caller takes the inbox row first like every other transaction. A caller that appends to the run and then posts takes the `workflows` row before the inbox row. On Oracle that deadlocks with `DecideAsync` or `ContinueRunAsync`, and on SQL Server with those and a queued marker write (mutant `PostAfterCallerAppend`).

The 0311 cancel commits the marker in its own transaction, a plain `UPDATE` of the `workflows` row. Then it cancels each member in its own `CancelJobAsync` transaction. Do not do the member fan-out in the marker transaction in job id order: it deadlocks with an outcome report that locks the parent and then the child (mutant `CancelInOneTransaction`).

| Step | Postgres | SQL Server | Oracle |
|---|---|---|---|
| Inbox row lock of `PostSignalAsync`, `DecideAsync`, `ContinueRunAsync`, hold release | `FOR NO KEY UPDATE` | `UPDLOCK, ROWLOCK` | `FOR UPDATE` |
| 0311 marker write (`MarkWorkflowCancelledAsync`), its own transaction | plain `UPDATE`, which takes `FOR NO KEY UPDATE` | plain `UPDATE` (X) | plain `UPDATE` (X) |
| 0311 marker read (`LockAppendTargetAsync`) of an append, of the hold successor's append in `DecideAsync`, and of `ContinueRunAsync`, held to commit | `FOR SHARE`. It conflicts with the `FOR NO KEY UPDATE` of the plain `UPDATE`. `FOR KEY SHARE` would not (mutant `AppendKeyShare`). | `WITH (REPEATABLEREAD, ROWLOCK)` shared read. READ_COMMITTED_SNAPSHOT takes no lock on a plain read. | `FOR UPDATE` |
| T1, first lock: the segment row | `FOR KEY SHARE` | `WITH (HOLDLOCK)` shared read | `FOR UPDATE` |
| Budget anchors | `FOR UPDATE`, sorted | `UPDLOCK, ROWLOCK`, sorted | `FOR UPDATE`, sorted |
| Job rows | `FOR UPDATE` | `UPDLOCK` or `UPDATE` | `FOR UPDATE` |
| SQLite, In-Memory | one writer (`BEGIN IMMEDIATE`, `_gate`): no lock order | | |

The marker rows cite main `2612754`: Postgres `PostgresJobStore.cs:2869` and `2886`, SQL Server `SqlServerJobStore.cs:2956` and `2974`, Oracle `OracleJobStore.cs:3143` and `3160`.

Because the inbox row is not the `workflows` row, a held signal post or hold release never makes an append wait, on any adapter. The earlier design locked the segment's `workflows` row as the run row (mutant `RunLockOnWorkflows`). With the merged 0311 code, its post then blocks the append's marker read on Postgres too: `FOR NO KEY UPDATE` conflicts with `FOR SHARE`. On Oracle the append's `FOR UPDATE` waits for it as before.

## Results

TLC 1.7.4 through `tlc.sh` (5 workers on 10 cores, 4 GB heap, Temurin 21), `-deadlock` (deadlock is the `NoDeadlock` invariant) and `-checkpoint 0`, with symmetry over the two operator sessions. Measured on 2026-12-13 on a shared Mac with load averages between 11 and 76, so the wall-clock seconds are only a rough guide.

| Config | Adapter | Scenario | Expect | Result | Distinct states | Seconds |
|---|---|---|---|---|---|---|
| `postgres-wait.cfg` | Postgres | Wait | pass | pass | 2,199,694 | 58 |
| `postgres-drain.cfg` | Postgres | Drain | pass | pass | 381,198 | 10 |
| `postgres-rollover.cfg` | Postgres | RollOver | pass | pass | 6,023,681 | 139 |
| `sqlserver-wait.cfg` | SQL Server | Wait | pass | pass | 2,345,236 | 65 |
| `sqlserver-drain.cfg` | SQL Server | Drain | pass | pass | 398,843 | 10 |
| `sqlserver-rollover.cfg` | SQL Server | RollOver | pass | pass | 6,319,241 | 197 |
| `oracle-wait.cfg` | Oracle | Wait | pass | pass | 1,992,646 | 85 |
| `oracle-drain.cfg` | Oracle | Drain | pass | pass | 364,398 | 9 |
| `oracle-rollover.cfg` | Oracle | RollOver | pass | pass | 6,023,681 | 211 |

Every rule, `PostDoesNotBlockAppend` included, holds on every adapter. A plain `UPDATE` marker write is safe on Postgres because the append reads the marker `FOR SHARE`.

### Finding: the dispatch transaction T1 as designed can deadlock with purge

As designed (agents-0008), T1 first locks the budget rows and then inserts the decision row, whose foreign-key check takes a lock on the segment row. Purge takes the segment row first, then cascades into the run-scoped budget row. That is a cycle. Counterexample from `mutants/reserve-budget-first-postgres.cfg`, 33 states:

1. `N` (attempt 1) decides and claims `g1`.
2. T1 locks the budget row `B`, and its attempt-live read passes.
3. The lease lapses. Expiry retries `N`, attempt 2 lapses too, and expiry dead-letters it. `W1` is now drained.
4. Purge deletes the job rows, locks `W1` for the delete, and cascades to `g1`. Then it waits for `B`, which T1 holds.
5. T1 asks for the foreign-key lock on `W1`, which purge holds. Deadlock.

The same cycle shows on SQL Server (35 states) and Oracle. In practice the T1 transaction must stay open for the purge retention window, so it is rare. The database then picks a victim, and T1 would fail `AttemptNotLive` anyway. The smallest fix is that T1 locks the segment row first, in the foreign-key mode, and holds it to commit (the table row "T1, first lock"). All configs above model the fixed order.

## Mutants

Each mutant plants one break, and TLC shows that its rule fails. All run on the Postgres lock modes unless the name says otherwise.

| Mutant config | Break | Rule that fails | Distinct states | Seconds |
|---|---|---|---|---|
| `post-reversed-postgres.cfg` | `PostSignalAsync` locks a hold successor's job row before the inbox row | `NoDeadlock` | 35,533 | 4 |
| `post-reversed-sqlserver.cfg` | the same, SQL Server modes | `NoDeadlock` | 42,154 | 5 |
| `post-reversed-oracle.cfg` | the same, Oracle modes | `NoDeadlock` | 34,239 | 4 |
| `decide-no-run-lock-postgres.cfg` | `DecideAsync` does not lock the inbox row | `SignalConsumedOnce` | 223,030 | 5 |
| `continue-no-marker-check-postgres.cfg` | `ContinueRunAsync` does not read the cancel marker | `NoAppendAfterCancel` | 11,733 | 2 |
| `reserve-budget-first-postgres.cfg` | T1 as designed: budget rows before the segment row | `NoDeadlock` | 186,895 | 12 |
| `reserve-budget-first-sqlserver.cfg` | the same, SQL Server modes | `NoDeadlock` | 195,244 | 14 |
| `reserve-budget-first-oracle.cfg` | the same, Oracle modes | `NoDeadlock` | 191,441 | 13 |
| `append-no-marker-lock-postgres.cfg` | the append reads the marker without a held lock | `NoAppendAfterCancel` | 410,501 | 8 |
| `append-key-share-postgres.cfg` | the append reads the marker `FOR KEY SHARE`, with the plain `UPDATE` marker write | `NoAppendAfterCancel` | 16,954 | 2 |
| `expire-ignores-cancel-postgres.cfg` | expiry retries a cancel-requested job (no 0313 fix) | `NoAppendAfterCancel` | 8,836 | 2 |
| `cancel-in-one-transaction-postgres.cfg` | the member fan-out runs in the marker transaction | `NoDeadlock` | 71,518 | 3 |
| `post-no-run-lock-postgres.cfg` | `PostSignalAsync` does not lock the inbox row | `NoLostWakeup` | 34,302 | 4 |
| `post-no-recheck-postgres.cfg` | `PostSignalAsync` does not recheck the current segment under the lock | `NoStrandedSignal` | 30,186 | 2 |
| `continue-fresh-id-postgres.cfg` | `ContinueRunAsync` mints a fresh segment id, not `Derive(N, "next")` | `AtMostOneLiveSegment` | 202,751 | 4 |
| `run-lock-on-workflows-postgres.cfg` | the earlier design: the run lock is the segment's `workflows` row | `PostDoesNotBlockAppend` | 114,758 | 4 |
| `run-lock-on-workflows-oracle.cfg` | the same, Oracle modes | `PostDoesNotBlockAppend` | 118,094 | 5 |
| `post-after-caller-append-postgres.cfg` | the caller transaction appends to the run before it posts | none (pass, expected) | 2,119,517 | 76 |
| `post-after-caller-append-sqlserver.cfg` | the same, SQL Server modes | `NoDeadlock` | 3,891 | 3 |
| `post-after-caller-append-oracle.cfg` | the same, Oracle modes | `NoDeadlock` | 1,050 | 1 |

A failing config stops at the first violation that a TLC worker finds, so its distinct-state count changes from run to run. `append-key-share-postgres.cfg` ended at 14,642 states on another run.

`post-after-caller-append-postgres.cfg` passes because on Postgres the caller's `FOR SHARE` and the `FOR SHARE` of `DecideAsync` and `ContinueRunAsync` do not conflict, and Postgres row locks are not queued. The rule still applies on Postgres: a later caller write whose lock conflicts with `DecideAsync` or `ContinueRunAsync`, such as a job row write, can close the same cycle (inferred, not modeled). On SQL Server the cycle goes through the lock queue: the caller holds `W1` in S and waits for the inbox row, `DecideAsync` holds the inbox row and its S request on `W1` queues behind a waiting marker write, which waits for the caller. On Oracle, `W1` `FOR UPDATE` and the inbox row form a direct cycle.

The three faults that issue 0337 names are `post-reversed-*` (reversed lock order), `decide-no-run-lock-postgres` (a decide without the run lock), and `continue-no-marker-check-postgres` (a roll-over without the marker check).

## Abstractions

- One run, two segments (`W1`, `W2`, and `W3` under one mutant), the slots `N`, `X = Derive(N, "next")`, `R`, and `Y = Derive(R, "next")`, two signals, and one run-scoped budget row. Two workers and two operator sessions. `MaxAttempts` is 2.
- Scenario `Wait`: `N` decides, dispatches, appends, and reports while two signals are posted, a hold is released, `W1` is cancelled, the lease lapses and expires, and a second attempt runs.
- Scenario `Drain`: the same slot while one signal is posted, `W1` is cancelled, and the drained segment is purged. Purge is split from `Wait` to bound the state space.
- Scenario `RollOver`: the roll-over slot `X` continues `W1` into `W2` while a signal is posted, `W1` is cancelled, a second attempt of `X` runs, `R` decides and dispatches, and `W1` is purged. `R` gets one attempt, and the cancel of `W2` is left out: a second attempt of a deciding slot and a cancel race are already checked on `N` in `Wait`.
- A transaction does not roll back in the middle, and a worker crashes only between transactions. A rollback releases locks and creates no new wait.
- Postgres row locks are not queued, so a compatible request is granted while a conflicting one waits. SQL Server grants in FIFO order. Oracle row locks are exclusive, and a child insert waits only for an uncommitted delete of the parent row (inferred from Oracle documentation, not measured).
- SQLite (`BEGIN IMMEDIATE`) and In-Memory (`_gate`) have one writer at a time. They cannot deadlock, and every operation is atomic, so they are not modeled.
- Signal dedupe, the inbox cap, the per-run HMAC key, the state blobs, the index rows, and the audit rows are not modeled. Only their locks would matter, and the inbox row already serializes them.
- The caller transaction of the post of `g1` appends a member with no parents to the run's current segment. The model keeps only that append's marker-read lock on the `workflows` row: its member insert takes a new key, and its foreign-key check is covered by the marker-read lock. The caller write changes no modeled state.
- The inbox row is never deleted: it belongs to the run, and the end of a run is not modeled.
- An insert of a member that already exists ends at the plain existence read (`JobExistsAsync`) with `DuplicateMember`, before any lock, as the Core append does.
- No Agents adapter code exists yet. Each Agents action cites the design document. The Core actions and the 0311 marker read and write cite main `2612754`.
