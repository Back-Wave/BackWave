# Agents

The sample runs three BackWave Agents on the `agents` queue: `research`, `order-follow-up`, and the graph agent `support-intake`. An operator starts a run, reads it, answers what it waits for, and applies and ends controls through the `/agents` HTTP endpoints. The run read shows the status, the wait, the history, the pending nodes, and the latest state. The slot read shows each step of one segment of the run: a node, a governed effect, or a pass-through, with its status and what it decided. Other reads show the state a slot received and committed, the budgets a run draws on, and an agent's definition. On the dashboard, each run segment is a workflow named after the agent, and each slot is an `agent-slot` job on the `agents` queue.

## Sub-features

- `agents-start` starts a `research`, an `order-follow-up`, or a `support-intake` run, and refuses a start that a control blocks.
- `agents-run` reads a run: its status, wait, history, pending nodes, state, totals, segments, start and end times, and principal.
- `agents-slots` lists the slots of one segment of a run, with each slot's kind, node or effect, status, attempts, and decision, one page at a time.
- `agents-slot-states` reads the state a slot received and the state it committed.
- `agents-budgets` reads every budget a run draws on, with its limit and what it consumed and reserved.
- `agents-definition` reads an agent's version, start node, nodes, declared capabilities, and limits.
- `agents-answer` approves or rejects the refund an `order-follow-up` run waits on, and sends the `research` run its scope signal.
- `agents-controls` applies a control to a run, a tenant, or one execution, lists the active controls, explains what holds a run, and ends a control.
- `agents-rerun` reruns every in-flight node of a run, or one node execution.
- `agents-audit` reads the governance audit trail, oldest first.

## How to get to it (user POV)

- `POST /agents/research?objective=&tenant=&principal=` and `POST /agents/order-follow-up?orderId=&amount=&tenant=&principal=`, and `POST /agents/support-intake?text=&ticketId=&tenant=&principal=` start a run.
- `GET /agents/runs/{runId}` reads a run. `GET /agents/runs/{runId}/explain` explains what the active controls decide for it.
- `GET /agents/runs/{runId}/slots?segment=&after=&limit=` lists the slots of a segment. `GET /agents/runs/{runId}/slots/{executionId}/states` reads one slot's states.
- `GET /agents/runs/{runId}/budgets` reads a run's budgets. `GET /agents/definitions/{agent}` reads a definition.
- `POST /agents/runs/{runId}/approve?actionHash=&approver=`, `POST /agents/runs/{runId}/reject?actionHash=&approver=&reason=`, and `POST /agents/runs/{runId}/scope?approved=&by=` answer a run.
- `POST /agents/runs/{runId}/controls/{verb}`, `POST /agents/tenants/{tenant}/controls/{verb}`, and `POST /agents/executions/{executionId}/controls/{verb}` apply a control. `GET /agents/controls` lists them, and `POST /agents/controls/{controlId}/end` ends one.
- `POST /agents/runs/{runId}/rerun` and `POST /agents/executions/{executionId}/rerun` rerun nodes.
- `GET /agents/audit?runId=&after=&limit=` reads the audit trail.
- Swagger at `/swagger` lists every route under the `Agents` tag.
- On the dashboard, choose `Workflows` in the sidebar: each run segment is a row named after the agent, with the run id as the workflow id. The Jobs list with the `agents` queue shows the `agent-slot` jobs.

## Driving it with bwv

Preconditions:

- `bwv launch` (SQLite), `bwv launch --store inmemory`, or `bwv launch --store postgres` printed `READY`, and `bwv doctor` passes.
- No earlier recipe in this run used the names `agents-*`.

