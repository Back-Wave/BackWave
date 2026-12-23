using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Sample.Api;

/// <summary>
/// Fills the dashboard's Agent runs list with about 120 runs of the sample's four agents, in every state the list
/// shows: completed, failed, running, waiting for a signal or an approval, quarantined, paused, held by a budget,
/// cancelled, and drained. It starts each run as a client would, and holds runs with real controls: a quarantine on
/// tenant=globex, a disable on tenant=initech, and a cancel and a drain on single runs. It returns the run ids by the
/// state it drove each run to.
/// </summary>
internal static class AgentDemoSeed
{
    private const string Globex = "globex";

    private const string Initech = "initech";

    private static readonly string[] Tenants = ["acme", "umbrella", "hooli", "wonka"];

    private static readonly string[] People = ["ava", "liam", "noah", "mia", "omar", "zoe", "priya", "kai"];

    private static readonly string[] Tickets =
        ["the checkout page is down", "how do I export my invoices?", "the login page shows an outage banner", "can I change my plan?"];

    public static async Task<object> RunAsync(IAgentClient client, AgentOperator op, string actor, int runs, CancellationToken ct)
    {
        // The share of each state, of 120 runs.
        var scale = Math.Max(1, runs) / 120d;
        int Of(int share) => Math.Max(1, (int)Math.Round(share * scale));
        var (tenants, people) = (0, 0);
        string Tenant() => Tenants[tenants++ % Tenants.Length];
        string Person() => People[people++ % People.Length];

        var seeded = new Dictionary<string, List<Guid>>();
        void Add(string kind, Guid runId) => (seeded.TryGetValue(kind, out var ids) ? ids : seeded[kind] = []).Add(runId);

        for (var i = 0; i < Of(20); i++)
        {
            Add("completed", await RefundAsync(client, $"ORD-{2000 + i}", 20m + i, Tenant(), Person(), ct));
        }
        for (var i = 0; i < Of(16); i++)
        {
            var spam = i % 3 == 0;
            Add(spam ? "failed" : "completed", await TicketAsync(client, $"T-{3000 + i}", spam ? "free money inside" : Tickets[i % Tickets.Length], Tenant(), Person(), ct));
        }
        for (var i = 0; i < Of(6); i++)
        {
            Add("failed", await TicketAsync(client, $"T-{3100 + i}", "free money, act now", Tenant(), Person(), ct));
        }
        for (var i = 0; i < Of(15); i++)
        {
            Add("approval", await RefundAsync(client, $"ORD-{4000 + i}", 120m + (i * 23), Tenant(), Person(), ct));
        }
        var budget = new List<Guid>();
        for (var i = 0; i < Of(5); i++)
        {
            budget.Add(await RefundAsync(client, $"ORD-{5000 + i}", 600m + (i * 50), Tenant(), Person(), ct));
        }
        for (var i = 0; i < Of(16); i++)
        {
            Add("signal", await ResearchAsync(client, $"research topic {i + 1}", Tenant(), Person(), ct));
        }
        for (var i = 0; i < Of(10); i++)
        {
            Add("quarantined", await ResearchAsync(client, $"globex market scan {i + 1}", Globex, Person(), ct));
        }
        for (var i = 0; i < Of(8); i++)
        {
            Add("paused", await ResearchAsync(client, $"initech vendor review {i + 1}", Initech, Person(), ct));
        }
        var cancelled = new List<Guid>();
        var drained = new List<Guid>();
        for (var i = 0; i < Of(5); i++)
        {
            cancelled.Add(await ResearchAsync(client, $"withdrawn request {i + 1}", Tenant(), Person(), ct));
        }
        for (var i = 0; i < Of(3); i++)
        {
            drained.Add(await ResearchAsync(client, $"retired research {i + 1}", Tenant(), Person(), ct));
        }
        for (var i = 0; i < Of(16); i++)
        {
            Add("brief", await BriefAsync(client, $"Brief {i + 1}: EU AI Act GPAI obligations", Tenant(), Person(), ct));
        }

        // A refund over the run's 50,000-cent budget waits for its approval first. Once approved, the budget holds it.
        foreach (var runId in budget)
        {
            var run = await UntilAsync(client, runId, r => r.Wait?.Approval is not null, ct);
            await client.ApproveAsync(runId, run.Wait!.Approval!.ActionHash, "bob", cancellationToken: ct);
            Add("budget", runId);
        }
        foreach (var runId in seeded["signal"].Concat(seeded["quarantined"]).Concat(seeded["paused"]).Concat(cancelled).Concat(drained))
        {
            await UntilAsync(client, runId, r => r.Wait?.Reason == AgentWaitReason.Signal, ct);
        }
        await ApplyAsync(op, ControlVerb.Quarantine, AgentControlScope.Attribute("tenant", Globex), "suspected prompt injection in a scraped source", actor, ct);
        await ApplyAsync(op, ControlVerb.Disable, AgentControlScope.Attribute("tenant", Initech), "vendor API returns stale data; hold until the hotfix", actor, ct);
        foreach (var runId in cancelled)
        {
            await ApplyAsync(op, ControlVerb.Cancel, AgentControlScope.Run(runId), "the customer withdrew the request", actor, ct);
            Add("cancelled", runId);
        }
        foreach (var runId in drained)
        {
            await ApplyAsync(op, ControlVerb.Drain, AgentControlScope.Run(runId), "retire this research run", actor, ct);
            Add("drained", runId);
        }
        return new { runs = seeded.Values.Sum(ids => ids.Count), byKind = seeded };
    }

