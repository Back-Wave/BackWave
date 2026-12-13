# Agents run-row lock orders (issue 0337)

`AgentRunLocks.tla` checks the lock orders that BackWave Agents adds (ADR 0063), before any SQL adapter implements them. Each step is one row lock or one statement. Writes apply at commit, so a plain read sees only committed rows. The spec header lists the lock modes per adapter and the isolation rules.

The model covers these operations:

- `PostSignalAsync`
- `DecideAsync`
- `ContinueRunAsync`
- the dispatch decision transaction T1: the budget rows, then the decision insert with its attempt-live read
- the release of a hold by reschedule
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
| `PostDoesNotBlockAppend` | A signal post or a hold release never blocks the marker read or the foreign-key check of an append (0340 to 0342 acceptance). | An append waits for an unrelated inbox operation. |

## Lock order per adapter

Every adapter follows one order inside a run:

1. The segment's `workflows` row (the run row). The old segment comes before the new segment.
2. Job rows: a parent before its children, and rows at one level in sorted job id order. This is the Core rule of issue 0032.
3. Signal rows, in `sequence` order.
4. Budget anchor rows, in sorted `budget_key` order.
5. Inserts of new keys: signals, holds, reservation lines, the decision row, members, and the new segment.

Every Agents operation takes the run row first. This includes the dispatch transaction T1: it locks the segment row before the budget rows (see the finding below). The operations that do not take the run row touch only job rows: claim, the outcome report, expiry, CancelJob, and purge statement 1. Purge statement 2 deletes the run row first, and the delete cascades into the segment's signals, holds, reservation lines, and run-scoped budget row.

The 0311 cancel commits the marker in its own transaction under the run row. Then it cancels each member in its own `CancelJobAsync` transaction. Do not do the member fan-out in the marker transaction in job id order: it deadlocks with an outcome report that locks the parent and then the child (mutant `CancelInOneTransaction`).

| Step | Postgres | SQL Server | Oracle |
|---|---|---|---|
| Run-row lock of `PostSignalAsync`, `DecideAsync`, `ContinueRunAsync`, hold release | `FOR NO KEY UPDATE` | `UPDLOCK, ROWLOCK` | `FOR UPDATE` |
| 0311 marker write | `SELECT ... FOR UPDATE`, then `UPDATE`. A plain `UPDATE` takes only `FOR NO KEY UPDATE`, which does not conflict with the append's `FOR KEY SHARE` (mutant `MarkerNoKeyLock`). | `UPDATE` (X) | `UPDATE` |
| 0311 marker read of an append, held to commit | `FOR KEY SHARE` | `WITH (HOLDLOCK)` shared read. READ_COMMITTED_SNAPSHOT takes no lock on a plain read. | `FOR UPDATE` |
| T1, first lock: the segment row | `FOR KEY SHARE` | `WITH (HOLDLOCK)` shared read | `FOR UPDATE` |
| Budget anchors | `FOR UPDATE`, sorted | `UPDLOCK, ROWLOCK`, sorted | `FOR UPDATE`, sorted |
| Job rows | `FOR UPDATE` | `UPDLOCK` or `UPDATE` | `FOR UPDATE` |
| SQLite, In-Memory | one writer (`BEGIN IMMEDIATE`, `_gate`): no lock order | | |

Oracle has no shared row lock. Its append must read the marker `FOR UPDATE`, so a held signal post or `DecideAsync` makes the append wait until that short transaction commits. This is a wait, not a deadlock. The 0342 acceptance clause "a held signal post does not block an append's foreign-key check" holds for the foreign-key check itself, but the 0311 marker read waits. `oracle-wait-append-waits-for-post.cfg` shows it.

## Results

TLC 1.7.4 through `tlc.sh` (5 workers on 10 cores, 4 GB heap), `-deadlock` (deadlock is the `NoDeadlock` invariant) and `-checkpoint 0`, with symmetry over the two operator sessions. Measured on 2026-12-13 on a shared Mac with load averages between 25 and 230, so the wall-clock seconds are only a rough guide.

| Config | Adapter | Scenario | Expect | Result | Distinct states | Seconds |
|---|---|---|---|---|---|---|
| `postgres-wait.cfg` | Postgres | Wait | pass | pass | 1,679,428 | 40 |
| `postgres-drain.cfg` | Postgres | Drain | pass | pass | 296,972 | 7 |
| `postgres-rollover.cfg` | Postgres | RollOver | pass | pass | 5,305,520 | 112 |
| `sqlserver-wait.cfg` | SQL Server | Wait | pass | pass | 1,963,398 | 69 |
| `sqlserver-drain.cfg` | SQL Server | Drain | pass | pass | 327,974 | 9 |
| `sqlserver-rollover.cfg` | SQL Server | RollOver | pass | pass | 5,558,719 | 133 |
| `oracle-wait.cfg` | Oracle | Wait | pass | pass | 1,385,094 | 26 |
| `oracle-drain.cfg` | Oracle | Drain | pass | pass | 282,815 | 198 (most of it waiting for the TLC lock) |
| `oracle-rollover.cfg` | Oracle | RollOver | pass | pass | 5,305,520 | 115 |
| `oracle-wait-append-waits-for-post.cfg` | Oracle | Wait | `PostDoesNotBlockAppend` | `PostDoesNotBlockAppend` | 114,545 | 3 |