- **Start a refund that needs an approval.** Start `order-follow-up` with a refund over 50.00. Run `bwv api POST '/agents/order-follow-up?orderId=ORD-480&amount=480' agents-start`. The response has `runId` and `"run": "/agents/runs/<runId>"`.
- **Wait for the approval.** Read the run until it waits. Run `until curl -s "$(bwv url /agents/runs/<runId>)" | jq -e '.status == "Waiting"' >/dev/null; do sleep 0.5; done`, then `bwv api GET /agents/runs/<runId> agents-run`. The run has `"status": "Waiting"`, `wait.reason` `Approval`, `wait.approval.effect` `payments.refund`, a `wait.approval.actionHash`, `wait.approval.requiredCapabilities` `["payments.refund"]`, and a `wait.executionId`. `history` lists `ProposeRefund`. `principal` is `carol`, `startedAt` is set, and `endedAt` is null.
- **Read the slots.** List the slots of the current segment. Run `bwv api GET /agents/runs/<runId>/slots agents-slots`. The page has `segment` equal to the run id and `"next": null`. The slots are, in order: `kind` `Node`, `node` `ProposeRefund`, `Committed`, decision `Propose` for `payments.refund`; then two `Governed` slots for `payments.refund`, `Committed`, each with decision `AwaitApproval`; then the slot that `wait.executionId` names.
- **Check the P2 predicate.** The slot that `wait.executionId` names has `kind` `Governed`, `effect` `payments.refund`, status `Queued`, and no decision. The governed slot before it has decision `kind` `AwaitApproval` with `actionHash` equal to `wait.approval.actionHash`. Run `jq -n --slurpfile run <evidence>/api/agents-run.json --slurpfile page <evidence>/api/agents-slots.json '($run[0].wait.executionId) as $w | ($page[0].slots | map(.executionId) | index($w)) as $i | $page[0].slots[$i].kind == "Governed" and $page[0].slots[$i].effect == "payments.refund" and $page[0].slots[$i-1].decision.kind == "AwaitApproval" and $page[0].slots[$i-1].decision.actionHash == $run[0].wait.approval.actionHash'`. It prints `true`.
- **Page the slots.** Run `bwv api GET '/agents/runs/<runId>/slots?limit=2' agents-slots-page1`. The page has 2 slots and `next` set to the id of the second. Run `bwv api GET '/agents/runs/<runId>/slots?after=<next>' agents-slots-page2`. It lists the other 2 slots and `"next": null`.
- **Read a slot's states.** Run `bwv api GET /agents/runs/<runId>/slots/<ProposeRefund executionId>/states agents-states-propose`. `input` and `output` are both the run's state, with `orderId` `ORD-480` and `refundAmount` `480`. A `Governed` slot always has `"input": null`. While it waits (`AwaitApproval` or `Queued`), it also has `"output": null`.
- **Read the budgets and the definition.** Run `bwv api GET /agents/runs/<runId>/budgets agents-budgets`. It lists one budget: `scope` `{"key": "$run", "value": "<runId>"}`, `unit` `usd-cents`, `mode` `Hard`, `limit` `50000`, `consumed` `0`, `reserved` `0`. Run `bwv api GET /agents/definitions/order-follow-up agents-definition`. It has `startNode` `ProposeRefund`, `nodes` `["ProposeRefund", "Record"]`, `capabilities` `["payments.refund"]`, and `nodesPerSegment` `1000`.
- **Approve, then read the slots again.** Run `bwv api POST '/agents/runs/<runId>/approve?approver=bob&actionHash=<actionHash>' agents-approve`. It returns `"result": "Posted"`. Read the run until `"status": "Completed"`, then run `bwv api GET /agents/runs/<runId>/slots agents-slots-completed`. The last two slots are a `Governed` slot with decision `Govern`, `outcome` `Succeeded`, `next` `Record`, and the `Record` node with decision `Complete`. The `Govern` slot's states have `"input": null` and an `output` with `orderId` `ORD-480`. The budgets read shows `consumed` `48000`. The run has `endedAt` set.
- **Run the graph agent.** Run `bwv api POST '/agents/support-intake?text=the%20checkout%20page%20is%20down' agents-graph-start`, read the run until `"status": "Completed"`, then `bwv api GET /agents/runs/<runId> agents-graph-run`. `history` names the positions `classify-ticket`, `page-on-call`, `close-ticket` in order. With `text=free%20money` the run ends `Failed` with `failureReason` `ticket T-1001 is spam` and `history` `classify-ticket` only.
- **Apply and end a control.** Start a research run with `bwv api POST /agents/research agents-research`. It waits with `wait.reason` `Signal`. Run `bwv api POST /agents/runs/<runId>/controls/Disable agents-control`. The response has a `controlId`, `verb` `Disable`, and actor `sample-operator`. `GET /agents/controls` lists it, and `GET /agents/runs/<runId>/explain` has `mode` `Disable`. Run `bwv api POST /agents/controls/<controlId>/end agents-control-end`. It returns `"result": "Lifted"`, and the list is empty. The verbs are `Cancel`, `Quarantine`, `Disable`, `Drain`, and `Revoke`.
- **Answer the scope, rerun, and read the audit.** Run `bwv api POST '/agents/runs/<runId>/scope?approved=true&by=alice' agents-scope`. It returns `"result": "Posted"`, and the run reaches `Completed`. `POST /agents/runs/<runId>/rerun` on a finished run returns `[]`, because no node is in flight. `GET /agents/audit?runId=<runId>` lists records oldest first, each with `sequence`, `recordedAt`, and `record`. The `record.kind` values are `RunStarted`, then one `ControlChange` for the apply and one for the end.
- **Proof of the errors.** `GET /agents/runs/<runId>/slots?limit=0` and `?after=<an id that is no slot of the segment>` answer 400. A run id or an agent name that does not exist answers 404. Run `bwv api GET /monitor/workflows agents-workflows`. It lists one workflow for each run of this recipe. The row with the run id as `workflowId` has `name` `order-follow-up` and `memberCount` equal to the number of slots.

## Gotchas

- The sample turns Agents on for In-Memory, Postgres, and SQLite (the default store). On any other store every `/agents` route answers 409 with the reason, and `app.log` has the line `Agents are off on the <store> store: ...`.
- A run reaches each status a moment after the call returns. Read the run until it reaches the status you need. Do not use a fixed `sleep`.
- The approval wait shows two committed `AwaitApproval` slots before the queued one. The slot after the first asks again at once, and the next slot waits for the deadline. Find the waiting slot by `wait.executionId`, not by its position.
- `carol` starts each run by default, so `approver=carol` answers `Ineligible`. Approve as `bob`.
- A budget scope names its key and value. A run's own budget has the reserved key `$run` and the run id, a definition budget has `$definition` and the agent name, the global budget has `$all` and `*`, and a tenant budget has `tenant` and the tenant.
- `bwv api` writes its log line to stderr. Pipe only its stdout to `jq`.
- Every Agents operator gate denies by default. The sample opens each gate its `/agents` endpoints use. A closed gate answers 403.
