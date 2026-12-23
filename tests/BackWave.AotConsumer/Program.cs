using System.Text;
using System.Text.Json;
using BackWave.AotConsumer;
using BackWave.Jobs;
using BackWave.Pro.Agents;
using BackWave.Testing;
using Microsoft.Extensions.DependencyInjection;

var mixed = new Mixed(
    "order-1",
    3,
    Shade.Deep,
    ["sku-1", "sku-2"],
    new Dictionary<string, int> { ["a"] = 1 },
    new Bin("bin-7", Shade.Pale),
    [new Bin("bin-1", Shade.Deep)],
    [4, 5],
    new Link { Next = new Link() },
    JsonDocument.Parse("""{"k":[1,true]}""").RootElement,
    JsonDocument.Parse("""["m",2]""").RootElement);
var mixedBytes = MixedWire.Serialize(mixed);
RequireJson(
    """{"Id":"order-1","Count":3,"Shade":"Deep","Skus":["sku-1","sku-2"],"Counts":{"a":1}""" +
    ""","Bin":{"BinCode":"bin-7","Shade":0},"History":[{"BinCode":"bin-1","Shade":1}],"Slots":[4,5]""" +
    ""","Head":{"Next":{"Next":null}},"Raw":{"k":[1,true]},"MaybeRaw":["m",2]}""",
    mixedBytes,
    "Mixed");
var mixedBack = MixedWire.Deserialize(mixedBytes);
Require(mixedBack.Head.Next is not null, "Mixed.Head lost its Next link");
Require(mixedBack.History.Single().BinCode == "bin-1", "Mixed.History did not round-trip");
Require(mixedBytes.AsSpan().SequenceEqual(MixedWire.Serialize(mixedBack)), "Mixed did not round-trip");

// The null path: Bin and MaybeRaw are null.
var sparse = mixed with { Bin = null, MaybeRaw = null };
var sparseBytes = MixedWire.Serialize(sparse);
RequireJson(
    """{"Id":"order-1","Count":3,"Shade":"Deep","Skus":["sku-1","sku-2"],"Counts":{"a":1},"Bin":null""" +
    ""","History":[{"BinCode":"bin-1","Shade":1}],"Slots":[4,5],"Head":{"Next":{"Next":null}}""" +
    ""","Raw":{"k":[1,true]},"MaybeRaw":null}""",
    sparseBytes,
    "Mixed with null members");
var sparseBack = MixedWire.Deserialize(sparseBytes);
Require(sparseBack.Bin is null && sparseBack.MaybeRaw is null, "Mixed did not read its null members back as null");
Require(sparseBytes.AsSpan().SequenceEqual(MixedWire.Serialize(sparseBack)), "Mixed with null members did not round-trip");

var bucket = new Bucket(
    new Dictionary<string, List<Bin>> { ["north"] = [new Bin("bin-2", Shade.Pale)] },
    "batch-1");
var bucketBytes = BucketWire.Serialize(bucket);
RequireJson(
    """{"Buckets":{"north":[{"BinCode":"bin-2","Shade":0}]},"Batch":"batch-1"}""",
    bucketBytes,
    "Bucket");
var bucketBack = BucketWire.Deserialize(bucketBytes);
Require(bucketBack.Buckets["north"].Single().Shade == Shade.Pale, "Bucket.Buckets did not round-trip");
Require(bucketBytes.AsSpan().SequenceEqual(BucketWire.Serialize(bucketBack)), "Bucket did not round-trip");

var services = new ServiceCollection();
services.UseAgents(agents => agents
    .Add<CountAgent>(o => o.Json(AgentJsonContext.Default))
    .Add<PayAgent>(o => o.Json(AgentJsonContext.Default))
    .Add<TicketGraph>(o => o.Json(AgentJsonContext.Default))
    .Add<ResearchGraph>(o => o.Json(AgentJsonContext.Default))
    .Add<EscalatingTicketGraph>(o => o.Json(AgentJsonContext.Default))
    .Add<ErrandGraph>(o => o.Json(ErrandJsonContext.Default))
    .Add<ApprovalGraph>(o => o.Json(ErrandJsonContext.Default))
    .Add<ParcelWatchGraph>(o => o.Json(ParcelJsonContext.Default))
    .UseGovernance(g => g
        .Effect<Pay, PayReceipt, PayHandler>()
        .Policy<Pay>("small-payments", r => r.Effect.Cents <= 1000 ? PolicyDecision.Allow : PolicyDecision.Deny("over 1000 cents"))));
