using System.Text.Json;
using BackWave.Pro.Agents;
using BackWave.Storage;
using Decide = BackWave.Pro.Agents.AgentSlotDecision;
using Status = BackWave.Pro.Agents.AgentSlotStatus;

namespace BackWave.Pro.Dashboard.Tests;

internal sealed class SlotChain(DateTimeOffset start, Guid segment)
{
    private readonly List<AgentSlotView> _slots = [];

    public SlotChain()
        : this(Fixtures.T0, Guid.NewGuid())
    {
    }

    public Guid Segment { get; } = segment;

    public DateTimeOffset Clock { get; private set; } = start;

    public IReadOnlyList<AgentSlotView> Slots => _slots;

    public AgentSlotView Node(
        string node, Decide? decision, Status status = Status.Committed, int attempts = 1, double seconds = 1, string? branch = null, Guid? id = null,
        DateTimeOffset? due = null)
        => Add(AgentSlotKind.Node, node, null, decision, status, attempts, seconds, branch, id, due);

    public AgentSlotView Governed(
        string effect, Decide? decision, Status status = Status.Committed, double seconds = 0.2, Guid? id = null, DateTimeOffset? due = null, int? attempts = null)
        => Add(AgentSlotKind.Governed, null, effect, decision, status, attempts ?? (status == Status.Queued ? 0 : 1), seconds, null, id, due);

    public AgentSlotView Pass(Decide decision) => Add(AgentSlotKind.PassThrough, null, null, decision, Status.Committed, 1, 0.03, null, null, null);

    public AgentSlotView FanOut(string node, string join, params (string Branch, string Node)[] branches)
    {
        var routes = branches.Select(b => new AgentBranchRoute(b.Branch, b.Node)).ToList();
        Node(node, new Decide.FanOut(routes, join));
        return Pass(new Decide.Fork(routes, join));
    }

    public IReadOnlyList<AgentSlotView> Branches(params (string Branch, string Node, Decide? Decision, Status Status, int Attempts, double Seconds)[] branches)
    {
        var from = Clock;
        var added = new List<AgentSlotView>();
        var latest = from;
        foreach (var b in branches)
        {
            Clock = from;
            added.Add(Node(b.Node, b.Decision, b.Status, b.Attempts, b.Seconds, b.Branch));
            latest = Clock > latest ? Clock : latest;
        }
        Clock = latest;
        return added;
    }

    public void Pause(TimeSpan span) => Clock += span;

    private AgentSlotView Add(
        AgentSlotKind kind, string? node, string? effect, Decide? decision, Status status, int attempts, double seconds, string? branch, Guid? id,
        DateTimeOffset? due)
    {
        var queued = Clock;
        var open = status is Status.Queued or Status.Running or Status.Retrying;
        var started = status == Status.Queued ? (DateTimeOffset?)null : queued.AddMilliseconds(50);
        var ended = open ? (DateTimeOffset?)null : started!.Value.AddSeconds(seconds);
        var slot = new AgentSlotView
        {
            ExecutionId = id ?? Guid.NewGuid(),
            Segment = Segment,
            Kind = kind,
            Node = node,
            Branch = branch,
            Effect = effect,
            Status = status,
            Attempts = status == Status.Queued ? 0 : attempts,
            DueAt = due ?? queued,
            QueuedAt = queued,
            StartedAt = started,
            EndedAt = ended,
            Decision = decision,
        };
        _slots.Add(slot);
        Clock = (ended ?? started ?? queued).AddMilliseconds(100);
        return slot;
    }
}

internal sealed record Scenario(string StartNode, IReadOnlyList<string> Nodes, AgentRun Run, IReadOnlyList<AgentSlotView> Slots, DateTimeOffset Now)
{
    public AgentGraphModel Graph() => AgentGraph.Observe(StartNode, Nodes, Slots, Run);

    public AgentSlotView Slot(Func<AgentSlotView, bool> match) => Slots.Single(match);
}

internal static class Fixtures
{
    public static readonly DateTimeOffset T0 = new(2026, 12, 16, 9, 0, 0, TimeSpan.Zero);

    public static readonly Guid QuarantineId = Guid.Parse("91c2f0a7-3e5d-4b18-a6c9-0d7e4f2b8a13");

    public static readonly Guid DisableId = Guid.Parse("3d7a9e01-b6c4-4f25-8e13-a0f9d2c6b754");

