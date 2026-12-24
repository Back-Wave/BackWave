# BackWave.Pro

Revenue-gated add-on features for [BackWave](https://backwave.app). **Workflows** are durable DAGs of
jobs with fan-out, fan-in, dependencies, and failure propagation. **Agents** are durable, governed agent
runs: each node returns what comes next, and every governed effect passes your policies before it
dispatches. Both run on the same engine and storage as your regular jobs.

> **Licensing.** BackWave Pro is free to use for organizations under **$1M USD in annual revenue**. Above
> that, a license is required. Pro always soft-fails: without a valid license it still runs in full and
> logs a one-line notice, and it never blocks your app. See the included EULA for terms.

```csharp
using BackWave.Pro;

// Read the license from config (null is the fine, free-tier default).
builder.Services.AddBackWavePro(builder.Configuration["BackWave:ProLicense"]);
```

Build and enqueue a workflow through the same `BackWaveClient` you already use. Each step is an ordinary
`[Job]` payload record wearing the `IWorkflowStep` marker, referenced by its .NET type, so a mistyped or
renamed step is a compile error:

```csharp
var workflowId = await client.Workflow("order-fulfillment")
    .Then(new ValidateOrder(orderId))
    .Then(new ChargePayment(orderId))                                        // runs after validate
    .Then(new ReserveInventory(orderId), after: [typeof(ValidateOrder)])     // also after validate
    .Then(new PackShipment(orderId), after: [typeof(ChargePayment), typeof(ReserveInventory)]) // fan-in
    .Then(new NotifyBuyer(orderId))                                          // runs after pack
    .EnqueueAsync();
```

`validate` runs, then `charge` and `reserve` in parallel, then `pack` once both succeed, then `notify`.
If a node dead-letters, its on-success dependents cancel and the whole workflow projects Failed. Failure
dominates.

## Agents

**Agents** are durable, governed agent runs on the same engine. An agent is a class of nodes, and each
node returns what comes next: another node, a wait for a signal, a delay, a governed effect, or the end.
Every governed effect passes your policies before it dispatches and can wait for a person's approval.
Operators can cancel, quarantine, disable, drain, or revoke at run, tenant, or global scope, and every
decision lands in a governance audit trail. No AI package is needed.

```csharp
[Agent("order-follow-up", Requires = ["payments.refund"])]
public sealed partial class OrderFollowUpAgent
{
    [AgentNode(Start = true)]
    public NodeResult<FollowUp> Propose(FollowUp s) => Effect(s, new IssueRefund(s.OrderId, s.Amount), then: Next.Done);

    [AgentNode]
    public NodeResult<FollowUp> Done(FollowUp s) => Complete(s);
}

builder.Services.UseAgents(agents => agents
    .Add<OrderFollowUpAgent>(o => o.Json(AppJson.Default))
    .UseGovernance(g => g
        .Effect<IssueRefund, RefundReceipt, RefundHandler>()
        .Policy<IssueRefund>("refund-approval", r => r.Effect.Amount <= 50m || r.Approver is not null
            ? PolicyDecision.Allow : PolicyDecision.RequireApproval("over 50"))
        // No one approves a refund on a run they started.
        .CheckApprover((r, _) => ValueTask.FromResult(r.Approver != r.Principal))));
```

Limits:

- It runs on the **In-Memory**, **Postgres**, **SQLite**, **Oracle**, and **SQL Server** stores. The host refuses to
  start when `UseAgents` meets a store that lacks a capability. SQL Server sends no wake-up hint, so a node that a
  signal, an approval, or a control wakes starts at the next poll of a worker.
- Agent state, signals, and audit detail are stored **without encryption at rest**, the same as job payloads.
- The operator controls deny every request until you set their gates.

What governance does not do:

- It holds only for effects that go through a governed step (an `[Effect]`). Code in a node with its own
  credentials, file access, or network access bypasses it. The runtime is not a sandbox.
- No control recalls an effect that was already dispatched. A control takes effect at the next enforcement
  point: node start within 5 s, dispatch at once, and a running handler at its next heartbeat.
- An effect is dispatched at least once, so a retry can repeat it. Pass the effect's idempotency key to the
  provider.
- A Hard budget holds only when each caller-supplied `Spend` bound holds. A Soft budget can overrun by the calls in
  flight. A crash before dispatch is charged at the full bound.
- Audit records have no tamper evidence yet.

Full documentation: https://backwave.app/docs/agents/overview

To see workflows in the dashboard (a Workflows tab with a live graph), add **BackWave.Pro.Dashboard**.
Full documentation and licensing details: https://backwave.app