var provider = services.BuildServiceProvider();
var harness = new BackWaveHarness(new JobRegistry(provider.GetServices<JobRegistration>()), provider);
var agentClient = harness.Client.Agents(provider);
var runId = await agentClient.StartAsync<CountAgent, Counter>(new Counter(0));
await harness.AdvanceAsync(TimeSpan.FromMinutes(1));
var waiting = await agentClient.GetRunAsync(runId);
Require(waiting?.Status == AgentRunStatus.Waiting, $"The agent run is {waiting?.Status}, not Waiting for its signal");
Require(await agentClient.SignalAsync(runId, new Proceed(10), "proceed") == AgentSignalResult.Posted, "The signal was not posted");
await harness.AdvanceAsync(TimeSpan.FromMinutes(1));
var run = await agentClient.GetRunAsync(runId);
Require(run?.Status == AgentRunStatus.Completed, $"The agent run ended {run?.Status}, not Completed");
Require(run!.History.Count == 5, $"The agent run executed {run.History.Count} nodes, not 5");
Require(run.State.Deserialize(AgentJsonContext.Default.Counter)!.Value == 13, "The agent run did not count to 3 and add the signal's 10");

var paymentId = await agentClient.StartAsync<PayAgent, Payment>(new Payment("order-1", 500, null));
await harness.AdvanceAsync(TimeSpan.FromMinutes(1));
var payment = await agentClient.GetRunAsync(paymentId);
Require(payment?.Status == AgentRunStatus.Completed, $"The paying agent run ended {payment?.Status} ({payment?.FailureReason}), not Completed");
Require(
    payment!.State.Deserialize(AgentJsonContext.Default.Payment)!.Receipt == payment.History[0].ExecutionId.ToString("D"),
    "The governed payment was not dispatched once, with the proposing node's id as its idempotency key");

var ticketId = await agentClient.StartAsync<TicketGraph, Ticket>(new Ticket("checkout is down", false, []));
await harness.AdvanceAsync(TimeSpan.FromMinutes(1));
var ticket = await agentClient.GetRunAsync(ticketId);
Require(ticket?.Status == AgentRunStatus.Completed, $"The graph agent run ended {ticket?.Status} ({ticket?.FailureReason}), not Completed");
Require(
    string.Join(",", ticket!.History.Select(h => h.Node)) == "triage,page,close",
    $"The graph agent ran {string.Join(",", ticket.History.Select(h => h.Node))}, not triage,page,close");
Require(
    string.Join(",", ticket.State.Deserialize(AgentJsonContext.Default.Ticket)!.Log) == "triage,page,close",
    "The graph agent's steps did not each add to its state");

var researchId = await agentClient.StartAsync<ResearchGraph, Research>(new Research("durable agents", [], []));
await harness.AdvanceAsync(TimeSpan.FromMinutes(1));
var research = await agentClient.GetRunAsync(researchId);
Require(research?.Status == AgentRunStatus.Completed, $"The parallel graph agent run ended {research?.Status} ({research?.FailureReason}), not Completed");
Require(
    string.Join(",", research!.History.Select(h => h.Node)) == "plan,search-web,search-documents,search-database,merge-findings,evaluate,generate-report",
    $"The parallel graph agent ran {string.Join(",", research.History.Select(h => h.Node))}, not its plan, three branches, join, evaluate, and report");
var researched = research.State.Deserialize(AgentJsonContext.Default.Research)!;
Require(
    string.Join(",", researched.Findings) == "database,documents,web" && string.Join(",", researched.Log) == "plan,merge,evaluate,report",
    "The parallel graph agent's join did not read every branch's state");
