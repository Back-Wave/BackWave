using System.Text.Json;
using System.Text.Json.Serialization;
using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Sample.Api;

/// <summary>
/// The /agents endpoints: start each sample agent, answer it, apply and lift each control, and read the audit trail.
/// SAMPLE ONLY: who starts a run (<c>principal</c>), who answers it (<c>approver</c>, <c>by</c>), and the operator
/// actor come from the request or the config. A real host takes each of them from the signed-in user.
/// </summary>
internal static class AgentEndpoints
{
    private const string DefaultReason = "operator request from the sample";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    public static void MapAgents(this WebApplication app, string actor)
    {
        var agents = app.MapGroup("/agents").WithTags("Agents").AddEndpointFilter(async (context, next) =>
        {
            try
            {
                return await next(context);
            }
            catch (Exception e) when (e is AgentStartRefusedException or InvalidOperationException)
            {
                return Results.Conflict(new { error = e.Message });
            }
            catch (ArgumentException e)
            {
                return Results.BadRequest(new { error = e.Message });
            }
            catch (UnauthorizedAccessException e)
            {
                return Results.Json(new { error = e.Message }, statusCode: StatusCodes.Status403Forbidden);
            }
        });

        agents.MapPost("/research", async (IAgentClient client, string objective = "durable queues", string tenant = "acme", string principal = "carol") =>
            Started(await client.StartAsync<ResearchAgent, ResearchState>(
                new ResearchState(objective, Round: 0, Findings: [], WideScope: false, Note: null), StartOptions(tenant, principal))))
            .WithSummary("Start the research agent. Round 2 needs a wider scope, so the run waits for POST /agents/runs/{runId}/scope.");

        agents.MapPost("/brief", async (IAgentClient client, string subject = "EU AI Act GPAI obligations", string tenant = "acme", string principal = "carol") =>
            Started(await client.StartAsync<BriefAgent, BriefState>(
                new BriefState(subject, Round: 0, Source: null, Findings: [], Brief: null), StartOptions(tenant, principal) with { Subject = subject })))
            .WithSummary("Start the brief agent. It searches three sources in parallel per round, and the arxiv search retries once in round 1.");

        agents.MapPost("/order-follow-up", async (IAgentClient client, string orderId = "ORD-1001", decimal amount = 120m, string tenant = "acme", string principal = "carol") =>
            Started(await client.StartAsync<OrderFollowUpAgent, FollowUpState>(
                new FollowUpState(orderId, amount, Outcome: null), StartOptions(tenant, principal))))
            .WithSummary($"Start the order follow-up agent. A refund over {RefundPolicy.AutoApproveLimit} waits for POST /agents/runs/{{runId}}/approve.");

        agents.MapPost("/support-intake", async (IAgentClient client, string text = "the checkout page is down", string ticketId = "T-1001", string tenant = "acme", string principal = "carol") =>
            Started(await client.StartAsync<SupportIntakeAgent, SupportTicket>(
                new SupportTicket(ticketId, text, TicketSeverity.Question, Log: []), StartOptions(tenant, principal))))
            .WithSummary("Start the support-intake graph agent. Text with \"down\" or \"outage\" pages on-call, \"free money\" fails as spam, and anything else gets a drafted reply.");

        agents.MapPost("/shipment-watch", async (IAgentClient client, string parcel = "PCL-1001", int checks = 3, int every = 40, string tenant = "acme", string principal = "carol") =>
            checks is < 1 or > ShipmentWatchAgent.MaxChecks || every < 1
                ? Results.BadRequest(new { error = $"checks is 1 to {ShipmentWatchAgent.MaxChecks}, and every is at least 1 second." })
                : Started(await client.StartAsync<ShipmentWatchAgent, ShipmentState>(
                    new ShipmentState(parcel, Checks: 0, MaxChecks: checks, EverySeconds: every, Status: null, Note: null),
                    StartOptions(tenant, principal) with { Subject = $"Watch parcel {parcel}" })))
            .WithSummary($"Start the shipment-watch agent. It checks the parcel's status every `every` seconds, up to `checks` times (1 to {ShipmentWatchAgent.MaxChecks}), and the parcel is delivered on the last check. It rolls over into a new segment every {ShipmentWatchAgent.NodesPerSegment} node executions.");
        agents.MapPost("/onboarding", async (IAgentClient client, string company = "Contoso Ltd", int databaseSeconds = 20, string tenant = "acme", string principal = "carol") =>
            Started(await client.StartAsync<OnboardingAgent, OnboardingState>(
                new OnboardingState(company, Math.Max(0, databaseSeconds), Note: null), StartOptions(tenant, principal) with { Subject = $"workspace for {company}" })))
            .WithSummary("Start the onboarding agent. It starts a provision-workspace child run, which starts a create-tenant-db child run that waits databaseSeconds before it ends.");

        agents.MapGet("/runs/{runId:guid}", async (IAgentClient client, Guid runId) =>
            await client.GetRunAsync(runId) is { } run ? Results.Json(run, Json) : Results.NotFound())
            .WithSummary("Read a run: its status, what it waits for, the nodes it ran, and its latest state.");

        agents.MapGet("/definitions/{agent}", async (AgentMonitor monitor, string agent) =>
            await monitor.GetDefinitionAsync(agent) is { } definition ? Results.Json(definition, Json) : Results.NotFound())
            .WithSummary("Read an agent's definition: its version, its start node, its nodes, the capabilities it declares, and its limits.");

        agents.MapGet("/runs/{runId:guid}/budgets", async (AgentMonitor monitor, Guid runId) =>
            await monitor.GetRunBudgetsAsync(runId) is { } budgets ? Results.Json(budgets, Json) : Results.NotFound())
            .WithSummary("Read every budget a run draws on: its own, its parent runs', and the scoped ones, with what each has consumed and reserved.");

        agents.MapGet("/runs/{runId:guid}/slots", async (AgentMonitor monitor, Guid runId, Guid? segment, Guid? after, int limit = 100) =>
            await monitor.ListSlotsAsync(runId, new AgentSlotQuery { Segment = segment, After = after, Limit = limit }) is { } page
                ? Results.Json(page, Json)
                : Results.NotFound())
            .WithSummary("List the slots of one segment of a run, the current one unless ?segment= names another, each with what it decided. Page with ?after=<next>.");

        agents.MapGet("/runs/{runId:guid}/slots/{executionId:guid}/states", async (AgentMonitor monitor, Guid runId, Guid executionId) =>
            await monitor.GetSlotStatesAsync(runId, executionId) is { } states ? Results.Json(states, Json) : Results.NotFound())
            .WithSummary("Read the state a slot received and the state it committed.");

        agents.MapPost("/runs/{runId:guid}/scope", async (IAgentClient client, Guid runId, bool approved = true, string by = "alice") =>
            Results.Json(new { result = await client.SignalAsync(runId, new ApproveScope(approved, by), dedupeKey: $"scope-{by}", sender: by) }, Json))
            .WithSummary("Send the research agent the approve-scope signal: approved=true widens the scope, false ends the run with what it has.");

        agents.MapPost("/runs/{runId:guid}/approve", async (IAgentClient client, Guid runId, string actionHash, string approver = "bob") =>
            Results.Json(new { result = await client.ApproveAsync(runId, actionHash, approver) }, Json))
            .WithSummary("Approve the refund with the actionHash the approver saw in GET /agents/runs/{runId}. The policies run again, and then the refund dispatches.");

        agents.MapPost("/runs/{runId:guid}/reject", async (IAgentClient client, Guid runId, string actionHash, string approver = "bob", string reason = "the buyer already got a voucher") =>
            Results.Json(new { result = await client.RejectAsync(runId, actionHash, approver, reason) }, Json))
            .WithSummary("Reject the refund with the actionHash the approver saw in GET /agents/runs/{runId}. The run reads the denial and ends.");

        agents.MapPost("/runs/{runId:guid}/controls/{verb}", (AgentOperator op, Guid runId, ControlVerb verb, string reason = DefaultReason, string? capability = null) =>
            ApplyAsync(op, verb, AgentControlScope.Run(runId), reason, capability, actor))
            .WithSummary("Apply a control to one run: Cancel, Quarantine, Disable, Drain, or Revoke (with ?capability=payments.refund).");

        agents.MapPost("/tenants/{tenant}/controls/{verb}", (AgentOperator op, string tenant, ControlVerb verb, string reason = DefaultReason, string? capability = null) =>
            ApplyAsync(op, verb, AgentControlScope.Attribute("tenant", tenant), reason, capability, actor))
            .WithSummary("Apply a control to every run started with tenant={tenant}: Cancel, Quarantine, Disable, Drain, or Revoke. It also refuses new starts for that tenant.");

        agents.MapPost("/executions/{executionId:guid}/controls/{verb}", (AgentOperator op, Guid executionId, ControlVerb verb, Guid? runId, string reason = DefaultReason, string? capability = null) =>
            ApplyAsync(op, verb, AgentControlScope.Execution(executionId), reason, capability, actor, runId))
            .WithSummary("Apply a control to one node execution, such as the wait.executionId of a run that waits: Cancel, Quarantine, Disable, Drain, or Revoke. An execution that has no job yet, such as a fan-out branch or join that the run lists as pending, needs ?runId= with its run.");

        agents.MapGet("/controls", async (AgentOperator op) => Results.Json(await op.ListControlsAsync(), Json))
            .WithSummary("List the active controls.");

        agents.MapPost("/controls/{controlId:guid}/end", async (AgentOperator op, Guid controlId) =>
            Results.Json(new { result = await op.EndControlAsync(controlId, actor) }, Json))
            .WithSummary("End a control: lift a Disable, a Drain, or a Cancel, or release a Quarantine. The runs it held resume. A Revoke never ends.");

        agents.MapGet("/runs/{runId:guid}/explain", async (AgentOperator op, Guid runId) =>
            await op.ExplainAsync(runId) is { } decision ? Results.Json(decision, Json) : Results.NotFound())
            .WithSummary("Explain what the active controls decide for a run, and why.");

        agents.MapPost("/runs/{runId:guid}/rerun", async (AgentOperator op, Guid runId, string reason = DefaultReason) =>
            Results.Json(await op.RerunRunAsync(runId, actor, reason), Json))
            .WithSummary("Rerun every in-flight node execution of a run.");

        agents.MapPost("/executions/{executionId:guid}/rerun", async (AgentOperator op, Guid executionId, string reason = DefaultReason) =>
            Results.Json(await op.RerunAsync(executionId, actor, reason), Json))
            .WithSummary("Rerun one node execution, by the executionId the run's history shows.");

        agents.MapGet("/audit", async (AgentOperator op, Guid? runId, long after = 0, int limit = 100) =>
            Results.Json(await op.ListGovernanceRecordsAsync(new AgentGovernanceQuery { RunId = runId, After = after, Limit = limit }), Json))
            .WithSummary("Read the governance audit trail, oldest first: run starts, effect decisions, approvals, and control changes. Page with ?after=<last sequence>.");
    }

    private static AgentStartOptions StartOptions(string tenant, string principal)
        => new() { Principal = principal, Attributes = ScopeAttributes.Empty.With("tenant", tenant) };

    private static IResult Started(Guid runId) => Results.Ok(new { runId, run = $"/agents/runs/{runId}" });

    private static async Task<IResult> ApplyAsync(
        AgentOperator op, ControlVerb verb, AgentControlScope scope, string reason, string? capability, string actor, Guid? runId = null)
        => Results.Json(await op.ApplyControlAsync(new AgentControlRequest
        {
            Verb = verb,
            Scope = scope,
            Capability = capability,
            RunId = runId,
            Actor = actor,
            Reason = reason,
        }), Json);
}
