# Workflows

A workflow is a graph of jobs with dependencies. The Workflows page lists every workflow with its derived status. The workflow page shows the member graph: each member with its queue and state, and a link to its full job page. An operator can cancel a workflow that is still running. For `order-fulfillment`, `validate-order` runs first, then `charge-payment` and `reserve-inventory` in parallel, then `pack-shipment`, then `order-notification`.

## Sub-features

- `workflows-list` lists the workflows with their name, status, and member count.
- `workflow-graph` shows the status, the name, the member count, and the `Member graph` of one workflow.
- `workflow-member` opens one member's panel with `Inspect <member>`, and its job page with `Open full job page`.
- `workflow-failed` shows a workflow where a member failed, and the members that never ran.
- `workflow-cancel` cancels the members of a Running workflow that did not finish, with `Cancel Workflow` on the workflow page.

## How to get to it (user POV)

- Choose `Workflows` in the sidebar, then a workflow in the list.
- Open the `graph` link that `POST /workflows/order-fulfillment` returns.
- Choose `Open full job page` under a member to open that member's job page.

## Driving it with bwv

Preconditions:

- `bwv doctor` passes.
- The `critical`, `bulk`, and `low` queues are `Claiming`.
- No earlier recipe in this run used the names `wf`, `wf-fail`, or `wf-*`.
- No queue is paused when the recipe starts. The cancel step pauses `low` and then resumes it.

- **Start a workflow.** Start `order-fulfillment`. Run `bwv api POST '/workflows/order-fulfillment?orderRef=ORD-9&amount=12&itemCount=2' wf`. The response has `workflowId`, `"fail": false`, and `"graph": "/backwave/workflows/<id>"`.
- **Open the list.** Choose `Workflows`. Run `bwv browser open /backwave/workflows`, then `bwv shot wf-list`. The list has a row with `link "<first 8 chars>…"`, `order-fulfillment ORD-9`, `Succeeded`, and `5` members.
- **Open the graph.** Open the graph link. Run `bwv browser open /backwave/workflows/<workflowId>`, then `bwv shot wf-graph`. The page has `heading "Workflow <id>"`, `MEMBERS 5`, `Member graph`, `5 MEMBERS · 5 EDGES`, and the links `Inspect validate-order`, `Inspect charge-payment`, `Inspect reserve-inventory`, `Inspect pack-shipment`, and `Inspect order-notification`. Each member reads `<queue> · Succeeded`. The graph page does not refresh live. If you open it in the first 2 s, open it again to see the final states.
- **Inspect a member.** Choose `Inspect pack-shipment`. Run `bwv browser click @<uid>`, then `bwv shot wf-member`. The URL gets `?member=<jobId>`, and the page shows that member's detail.
- **Move the graph view.** The pane scrolls natively, and only the pane scrolls: at 768 px and up the page has no horizontal scroll. A plain wheel scrolls the pane. Ctrl or Cmd + wheel zooms at the pointer (a trackpad pinch too in Chrome, Edge, and Firefox; Safari may send pinch as gesture events, which the graph ignores). A mouse drag pans. `+` and `−` zoom from the pane center, by 1.2 and 0.8. `⤢` (fit) sets the zoom that fits the graph, never less than 0.85, and scrolls the pane to its top-left corner. A click on the minimap centers that point. The zoom buttons and the minimap are `aria-hidden`, so the snapshot has no uid for them. Click them with `bwv browser eval`, for example `document.querySelector('[data-graph-zoom="in"]').click()`. With `?member=<jobId>`, the selected node (`.bw-gnode.is-selected`) is in the pane and in the window after load. Check it with `bwv browser eval` on `getBoundingClientRect()` of the node and of `[data-graph-pane]`.
- **Start a failing workflow.** Start the same workflow with a failure. Run `bwv api POST '/workflows/order-fulfillment?orderRef=ORD-10&amount=12&itemCount=2&fail=true' wf-fail`, then open its `graph` link and run `bwv shot wf-fail-graph`. The page shows `Failed` with "failure dominates". `charge-payment` is `critical · Dead-Lettered`. `pack-shipment` and `order-notification` are `Cancelled`. `validate-order` and `reserve-inventory` are `Succeeded`.
- **Cancel a running workflow.** Hold the last member so that the workflow stays Running. On the Queues page, click `Pause` in the `low` row. Run `bwv api POST '/workflows/order-fulfillment?orderRef=ORD-11&amount=12&itemCount=2' wf-cancel`. After about 5 s, open its `graph` link. The page shows `Running`, `button "Cancel Workflow"`, and `low · Scheduled`. Click `Cancel Workflow`. The browser lands on the same workflow page, which shows `Cancelled` and `low · Cancelled`. The four other members stay `Succeeded`. Then click `Resume` in the `low` row on the Queues page.
- **Proof.** Read the graph through the API. Run `bwv api GET /monitor/workflows/<workflowId> wf-monitor`. The response lists 5 members, the dependency edges, and the derived status. Run `bwv sql wf-rows "select workflow_id, name from backwave_workflows"` (`backwave.workflows` on Postgres). Each started workflow has one row. For the cancel, run `bwv sql wf-cancel-audit "select actor, action, target from backwave_operator_audit order by sequence"` (`backwave.operator_audit` on Postgres). It has a row with actor `sample-operator`, action 0 (Cancel), and the job id of `order-notification` as target. That job has state 4 and `terminal_cause` `sample-operator`.

## Gotchas

- The member order in the snapshot is the graph layout, not the run order. Read the state of each member, not its position.
- Workflows are a Pro feature. The Pro banner shows on every page. It does not block the feature.
- A member's job page has no link back to its workflow. Go back with `bwv browser open /backwave/workflows/<workflowId>`.
- A member that a failure cancelled has `ATTEMPT 0`, and its `TERMINAL CAUSE` names the state of its parent. In the failed workflow, `pack-shipment` has `parent-failure:DeadLettered` and `order-notification` has `parent-failure:Cancelled`.
- An Agents run also shows on the Workflows list, with the agent's name (for example `research`) and its own row in `backwave_workflows`. While it is `Running`, its page shows a "Cancel refused." status banner in place of `Cancel Workflow`. A finished Agents run shows neither. The sample has Agents on SQLite, In-Memory, and Postgres.
- `Cancel Workflow` shows only while the workflow is `Running`. A Succeeded, Failed, or Cancelled workflow has no cancel button. The button cancels only the members that did not finish, and it writes one audit row for each member that it cancels.
- A paused `critical` queue stalls `validate-order`, `charge-payment`, and `pack-shipment`. Then the workflow stays in progress.
- The graph keeps its zoom and scroll per workflow in `sessionStorage` (`bw-graph-scroll:<path>`) across member clicks. A click on a node that is already in view does not move the view. Run `sessionStorage.clear()` before a check that needs the first-load framing.
- Headless Chrome draws overlay scrollbars, so a screenshot does not show the pane scrollbar. Read `scrollWidth` and `clientWidth` of `[data-graph-pane]` instead.
- `order-notification` also makes the sample's Slack observer write a `slack-observer:` line to `app.log`.
- The sample has more workflow endpoints: `/workflows/fan-out-fan-in`, `/workflows/job-output`, `/workflows/checkout`, and `/workflows/escape-hatches/*`. This recipe covers only `order-fulfillment`.