Console.WriteLine("A graph agent ran a parallel block of three branches, and its join read every branch.");

var escalationId = await agentClient.StartAsync<EscalatingTicketGraph, Ticket>(new Ticket("checkout is down", false, []));
await harness.AdvanceAsync(TimeSpan.FromMinutes(1));
var escalation = await agentClient.GetRunAsync(escalationId);
Require(
    escalation?.Status == AgentRunStatus.Completed,
    $"The graph agent with a fragment and an include ended {escalation?.Status} ({escalation?.FailureReason}), not Completed");
Require(
    string.Join(",", escalation!.History.Select(h => h.Node)) == "intake/triage,intake/page,escalation/Assess,escalation/Escalate,close",
    $"The graph agent with a fragment and an include ran {string.Join(",", escalation.History.Select(h => h.Node))}");
Require(
    string.Join(",", escalation.State.Deserialize(AgentJsonContext.Default.Ticket)!.Log) == "triage,page,assess,escalate,close",
    "The fragment's steps and the included class's nodes did not each add to the graph's state");

var errandId = await agentClient.StartAsync<ErrandGraph, Errand>(new Errand("order-2", []));
var lateErrandId = await agentClient.StartAsync<ErrandGraph, Errand>(new Errand("order-3", []));
await harness.AdvanceAsync(TimeSpan.FromMinutes(10));
var parked = await agentClient.GetRunAsync(errandId);
Require(parked?.Wait?.WaitKey == "aot-proceed", $"The durable graph run is {parked?.Status}, not waiting for its signal");
Require(await agentClient.SignalAsync(errandId, new Proceed(7), "proceed-errand") == AgentSignalResult.Posted, "The durable graph's signal was not posted");
await harness.AdvanceAsync(ErrandGraph.Patience + TimeSpan.FromMinutes(1));
foreach (var (id, positions, log) in new[]
{
    (errandId, "prepare,proceed,proceed,pay,pay,pay-agent,pay-agent,finish", "prepare,proceed,finish"),
    (lateErrandId, "prepare,proceed,proceed,remind,pay,pay,pay-agent,pay-agent,finish", "prepare,remind,finish"),
})
{
    var errand = await agentClient.GetRunAsync(id);
    Require(errand?.Status == AgentRunStatus.Completed, $"The durable graph run ended {errand?.Status} ({errand?.FailureReason}), not Completed");
    var ran = string.Join(",", errand!.History.Select(h => h.Node));
    Require(ran == positions, $"The durable graph ran {ran}, not {positions}");
    var done = errand.State.Deserialize(ErrandJsonContext.Default.Errand)!;
    Require(string.Join(",", done.Log) == log, $"The durable graph's state logged {string.Join(",", done.Log)}, not {log}");
    Require(done.Receipt is { Length: > 0 } and not "unpaid", "The durable graph's payment was not dispatched and folded in");
    Require(done.ChildReceipt is { Length: > 0 } and not "no child receipt", "The durable graph's child run did not complete and fold in");
}
Require(
    (await agentClient.GetRunAsync(errandId))!.State.Deserialize(ErrandJsonContext.Default.Errand)!.Bonus == 7,
    "The durable graph did not fold its signal into its state");

var smallPayId = await agentClient.StartAsync<ApprovalGraph, Errand>(new Errand("order-4", []));
var largePayId = await agentClient.StartAsync<ApprovalGraph, Errand>(new Errand("order-5", [], Bonus: 400));
await harness.AdvanceAsync(TimeSpan.FromMinutes(1));
var asking = await agentClient.GetRunAsync(largePayId);
Require(asking?.Wait?.Reason == AgentWaitReason.Approval, $"The approval graph's payment of 500 cents is {asking?.Status}, not waiting for an approval");
Require(
    await agentClient.ApproveAsync(largePayId, asking!.Wait!.Approval!.ActionHash, "aot-approver") == AgentApprovalResult.Posted,
    "The approval of the graph's payment was not posted");