    public static readonly Guid ProvisionChild = Guid.Parse("91d4c7e8-2a6b-4f13-8e09-c5b7a2d4f61e");

    public static readonly Guid KycChild = Guid.Parse("b3f0a6c2-7e19-4a8d-9c45-21d7e8f0b934");

    private static readonly (string, string)[] Sources = [("eu-oj", "Search"), ("news", "Search"), ("arxiv", "Search")];

    public static Scenario Research()
    {
        var chain = new SlotChain();
        chain.FanOut("Plan", "Evaluate", Sources);
        chain.Branches(
            ("eu-oj", "Search", new Decide.Complete(), Status.Committed, 1, 6.1),
            ("news", "Search", new Decide.Complete(), Status.Committed, 1, 4.3),
            ("arxiv", "Search", new Decide.Complete(), Status.Committed, 2, 7.9));
        chain.FanOut("Evaluate", "Evaluate", Sources);
        chain.Branches(
            ("eu-oj", "Search", new Decide.Complete(), Status.Committed, 1, 5.2),
            ("news", "Search", new Decide.Complete(), Status.Committed, 1, 3.8),
            ("arxiv", "Search", new Decide.Fail("arxiv rate-limited after 3 attempts"), Status.Committed, 3, 1.1));
        chain.Node("Evaluate", new Decide.Continue("Draft"));
        var draft = chain.Node("Draft", new Decide.Propose("publish-article", "Publish"), seconds: 18.6);
        chain.Governed("publish-article", new Decide.AwaitApproval("publish-article", draft.ExecutionId, "sha256:9c1e", ["cms.publish"], T0.AddDays(2)));
        chain.Pause(TimeSpan.FromMinutes(134));
        chain.Governed("publish-article", new Decide.Govern("publish-article", draft.ExecutionId, AgentEffectOutcome.Succeeded, null, "Publish"));
        chain.Node("Publish", new Decide.Complete(), seconds: 1.4);
        var run = Run(chain, AgentRunStatus.Completed, nodes: 12, max: 60);
        return new Scenario("Plan", ["AskScope", "Draft", "Evaluate", "Plan", "Publish", "Search"], run, chain.Slots, chain.Clock);
    }

    public static Scenario Refund()
    {
        var chain = new SlotChain();
        chain.Node("Triage", new Decide.Continue("LookupOrder"), seconds: 1.9);
        chain.Node("LookupOrder", new Decide.Continue("ProposeRefund"), seconds: 0.6);
        var propose = chain.Node("ProposeRefund", new Decide.Propose("issue-refund", "Notify"), seconds: 2.8);
        var deadline = chain.Clock.AddHours(48);
        chain.Governed("issue-refund", new Decide.AwaitApproval("issue-refund", propose.ExecutionId, "sha256:4be0c2", ["payments.refund"], deadline));
        var waiting = chain.Governed("issue-refund", null, Status.Queued, due: deadline);
        var now = chain.Clock.AddMinutes(47);
        var parameters = JsonDocument.Parse("""{"orderId":"ORD-58213","amount":480.0,"currency":"EUR"}""").RootElement;
        var wait = new AgentWait(AgentWaitReason.Approval, deadline, "approval:sha256:4be0c2")
        {
            Approval = new AgentPendingApproval(propose.ExecutionId, "issue-refund", "sha256:4be0c2", parameters) { RequiredCapabilities = ["payments.refund"] },
            ExecutionId = waiting.ExecutionId,
        };
        var run = Run(chain, AgentRunStatus.Waiting, wait, nodes: 3, max: 25);
        return new Scenario("Triage", ["Close", "LookupOrder", "Notify", "ProposeRefund", "Triage"], run, chain.Slots, now);
    }

