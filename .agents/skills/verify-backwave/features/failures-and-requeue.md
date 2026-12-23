# Failures and Requeue

A job that fails every attempt goes to Dead-Lettered, and a job that the store refuses to run goes to Quarantined. The Failures page has three tabs: `Dead-Lettered`, `Quarantined`, and `Retrying`. An operator chooses `Requeue` to give a failed job a new attempt. BackWave writes an audit row for the action, and the job runs again.

## Sub-features

- `failures-dead-lettered` lists the Dead-Lettered jobs with their count on the `Dead-Lettered` tab.
- `failures-quarantined` lists the Quarantined jobs on the `Quarantined` tab.
- `failures-retrying` lists on the `Retrying` tab the jobs that went back to Scheduled after a failed attempt or an expired lease. The `Retry Cause` column shows `Handler failed` or `Lease expired`. The tab has no `Requeue` button.
- `failures-requeue` requeues one job from its row, and opens the job detail page.
- `failures-requeue-from-jobs` requeues the same kind of job from its row on the Jobs list.
- `failures-requeue-refused` shows `—` in place of `Requeue` for a job type that refuses every requeue, for example `agent-slot`.
- `failures-overview` shows the failed jobs in the Overview "Needs attention" table and the `DEAD-LETTERED` count.

## How to get to it (user POV)

- Choose `Failures` in the sidebar. The page has three tabs: `Dead-Lettered` (the default), `Quarantined` at `/backwave/failures?tab=quarantine`, and `Retrying` at `/backwave/failures?tab=retrying`.
- Choose `ALL FAILURES →` on the Overview "Needs attention" table.
- Choose `Jobs`, then filter `State` to `Dead-Lettered`. Each row has a `Requeue` button.

## Driving it with bwv

Preconditions:

- `bwv doctor` passes.
- No earlier recipe in this run used the names `flaky`, `flaky-2`, or `failures-*`.

- **Create a failure.** Enqueue a job that always fails. Run `bwv api POST '/jobs/flaky?label=proof' flaky`, then `bwv wait-job <jobId> DeadLettered`. The job reaches `DeadLettered` in about 3 s, after 3 attempts.
- **Open Failures.** Choose `Failures`. Run `bwv browser open /backwave/failures`, then `bwv shot failures-before`. The page has `heading "Failures"`, `link "Dead-Lettered1"`, `link "Quarantined0"`, `link "Retrying0"`, and a row with the job id prefix, `flaky`, `low`, `Dead-Lettered`, `3`, and `button "Requeue"`.
- **Requeue.** Choose `Requeue` in the job's row. Run `bwv browser snapshot | grep -A12 'link "<first 8 chars>'` to find the button uid, then `bwv browser click @<uid>`. The browser lands on `/backwave/jobs/<id>`.
- **See the new attempts.** Wait for the job to fail again. Run `bwv wait-job <jobId> DeadLettered`, then `bwv browser open /backwave/jobs/<jobId>` and `bwv shot failures-after`. The Transition Log shows `14 RECORDED`, newest first. The top row is the second `Dead-Lettered` at attempt 3. The requeue is the 7th row, a `Scheduled` at attempt 0. The last row is the first `Scheduled` at attempt 0.
- **Requeue from Jobs.** Create a second failure and requeue it from the Jobs list. Run `bwv api POST '/jobs/flaky?label=two' flaky-2`, `bwv wait-job <jobId> DeadLettered`, and `bwv browser open '/backwave/jobs?state=DeadLettered'`. Click the `Requeue` button in that row. The browser lands on the job detail page.
- **See a refused requeue.** This step needs a store where the sample runs Agents: SQLite, In-Memory, or Postgres, not Oracle. Run `bwv api POST '/jobs/quarantine?wireName=agent-slot' slot`. The job dead-letters on `critical` after 5 attempts, in about 4 s. Run `bwv browser open /backwave/failures`. The `agent-slot` row shows `—` and no `Requeue` button. Run `bwv api POST /ops/jobs/<jobId>/requeue slot-requeue`. The response is `"result": "Refused"`, and the store gets no audit row. Run `bwv browser open '/backwave/jobs/<jobId>?requeue-refused=1'`. The page shows the status banner "Requeue refused. An agent slot is never requeued: ...".
- **Proof.** Read the audit and the job. Run `bwv sql failures-audit "select actor, action, target from backwave_operator_audit where action = 1"` (`backwave.operator_audit` on Postgres). The filter removes the startup row (`startup`, 5, `limited`). There is one row for each click, with actor `sample-operator`, action 1 (Requeue), and the job id. Run `bwv api GET /monitor/jobs/<jobId> failures-job`. The job is back in state 5 (Dead-Lettered), because the handler always fails.

## Gotchas

- A requeued `flaky` job fails again. Prove the requeue with the audit row and the new rows in the Transition Log, not with the final state.
- The `Requeue` redirect goes to the job detail page, not back to the Failures page.
- Run `wait-job` only after the click landed on the job page. Before the requeue, the job is already `DeadLettered`, so `wait-job` returns at once.
- A requeue sets the attempt back to 0. Each attempt gets its own `Failure Detail` row in the Transition Log.
- To put a job on the `Quarantined` tab, run `bwv api POST /jobs/quarantine`. It enqueues an unregistered Wire Name (`ghost-job`), so the pump quarantines the job. `bwv api POST /demo/seed seed` also seeds quarantined jobs.
- The `state` query value is the enum name, not the display label. Use `?state=DeadLettered`, not `?state=Dead-Lettered`. A hyphen returns `400 Unknown state`. The `State` dropdown sends the correct value on its own.
- A job type can refuse every requeue. Its Dead-Lettered and Quarantined rows show `—` in place of `Requeue`. A refused requeue lands on `/backwave/jobs/<id>?requeue-refused=1`, which shows a "Requeue refused." status banner, and it writes no audit row. The sample registers such a type, `agent-slot`, only on SQLite, In-Memory, and Postgres, where it calls `UseAgents`. On Oracle, this skill cannot reach the `—` cell or the banner.
- The banner text comes from the job type, not from the query. On a `flaky` job, `?requeue-refused=1` alone shows no banner. On an `agent-slot` job, in any state, the query alone shows the banner.
- `POST /ops/jobs/<id>/requeue` does the same action through the API. It is not a dashboard proof.
- The page refreshes live over SSE about every 4 s. The tab counts and the rows change without a reload, so a uid from an older snapshot can go stale.