await harness.AdvanceAsync(TimeSpan.FromMinutes(1));
foreach (var id in new[] { smallPayId, largePayId })
{
    var paid = await agentClient.GetRunAsync(id);
    Require(paid?.Status == AgentRunStatus.Completed, $"The approval graph run ended {paid?.Status} ({paid?.FailureReason}), not Completed");
    Require(
        paid!.State.Deserialize(ErrandJsonContext.Default.Errand)!.Receipt is { Length: > 0 } and not "unpaid",
        "The approval graph's payment was not dispatched and folded in");
}
var deliveredId = await agentClient.StartAsync<ParcelWatchGraph, Parcel>(new Parcel("parcel-1", DeliveredAt: 2));
var lostId = await agentClient.StartAsync<ParcelWatchGraph, Parcel>(new Parcel("parcel-2", DeliveredAt: null));
await harness.AdvanceAsync(ParcelWatchGraph.Interval * (ParcelWatchGraph.Checks + 1));
var delivered = await agentClient.GetRunAsync(deliveredId);
Require(delivered?.Status == AgentRunStatus.Completed, $"The looping graph run ended {delivered?.Status} ({delivered?.FailureReason}), not Completed");
Require(delivered!.History.Count == 2, $"The looping graph ran {delivered.History.Count} checks, not the 2 until its Until held");
var lost = await agentClient.GetRunAsync(lostId);
Require(
    lost?.Status == AgentRunStatus.Failed && lost.FailureReason == "parcel parcel-2 was not delivered",
    $"The capped looping graph run ended {lost?.Status} ({lost?.FailureReason}), not Failed by its branch");
Require(lost!.History.Count == ParcelWatchGraph.Checks, $"The looping graph ran {lost.History.Count} checks, not its cap of {ParcelWatchGraph.Checks}");
Console.WriteLine("A looping graph agent ended by its Until and by its MaxIterations, a minute between passes.");

var chart = ErrandGraph.Definition.Topology.ToMermaid();
Require(chart.Contains("    pay_agent --> finish : outcome\n", StringComparison.Ordinal), $"The durable graph's chart lacks its child's outcome edge:\n{chart}");
var manifest = Path.Combine(Path.GetTempPath(), $"aot-errand-{Guid.NewGuid():N}.mmd");
File.WriteAllText(manifest, chart);
AgentGraphManifest.Verify(chart, manifest);
File.Delete(manifest);
var moved = AgentGraph<Errand>.Create("aot-moved").Version(2).Then<FinishNode>(name: "done").Moved("finish", "done").Build();
Require(moved.Moved.GetValueOrDefault("finish") == "done", "The graph's move did not reach its definition");
Console.WriteLine($"A graph agent charted {ErrandGraph.Definition.Topology.Edges.Count} edges, matched its manifest, and moved a renamed position.");
var loopChart = ParcelWatchGraph.Definition.Topology.ToMermaid();
Require(
    loopChart.Contains("    state \"check-parcel-loop (loop)\" as check_parcel_loop {\n", StringComparison.Ordinal)
        && loopChart.Contains("        check_parcel_loop_until --> check_parcel : again, delay 1 minute\n", StringComparison.Ordinal),
    $"The looping graph's chart lacks its loop group or its edge back:\n{loopChart}");
Console.WriteLine("A looping graph agent charted its loop as a group, with a choice at its end that exits or goes back.");

Console.WriteLine(
    "Every job round-tripped through its generated codec, an agent ran to completion through a signal, a governed effect was dispatched, " +
    "and a graph agent took its branch.");
return 0;

static void Require(bool condition, string failure)
{
    if (!condition)
    {
        throw new InvalidOperationException(failure);
    }
}

// Compares the first write with a literal, because a member that is lost on write is lost from every write.
static void RequireJson(string expected, byte[] actual, string job)
{
    var json = Encoding.UTF8.GetString(actual);
    Require(json == expected, $"{job} wrote unexpected JSON.\nExpected: {expected}\nActual:   {json}");
}