    public static Scenario RefundAgain()
    {
        var chain = new SlotChain();
        chain.Node("Triage", new Decide.Continue("ProposeRefund"));
        var first = chain.Node("ProposeRefund", new Decide.Propose("issue-refund", "Notify"));
        chain.Governed("issue-refund", new Decide.AwaitApproval("issue-refund", first.ExecutionId, "sha256:aa", [], T0.AddDays(2)));
        chain.Governed("issue-refund", new Decide.Govern("issue-refund", first.ExecutionId, AgentEffectOutcome.Succeeded, null, "Notify"));
        chain.Node("Notify", new Decide.Continue("ProposeRefund"));
        var second = chain.Node("ProposeRefund", new Decide.Propose("issue-refund", "Notify"));
        chain.Governed("issue-refund", new Decide.AwaitApproval("issue-refund", second.ExecutionId, "sha256:bb", [], T0.AddDays(2)));
        var waiting = chain.Governed("issue-refund", null, AgentSlotStatus.Queued);
        var wait = new AgentWait(AgentWaitReason.Approval, T0.AddDays(2))
        {
            Approval = new AgentPendingApproval(second.ExecutionId, "issue-refund", "sha256:bb", default),
            ExecutionId = waiting.ExecutionId,
        };
        return new Scenario(
            "Triage", ["Notify", "ProposeRefund", "Triage"], Run(chain, AgentRunStatus.Waiting, wait), chain.Slots, chain.Clock);
    }

    public static Scenario Quarantined()
    {
        var chain = new SlotChain();
        chain.FanOut("Plan", "Evaluate", ("web", "Search"), ("filings", "Search"));
        chain.Branches(
            ("web", "Search", new Decide.Complete(), Status.Committed, 1, 5.0),
            ("filings", "Search", new Decide.Complete(), Status.Committed, 1, 6.6));
        chain.Node("Evaluate", new Decide.Continue("AskScope"), seconds: 2.2);
        chain.Node("AskScope", new Decide.Suspend("approve-scope", null), seconds: 0.4);
        chain.Node("AskScope", new Decide.WaitOn("approve-scope", null, null), seconds: 0.02);
        var waiting = chain.Node("AskScope", null, Status.Queued, due: DateTimeOffset.MaxValue);
        var wait = new AgentWait(AgentWaitReason.Quarantined, null, "approve-scope") { ExecutionId = waiting.ExecutionId };
        var run = Run(chain, AgentRunStatus.Waiting, wait, nodes: 6, max: 60);
        return new Scenario("Plan", ["AskScope", "Draft", "Evaluate", "Plan", "Publish", "Search"], run, chain.Slots, chain.Clock.AddMinutes(29));
    }

    public static AgentControlDecision QuarantineDecision() => new(
        AgentControlMode.Quarantine,
        ["web.scrape"],
        ["Revoke capability web.scrape [e6b14d0c-2f87-4a93-b5c1-8d0e7f3a9b24]", $"Quarantine tenant=globex [{QuarantineId}]"])
    {
        Matches =
        [
            new AgentControlMatch(
                Guid.Parse("e6b14d0c-2f87-4a93-b5c1-8d0e7f3a9b24"), ControlVerb.Revoke, AgentControlScope.Capability("web.scrape"), AgentControlMode.Proceed,
                "web.scrape", "sec-oncall", "scraper bypasses robots.txt"),
            new AgentControlMatch(
                QuarantineId, ControlVerb.Quarantine, AgentControlScope.Attribute("tenant", "globex"), AgentControlMode.Quarantine, null, "sec-oncall",
                "suspected prompt injection"),
        ],
    };

    public static Scenario Failed()
    {
        var chain = new SlotChain();
        chain.Node("Fetch", new Decide.Continue("Match"), seconds: 11.2);
        chain.Node("Match", null, Status.Failed, attempts: 5, seconds: 150);
        var run = Run(
            chain, AgentRunStatus.Failed, failure: "Node 'Match' ended DeadLettered: NpgsqlException: Timeout during reading attempt", nodes: 2, max: 40);
        return new Scenario("Fetch", ["Fetch", "Match", "Post", "Report"], run, chain.Slots, chain.Clock);
    }

    public static Scenario Child()
    {
        var chain = new SlotChain();
        chain.Node("Start", new Decide.StartChild("kyc-check", "RunKyc"), seconds: 0.7);
        chain.Node("RunKyc", new Decide.WaitOn(null, KycChild, null), seconds: 0.1);
        chain.Pause(TimeSpan.FromMinutes(5));
        chain.Node("RunKyc", new Decide.StartChild("provision-workspace", "Provision"), seconds: 1.1);
        chain.Node("Provision", new Decide.WaitOn(null, ProvisionChild, null), seconds: 0.1);
        var waiting = chain.Node("Provision", null, Status.Queued, due: DateTimeOffset.MaxValue);
        var wait = new AgentWait(AgentWaitReason.Child, null) { ChildRunId = ProvisionChild, ExecutionId = waiting.ExecutionId };
        var run = Run(chain, AgentRunStatus.Waiting, wait, nodes: 3, max: 20);
        return new Scenario("Start", ["Provision", "RunKyc", "Start", "Welcome"], run, chain.Slots, chain.Clock.AddMinutes(16));
    }

