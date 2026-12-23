using System.Collections;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using BackWave.Storage;

namespace BackWave.Agents.Simulation.Harness;

/// <summary>
/// The SHA-256 of one canonical line per event, store call and its result, and node run, in order. Two runs
/// of one plan that hash the same took the same steps. It keeps the last lines for a failure message.
/// </summary>
internal sealed class SimTrace(DateTimeOffset start, bool keepAll) : IDisposable
{
    private const int TailLength = 60;

    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private readonly Queue<string> _tail = new();

    public long Count { get; private set; }

    public List<string>? All { get; } = keepAll ? [] : null;

    public IEnumerable<string> Tail => _tail;

    public void Line(DateTimeOffset now, string text)
    {
        var line = string.Create(CultureInfo.InvariantCulture, $"{Count++} +{(now - start).TotalSeconds:0.000} {text}");
        _hash.AppendData(Encoding.UTF8.GetBytes(line + "\n"));
        All?.Add(line);
        _tail.Enqueue(line);
        if (_tail.Count > TailLength)
        {
            _tail.Dequeue();
        }
    }

    public string Hash() => Convert.ToHexString(_hash.GetCurrentHash());

    public void Dispose() => _hash.Dispose();

    /// <summary>A canonical text for a store call's argument or result.</summary>
    public static string Of(object? value) => value switch
    {
        null => "null",
        string text => text,
        DateTimeOffset instant => instant.UtcTicks.ToString(CultureInfo.InvariantCulture),
        ReadOnlyMemory<byte> bytes => Bytes(bytes.Span),
        KeyValuePair<Guid, ReadOnlyMemory<byte>> output => $"{output.Key:N} {Bytes(output.Value.Span)}",
        byte[] bytes => Bytes(bytes),
        JobRecord job => string.Create(
            CultureInfo.InvariantCulture,
            $"{job.JobId:N} {job.WireName} {job.State} a{job.Attempt} due {job.DueTime.UtcTicks} lease {job.LeaseOwner}"),
        ClaimResult claim => $"{Of(claim.Jobs)} next {Of(claim.NextDue)}",
        ClaimRequest request => $"{request.WorkerId} {Of(request.Queues)} max {request.MaxJobs} lease {Of(request.LeaseDuration)} at {Of(request.Now)}",
        ControlSet controls => $"epoch {controls.Epoch} {Of(controls.Active)}",
        Core.RetryDisposition retry => $"max {retry.MaxAttempts} backoff {Of(retry.BackoffByAttempt)}",
        NewJob job => string.Create(
            CultureInfo.InvariantCulture,
            $"{job.JobId:N} {job.WireName} {job.Queue} due {job.DueTime.UtcTicks} payload {Of(job.Payload)} {job.Mode} after {Of(job.Parents)}"),
        WaitRequest wait => $"{wait.WorkflowId:N} slot {wait.SlotId:N} waits {wait.WaitKey} until {Of(wait.Deadline)} then {Of(wait.Successor)}",
        ControlHoldRequest hold => $"{hold.WorkflowId:N} slot {hold.SlotId:N} {hold.Reason} by {hold.ControlId:N} then {Of(hold.Successor)}",
        SignalPost post => $"{post.WorkflowId:N} {post.SignalId:N} {post.WaitKey} {post.DedupeKey} payload {Of(post.Payload)}",
        InboxSignal signal => string.Create(
            CultureInfo.InvariantCulture,
            $"#{signal.Sequence} {signal.SignalId:N} {signal.WaitKey} {signal.DedupeKey} payload {Of(signal.Payload)} by {Of(signal.ConsumedBy)}"),
        WaitDecision.Claimed claimed => $"Claimed {Of(claimed.Signal)}",
        OutcomeReport row => $"{row.JobId:N} a{row.Attempt} {row.WorkerId} {row.Outcome} output {Of(row.Output)}",
        WorkflowGraph graph => $"{graph.WorkflowId:N} {graph.Status} {Of(graph.Members)}",
        WorkflowDefinition workflow => $"{workflow.WorkflowId:N} append {workflow.IsAppend} {Of(workflow.Members.Select(m => $"{m.JobId:N} due {m.DueTime.UtcTicks}"))}",
        RunContinuation continuation => $"{continuation.RunId:N} from {continuation.From:N} to {Of(continuation.Segment)} attributes {Of(continuation.Attributes)} "
            + $"states {Of(continuation.States)} output {Of(continuation.Output)}",
        GovernanceRecord record => $"{record with { Detail = null, RunAttributes = null! }} detail {Of(record.Detail)} attributes {Of(record.RunAttributes)}",
        GovernanceRecordRow row => $"#{row.Sequence} at {Of(row.RecordedAt)} {Of(row.Record)}",
        IEnumerable items => "[" + string.Join(", ", items.Cast<object?>().Select(Of)) + "]",
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };

    private static string Bytes(ReadOnlySpan<byte> bytes) => $"{bytes.Length}b:{Convert.ToHexString(SHA256.HashData(bytes), 0, 4)}";
}
