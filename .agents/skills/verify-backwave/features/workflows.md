# Workflows

A workflow is a graph of jobs with dependencies. The Workflows page lists every workflow with its derived status. The workflow page shows the member graph: each member with its queue and state, and a link to its full job page. For `order-fulfillment`, `validate-order` runs first, then `charge-payment` and `reserve-inventory` in parallel, then `pack-shipment`, then `order-notification`.

## Sub-features

- `workflows-list` lists the workflows with their name, status, and member count.
- `workflow-graph` shows the status, the name, the member count, and the `Member graph` of one workflow.
- `workflow-member` opens one member's panel with `Inspect <member>`, and its job page with `Open full job page`.
- `workflow-failed` shows a workflow where a member failed, and the members that never ran.

## How to get to it (user POV)

- Choose `Workflows` in the sidebar, then a workflow in the list.
- Open the `graph` link that `POST /workflows/order-fulfillment` returns.
- Choose `Open full job page` under a member to open that member's job page.

## Driving it with bwv

Preconditions:

- `bwv doctor` passes.
- The `critical`, `bulk`, and `low` queues are `Claiming`.
- No earlier recipe in this run used the names `wf`, `wf-fail`, or `wf-*`.

- **Start a workflow.** Start `order-fulfillment`. Run `bwv api POST '/workflows/order-fulfillment?orderRef=ORD-9&amount=12&itemCount=2' wf`. The response has `workflowId`, `"fail": false`, and `"graph": "/backwave/workflows/<id>"`.
- **Open the list.** Choose `Workflows`. Run `bwv browser open /backwave/workflows`, then `bwv shot wf-list`. The list has a row with `link "<first 8 chars>…"`, `order-fulfillment ORD-9`, `Succeeded`, and `5` members.
- **Open the graph.** Open the graph link. Run `bwv browser open /backwave/workflows/<workflowId>`, then `bwv shot wf-graph`. The page has `heading "Workflow <id>"`, `MEMBERS 5`, `Member graph`, `5 MEMBERS · 5 EDGES`, and the links `Inspect validate-order`, `Inspect charge-payment`, `Inspect reserve-inventory`, `Inspect pack-shipment`, and `Inspect order-notification`. Each member reads `<queue> · Succeeded` after about 2 s.
- **Inspect a member.** Choose `Inspect pack-shipment`. Run `bwv browser click @<uid>`, then `bwv shot wf-member`. The URL gets `?member=<jobId>`, and the page shows that member's detail.
- **Move the graph view.** The graph runs top to bottom when that is narrower than left to right, and the pane takes the fitted graph's height, so at first load nothing overflows and a plain wheel scrolls the page. At 768 px and up the page has no horizontal scroll. After a zoom in, the pane scrolls natively, a plain wheel scrolls the pane, and the minimap shows at the pane's top right. The minimap shows only when the content frame is wider than 800 px (a 1200 px window and up; not at 1024, 768, or 600 px). The minimap toggle (`button "Minimap"`, pressed when on) after `⤢` hides it and shows it again. The choice persists in `localStorage` (`bw-graph-minimap`). The toggle is absent in a frame of 800 px or less. Ctrl or Cmd + wheel zooms at the pointer (a trackpad pinch too in Chrome, Edge, and Firefox; Safari may send pinch as gesture events, which the graph ignores). A mouse drag pans. `+`, `−`, and `⤢` (fit) in the `Member graph` card header, beside the member count, zoom from the pane center; the fit also resets the pane height. A click on the minimap centers that point. With `?member=<jobId>`, the selected node (`.bw-gnode.is-selected`) is in the pane and in the window after load. Check it with `bwv browser eval` on `getBoundingClientRect()` of the node and of `[data-graph-pane]`.
- **Start a failing workflow.** Start the same workflow with a failure. Run `bwv api POST '/workflows/order-fulfillment?orderRef=ORD-10&amount=12&itemCount=2&fail=true' wf-fail`, then open its `graph` link and run `bwv shot wf-fail-graph`. The page shows `Failed` with "failure dominates". `charge-payment` is `critical · Dead-Lettered`. `pack-shipment` and `order-notification` are `Cancelled`. `validate-order` and `reserve-inventory` are `Succeeded`.
- **Proof.** Read the graph through the API. Run `bwv api GET /monitor/workflows/<workflowId> wf-monitor`. The response lists 5 members, the dependency edges, and the derived status. Run `bwv sql wf-rows "select workflow_id, name from backwave_workflows"` (`backwave.workflows` on Postgres). Each started workflow has one row.

## Gotchas

- The member order in the snapshot is the graph layout, not the run order. Read the state of each member, not its position.
- Workflows are a Pro feature. The Pro banner shows on every page. It does not block the feature.
- A member's job page has no link back to its workflow. Go back with `bwv browser open /backwave/workflows/<workflowId>`.
- A Cancelled member has `ATTEMPT 0` and `TERMINAL CAUSE parent-failure:DeadLettered`.
- A paused `critical` queue stalls `validate-order`, `charge-payment`, and `pack-shipment`. Then the workflow stays in progress.
- The graph keeps its scroll per workflow in `sessionStorage` (`bw-graph-scroll:<path>`) across member clicks. A zoomed view keeps its zoom; a fitted view fits again at the current width. A page reload or navigation saves the current state on `pagehide`, so `sessionStorage.clear()` alone does not reset a zoomed view: press `⤢` first. A click on a node that is already in view does not move the view. Run `sessionStorage.clear()` before a check that needs the first-load framing.
- Headless Chrome draws overlay scrollbars, so a screenshot does not show the pane scrollbar. Read `scrollWidth` and `clientWidth` of `[data-graph-pane]` instead.
- `order-notification` also makes the sample's Slack observer write a `slack-observer:` line to `app.log`.
- The sample has more workflow endpoints: `/workflows/fan-out-fan-in`, `/workflows/job-output`, `/workflows/checkout`, and `/workflows/escape-hatches/*`. This recipe covers only `order-fulfillment`.