    private static ValueTask<Guid> RefundAsync(IAgentClient client, string orderId, decimal amount, string tenant, string principal, CancellationToken ct)
        => client.StartAsync<OrderFollowUpAgent, FollowUpState>(new FollowUpState(orderId, amount, Outcome: null), Options(tenant, principal, $"Refund {orderId}"), cancellationToken: ct);

    private static ValueTask<Guid> TicketAsync(IAgentClient client, string ticketId, string text, string tenant, string principal, CancellationToken ct)
        => client.StartAsync<SupportIntakeAgent, SupportTicket>(
            new SupportTicket(ticketId, text, TicketSeverity.Question, Log: []), Options(tenant, principal, $"Ticket {ticketId}: {text}"), cancellationToken: ct);

    private static ValueTask<Guid> ResearchAsync(IAgentClient client, string objective, string tenant, string principal, CancellationToken ct)
        => client.StartAsync<ResearchAgent, ResearchState>(
            new ResearchState(objective, Round: 0, Findings: [], WideScope: false, Note: null), Options(tenant, principal, objective), cancellationToken: ct);

    private static ValueTask<Guid> BriefAsync(IAgentClient client, string subject, string tenant, string principal, CancellationToken ct)
        => client.StartAsync<BriefAgent, BriefState>(new BriefState(subject, Round: 0, Source: null, Findings: [], Brief: null), Options(tenant, principal, subject), cancellationToken: ct);

    private static AgentStartOptions Options(string tenant, string principal, string subject)
        => new() { Principal = principal, Subject = subject, Attributes = ScopeAttributes.Empty.With("tenant", tenant) };

    private static async Task<AgentRun> UntilAsync(IAgentClient client, Guid runId, Func<AgentRun, bool> reached, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        while (true)
        {
            if (await client.GetRunAsync(runId, timeout.Token) is { } run && reached(run))
            {
                return run;
            }
            await Task.Delay(100, timeout.Token);
        }
    }

    private static ValueTask<AgentControl> ApplyAsync(AgentOperator op, ControlVerb verb, AgentControlScope scope, string reason, string actor, CancellationToken ct)
        => op.ApplyControlAsync(new AgentControlRequest { Verb = verb, Scope = scope, Actor = actor, Reason = reason }, cancellationToken: ct);
}