The Oracle pass configs leave out `PostDoesNotBlockAppend`. Every other rule holds on every adapter.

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
| `post-reversed-postgres.cfg` | `PostSignalAsync` locks a signal row before the run row | `NoDeadlock` | 21,561 | 2 |
| `post-reversed-sqlserver.cfg` | the same, SQL Server modes | `NoDeadlock` | 28,039 | 7 |
| `post-reversed-oracle.cfg` | the same, Oracle modes | `NoDeadlock` | 20,662 | 2 |
| `decide-no-run-lock-postgres.cfg` | `DecideAsync` does not lock the run row | `SignalConsumedOnce` | 157,992 | 5 |
| `continue-no-marker-check-postgres.cfg` | `ContinueRunAsync` does not check the cancel marker | `NoAppendAfterCancel` | 6,779 | 2 |
| `reserve-budget-first-postgres.cfg` | T1 as designed: budget rows before the segment row | `NoDeadlock` | 143,778 | 17 |
| `reserve-budget-first-sqlserver.cfg` | the same, SQL Server modes | `NoDeadlock` | 154,912 | 16 |
| `reserve-budget-first-oracle.cfg` | the same, Oracle modes | `NoDeadlock` | 142,303 | 13 |
| `append-no-marker-lock-postgres.cfg` | the append reads the marker without a held lock | `NoAppendAfterCancel` | 377,496 | 8 |
| `marker-no-key-lock-postgres.cfg` | the marker write is a plain `UPDATE` (`FOR NO KEY UPDATE`) | `NoAppendAfterCancel` | 391,707 | 9 |
| `expire-ignores-cancel-postgres.cfg` | expiry retries a cancel-requested job (no 0313 fix) | `NoAppendAfterCancel` | 8,504 | 1 |
| `cancel-in-one-transaction-postgres.cfg` | the member fan-out runs in the marker transaction | `NoDeadlock` | 45,365 | 2 |
| `post-no-run-lock-postgres.cfg` | `PostSignalAsync` does not lock the run row | `NoLostWakeup` | 15,653 | 3 |
| `post-no-recheck-postgres.cfg` | `PostSignalAsync` does not recheck the current segment under the lock | `NoStrandedSignal` | 20,860 | 3 |
| `continue-fresh-id-postgres.cfg` | `ContinueRunAsync` mints a fresh segment id, not `Derive(N, "next")` | `AtMostOneLiveSegment` | 110,210 | 3 |

The three faults that issue 0337 names are `post-reversed-*` (reversed lock order), `decide-no-run-lock-postgres` (a decide without the run lock), and `continue-no-marker-check-postgres` (a roll-over without the marker check).

## Abstractions

- One run, two segments (`W1`, `W2`, and `W3` under one mutant), the slots `N`, `X = Derive(N, "next")`, `R`, and `Y = Derive(R, "next")`, two signals, and one run-scoped budget row. Two workers and two operator sessions. `MaxAttempts` is 2.
- Scenario `Wait`: `N` decides, dispatches, appends, and reports while two signals are posted, a hold is released, `W1` is cancelled, the lease lapses and expires, and a second attempt runs.
- Scenario `Drain`: the same slot while one signal is posted, `W1` is cancelled, and the drained segment is purged. Purge is split from `Wait` to bound the state space.
- Scenario `RollOver`: the roll-over slot `X` continues `W1` into `W2` while a signal is posted, `W1` is cancelled, a second attempt of `X` runs, `R` decides and dispatches, and `W1` is purged. `R` gets one attempt, and the cancel of `W2` is left out: a second attempt of a deciding slot and a cancel race are already checked on `N` in `Wait`.
- A transaction does not roll back in the middle, and a worker crashes only between transactions. A rollback releases locks and creates no new wait.
- Postgres row locks are not queued, so a compatible request is granted while a conflicting one waits. SQL Server grants in FIFO order. Oracle row locks are exclusive, and a child insert waits only for an uncommitted delete of the parent row (inferred from Oracle documentation, not measured).
- SQLite (`BEGIN IMMEDIATE`) and In-Memory (`_gate`) have one writer at a time. They cannot deadlock, and every operation is atomic, so they are not modeled.
- Signal dedupe, the inbox cap, the per-run HMAC key, the state blobs, the index rows, and the audit rows are not modeled. Only their locks would matter, and the run row already serializes them.
- No adapter code exists yet. Each action cites the design document. The Core actions cite the Postgres adapter at main `4af8ba8`.