    public static Scenario DelayLoop(int checks = 8)
    {
        var chain = new SlotChain();
        for (var i = 1; i < checks; i++)
        {
            var until = chain.Clock.AddSeconds(0.95).AddHours(1);
            chain.Node("Check", new Decide.Delay(until, "Check"), seconds: 0.9);
            chain.Pass(new Decide.Release(until, "Check"));
            chain.Pause(until - chain.Clock);
        }
        var next = chain.Clock.AddMinutes(48);
        chain.Node("Check", null, Status.Queued, due: next);
        var wait = new AgentWait(AgentWaitReason.Delay, next);
        var run = Run(chain, AgentRunStatus.Waiting, wait, nodes: checks, max: 100);
        return new Scenario("Check", ["Check"], run, chain.Slots, chain.Clock);
    }

    public static Scenario MixedKinds()
    {
        var chain = new SlotChain();
        chain.Node("Check", new Decide.Continue("Check"));
        chain.Node("Check", new Decide.Delay(chain.Clock.AddMinutes(5), "Check"));
        chain.Node("Check", new Decide.Delay(chain.Clock.AddMinutes(5), "Check"));
        chain.Node("Check", new Decide.Continue("Report"));
        chain.Node("Report", new Decide.Continue("Check"));
        chain.Node("Check", new Decide.Delay(chain.Clock.AddMinutes(5), "Report"));
        chain.Node("Report", new Decide.Complete());
        return new Scenario("Check", ["Check", "Report"], Run(chain, AgentRunStatus.Completed), chain.Slots, chain.Clock);
    }

    public static Scenario Paused()
    {
        var chain = new SlotChain();
        chain.Node("Triage", new Decide.Continue("LookupOrder"), seconds: 1.7);
        chain.Node("LookupOrder", new Decide.Hold(AgentWaitReason.Paused, DisableId), seconds: 0.02);
        chain.Node("LookupOrder", null, Status.Queued);
        var run = Run(chain, AgentRunStatus.Waiting, new AgentWait(AgentWaitReason.Paused, null), nodes: 1, max: 25);
        return new Scenario("Triage", ["Close", "LookupOrder", "Notify", "ProposeRefund", "Triage"], run, chain.Slots, chain.Clock.AddMinutes(29));
    }

    public static Scenario Survey()
    {
        var chain = new SlotChain();
        chain.FanOut("Plan", "Merge", ("web", "Search"), ("docs", "Search"), ("broken", "Explode"));
        chain.Branches(
            ("web", "Search", new Decide.Complete(), Status.Committed, 1, 1),
            ("docs", "Search", new Decide.Complete(), Status.Committed, 1, 1),
            ("broken", "Explode", null, Status.Failed, 2, 1));
        chain.Node("Merge", new Decide.Continue("Report"));
        chain.Node("Report", new Decide.Complete());
        var run = Run(chain, AgentRunStatus.Completed, nodes: 6);
        return new Scenario("Plan", ["Explode", "Merge", "Plan", "Report", "Search"], run, chain.Slots, chain.Clock);
    }

    public static AgentRun Run(
        SlotChain chain, AgentRunStatus status, AgentWait? wait = null, string? failure = null, int nodes = 0, int? max = null)
    {
        var runId = chain.Segment;
        return new AgentRun
        {
            RunId = runId,
            Agent = "agent",
            Version = 1,
            Attributes = ScopeAttributes.Empty,
            Status = status,
            FailureReason = failure,
            Wait = wait,
            History = [],
            Pending = [],
            State = JsonDocument.Parse("{}").RootElement,
            Totals = new AgentRunTotals(nodes, new Dictionary<string, long>()),
            Segments = [runId],
            StartedAt = T0,
            MaxNodeExecutions = max,
        };
    }

    public static JobTransition Transition(long ordinal, int minute, JobState state, int attempt, string? detail = null)
        => new(ordinal, T0.AddMinutes(minute), state, attempt, detail);
}
