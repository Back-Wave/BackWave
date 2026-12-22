# Agents budget reservation (issue 0338)

`AgentBudget.tla` checks the budget reservation protocol of BackWave Agents (agents-0008, ADR 0063), before any adapter implements it. Each step is one row lock or one statement. Writes apply at commit, so a plain read sees only committed rows.

The model covers:

- reserve: lock the matched budget rows in sorted key order, sum the live bounds under the locks, check each Hard line and the attempt-live read, insert the lines, all or nothing
- settle: a once-only CAS that charges the actual, and corrects a reclaim at the bound to the actual
- release of a call that was never dispatched
- the reclaim sweeper, which charges the reservation of a dead attempt at its bound
- lease lapse and expiry, claim, and the fenced outcome
- the operator requeue that resets `attempt` to 0

Settle, release, and the reclaim lock the budget rows in the same sorted order, then the reservation row.

## Run the check

```sh
tests/formal/agents-budget/check.sh            # the configs at the top level
tests/formal/agents-budget/check.sh --mutants  # the planted breaks
tests/formal/agents-budget/check.sh --all
```

## Rules

| Rule | Property | Harm |
|---|---|---|
| `HardSafety` | `consumed` plus the live bounds never pass a Hard limit, when every caller bound holds. | A Hard budget overspends. |
| `ChargeOnce` | Each reservation is charged once: its actual when settled (also after a reclaim), its bound when reclaimed, and nothing otherwise. `consumed` is the sum of those charges. | A call is charged twice, or not at all. |
| `NoDeadlock` | No cycle of sessions that wait for each other. | The database kills one transaction as a deadlock victim. |
| `ReserveOnlyLive` | A reservation is inserted only by the attempt that holds the live lease. With `MaxLives = 1` it reads the predicate that guards the insert, so it fails only when that guard is gone (`no-live-check.cfg`) or with `MaxLives = 2`. | A lease-lost zombie reserves and dispatches. |
| `ReclaimSeesDeadAttempt` | The store sees every truly dead attempt's reservation as dead. It can fail only with `MaxLives = 2`: with one life the store's attempt is the true attempt, so the rule is true by construction, and `budget.cfg` does not check it. | Reclaim waits for a reservation that it should charge now. |
| `NoLeak` (temporal) | Every reservation of a dead attempt is reclaimed, settled, or released in the end. Needs a sweeper that keeps running, leases that lapse and expire, and open transactions that finish. | A bound stays reserved forever and the budget denies. |

## Results

TLC 1.7.4 through `tlc.sh` (5 workers on 10 cores, 4 GB heap), `-deadlock` (deadlock is the `NoDeadlock` invariant) and `-checkpoint 0`. The safety configs use symmetry over the two workers. The liveness configs do not, because TLC's liveness check is not sound under symmetry. Measured again on 2026-12-13 on a shared Mac, so the wall-clock seconds are only a rough guide. The seconds count from when the run takes the TLC lock.

| Config | Slots | `MaxLives` | Rules | Expect | Result | Distinct states | Seconds |
|---|---|---|---|---|---|---|---|
| `budget.cfg` | `J1`, `J2` | 1 | `NoDeadlock`, `HardSafety`, `ChargeOnce`, `ReserveOnlyLive` | pass | pass | 11,949,642 | 161 |
| `liveness.cfg` | `J1` | 1 | `NoLeak` | pass | pass | 23,419 | 2 |
| `requeue.cfg` | `J1` | 2 | `NoDeadlock`, `HardSafety`, `ChargeOnce` | pass | pass | 1,011,822 | 18 |
| `requeue-liveness.cfg` | `J1` | 2 | `NoLeak` | pass | pass | 1,989,700 | 476 |
| `requeue-fence.cfg` | `J1`, `J2` | 2 | `ReserveOnlyLive` | `ReserveOnlyLive` | `ReserveOnlyLive` | 7,731 | 0 |
| `requeue-reclaim.cfg` | `J1`, `J2` | 2 | `ReclaimSeesDeadAttempt` | `ReclaimSeesDeadAttempt` | `ReclaimSeesDeadAttempt` | 5,794 | 0 |

The liveness configs and `requeue.cfg` use the slot `J1` only. It draws from both budgets, so the budget rows still lock in sorted order across two rows. With both slots, `requeue.cfg` passed 25 million distinct states and was still growing.

## Requeue (for the issue 0327 decision)

An operator requeue sets `attempt` back to 0, so the next claim makes attempt 1 again. The store keys a reservation by the slot and the attempt, so it cannot tell a zombie of the earlier life from the new attempt 1.

- With one slot, `J1`, `HardSafety`, `ChargeOnce`, `NoDeadlock`, and `NoLeak` still hold with requeue (`requeue.cfg`, `requeue-liveness.cfg`). The zombie's reservation is still counted under the budget locks, so it cannot overspend a Hard budget. With `J1` alone, `HardSafety` on `bA` (limit 2) follows from `bC` (limit 1), because `J1` charges both equally. So the check shows `HardSafety` on one budget row. The run with both slots, where `J2` charges `bA` alone, did not finish (see above).
- `ReserveOnlyLive` fails (`requeue-fence.cfg`, 15 states). Attempt 1 of slot `J2` in life 0 begins a reservation and locks the budget rows. Its lease lapses and expires, attempt 2 crashes, the job expires to dead-letter, and the operator requeues it. A worker claims it as attempt 1 of life 1. The zombie's attempt-live read now sees (`J2`, attempt 1) leased and inserts its reservation. A lease-lost zombie reserves and dispatches.
- `ReclaimSeesDeadAttempt` fails (`requeue-reclaim.cfg`, 15 states). The same steps leave the zombie's reservation keyed (`J2`, attempt 1). The reclaim sweeper reads that attempt as live and does not charge it until the new attempt 1 ends.

So a requeue that resets `attempt` breaks the attempt-live fence of agents-0008. This supports the issue 0327 decision to refuse an operator requeue of an agent-slot job. A requeue could be allowed only if the fence used an id that a requeue does not reuse, for example a store-assigned lease generation instead of `attempt`.

## Mutants

Each mutant plants one break, and TLC shows that its rule fails. A failing config stops at the first violation that a TLC worker finds, so its distinct-state count changes from run to run.

| Mutant config | Break | Rule that fails | Distinct states | Seconds |
|---|---|---|---|---|
| `unsorted-locks.cfg` | slot `J1` locks its budget rows in reverse key order | `NoDeadlock` | 31,371 | 0 |
| `no-live-check.cfg` | reserve does not read the attempt-live state | `ReserveOnlyLive` | 285 | 0 |
| `no-live-check-budget.cfg` | the same, checking only the budget rules | none (pass, expected) | 27,127,393 | 363 |
| `sum-before-lock.cfg` | reserve sums the live bounds before it locks the budget rows | `HardSafety` | 103,386 | 1 |
| `settle-no-cas.cfg` | settle charges without the once-only CAS | `ChargeOnce` | 79,101 | 1 |
| `reclaim-needs-expired-lease.cfg` | reclaim needs an expired lease row, not only a dead attempt | `NoLeak` | 23,419 | 1 |

### Finding: the attempt-live check guards the fence, not the budget

Issue 0338 first expected a missing attempt-live check to break `HardSafety` or `ChargeOnce`. It does not. `no-live-check-budget.cfg` removes the check and passes `HardSafety`, `ChargeOnce`, and `NoDeadlock` on the full state space. `HardSafety` rests on the sum taken under the budget row locks: a zombie's reservation is counted like any other, so it cannot overspend. `ChargeOnce` rests on the settle CAS. Without the check, only `ReserveOnlyLive` fails: a lease-lost zombie reserves, dispatches, and spends real money inside the limit. The check is still needed, but its rule is the zombie fence. The issue's acceptance now names `ReserveOnlyLive`.

## Abstractions

- Two Hard budgets: `bA`, the ancestor run's budget with limit 2, and `bC`, the child run's own budget with limit 1. Two slots: `J1` in the child run draws from both, and `J2` in the ancestor run draws from `bA`. The constant `Slots` picks `{J1, J2}` or `{J1}` per config. Two workers and one sweeper. `MaxAttempts` is 2.
- Each attempt makes one governed call with bound 1 and an actual of 0 or 1, so every caller bound holds. A bound that the actual passes (`BoundExceeded`) is not modeled.
- A reservation id is minted per call and named `<<slot, life, attempt>>`, where `life` counts requeues. The store keeps only the slot and the attempt.
- Every row lock is exclusive (Postgres `FOR UPDATE`, SQL Server `UPDLOCK`, Oracle `FOR UPDATE`; SQLite and In-Memory have one writer). The job rows are written by single statements, and the live check is a plain read. On Oracle the dispatch transaction reads it under a `FOR UPDATE` on the slot's job row, and on SQL Server under a shared lock on that row (`REPEATABLEREAD, ROWLOCK`), held to commit. Those locks only remove interleavings, so every result here holds for them, and `agents-run-locks` checks their order.
- The decision insert of the dispatch transaction is not modeled. `agents-run-locks` checks its lock order against the inbox and segment row operations. Ids derived from the slot `JobId` (count budgets), Soft budgets, the creation of template budget rows, and the purge of a run before its reclaim are not modeled.
- The outcome fence uses the true attempt, so a zombie of an earlier life never completes a later one. The lease-fencing model owns that fence.
