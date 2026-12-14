using System.Data.Common;
using System.Text;

namespace BackWave.Storage.InMemory;

public sealed partial class InMemoryJobStore : IGovernanceAuditStore
{
    private static readonly IReadOnlySet<RunAttribute> NoRunAttributes = new HashSet<RunAttribute>();

    // The governance audit trail by sequence, apart from the workflows: deleting a workflow never deletes a
    // record. Each run's audit attributes outlive its index rows and go with its last record.
    private readonly SortedDictionary<long, GovernanceRecordRow> _governance = [];
    private readonly Dictionary<Guid, long> _governanceSequences = [];
    private readonly Dictionary<Guid, HashSet<RunAttribute>> _governanceRunAttributes = [];
    private readonly Dictionary<Guid, GovernanceHoldRow> _governanceHolds = [];
    private long _governanceSequence;

    /// <inheritdoc/>
    public ValueTask<GovernanceWriteResult> RecordDecisionAsync(
        GovernanceRecord decision, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(decision);
        if (decision.ExecutionId is null || decision.Attempt is null || decision.ControlEpoch is null)
        {
            throw new ArgumentException("A decision record names its execution, its attempt, and the control epoch it was decided under.", nameof(decision));
        }
        RequireWritable(decision);
        var memoryTransaction = transaction is null ? null : Enlist(transaction);
        lock (_gate)
        {
            var result = DecideLocked(decision, now, memoryTransaction?.PendingGovernance ?? []);
            if (result == GovernanceWriteResult.Recorded)
            {
                if (memoryTransaction is null)
                {
                    AppendGovernanceRecordLocked(decision, now);
                }
                else
                {
                    memoryTransaction.AddPendingGovernance(new PendingGovernance.Decision(decision, now));
                }
            }
            return ValueTask.FromResult(result);
        }
    }

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<GovernanceWriteResult>> AppendGovernanceRecordsAsync(
        IReadOnlyList<GovernanceRecord> records, DateTimeOffset now, DbTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);
        foreach (var record in records)
        {
            ArgumentNullException.ThrowIfNull(record, nameof(records));
            RequireWritable(record);
        }
        var memoryTransaction = transaction is null ? null : Enlist(transaction);
        lock (_gate)
        {
            var buffered = memoryTransaction?.PendingGovernance ?? [];
            var results = new GovernanceWriteResult[records.Count];
            var seen = new HashSet<Guid>();
            for (var i = 0; i < records.Count; i++)
            {
                results[i] = seen.Add(records[i].RecordId) && !IsRecordedLocked(records[i].RecordId, buffered)
                    ? GovernanceWriteResult.Recorded
                    : GovernanceWriteResult.AlreadyRecorded;
            }
            if (memoryTransaction is null)
            {
                foreach (var record in records)
                {
                    AppendGovernanceRecordLocked(record, now);
                }
            }
            else
            {
                memoryTransaction.AddPendingGovernance(new PendingGovernance.Append(records, now));
            }
            return ValueTask.FromResult<IReadOnlyList<GovernanceWriteResult>>(results);
        }
    }

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<GovernanceRecordRow>> ListGovernanceRecordsAsync(
        GovernanceRecordQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var limit = ClampPage(query.Limit, nameof(query));
        lock (_gate)
        {
            return ValueTask.FromResult<IReadOnlyList<GovernanceRecordRow>>(
            [
                .. _governance.Values
                    .Where(row => row.Sequence > query.After && Matches(row.Record, query))
                    .Take(limit)
                    .Select(ReadLocked),
            ]);
        }
    }

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<GovernanceRecordRow>> ListOpenDispatchesAsync(
        Guid? executionId, long after, int limit, CancellationToken cancellationToken = default)
    {
        var page = ClampPage(limit, nameof(limit));
        lock (_gate)
        {
            var resolved = _governance.Values
                .Where(row => row.Record is { Kind: GovernanceRecordKind.Outcome or GovernanceRecordKind.OutcomeUnknown, RelatedId: not null })
                .Select(row => row.Record.RelatedId!.Value)
                .ToHashSet();
            return ValueTask.FromResult<IReadOnlyList<GovernanceRecordRow>>(
            [
                .. _governance.Values
                    .Where(row => row.Sequence > after
                        && row.Record is { Kind: GovernanceRecordKind.EffectDecision, Decision: GovernanceDecision.Allow }
                        && (executionId is null || row.Record.ExecutionId == executionId)
                        && !resolved.Contains(row.Record.RecordId))
                    .Take(page)
                    .Select(ReadLocked),
            ]);
        }
    }

    /// <inheritdoc/>
    public ValueTask<GovernanceHoldPlaceResult> PlaceGovernanceHoldAsync(
        GovernanceHold hold, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        RequireWritable(hold);
        var memoryTransaction = transaction is null ? null : Enlist(transaction);
        lock (_gate)
        {
            var result = PlanPlaceHoldLocked(hold, memoryTransaction?.PendingGovernance ?? []);
            if (result == GovernanceHoldPlaceResult.Placed)
            {
                if (memoryTransaction is null)
                {
                    PlaceGovernanceHoldLocked(hold, now);
                }
                else
                {
                    memoryTransaction.AddPendingGovernance(new PendingGovernance.PlaceHold(hold, now));
                }
            }
            return ValueTask.FromResult(result);
        }
    }

    /// <inheritdoc/>
    public ValueTask<GovernanceHoldReleaseResult> ReleaseGovernanceHoldAsync(
        Guid holdId, string actor, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        RequireActor(actor, $"the release of hold {holdId}");
        var memoryTransaction = transaction is null ? null : Enlist(transaction);
        lock (_gate)
        {
            var result = PlanReleaseHoldLocked(holdId, memoryTransaction?.PendingGovernance ?? []);
            if (result == GovernanceHoldReleaseResult.Released)
            {
                if (memoryTransaction is null)
                {
                    ReleaseGovernanceHoldLocked(holdId, actor, now);
                }
                else
                {
                    memoryTransaction.AddPendingGovernance(new PendingGovernance.ReleaseHold(holdId, actor, now));
                }
            }
            return ValueTask.FromResult(result);
        }
    }

    /// <inheritdoc/>
    public ValueTask<GovernanceHoldRow?> GetGovernanceHoldAsync(Guid holdId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return ValueTask.FromResult(_governanceHolds.GetValueOrDefault(holdId));
        }
    }

    /// <inheritdoc/>
    public ValueTask<int> PurgeGovernanceRecordsAsync(DateTimeOffset cutoff, int maxRecords, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRecords, 1);
        var batch = Math.Min(maxRecords, _bounds.MaxPurgeBatch);
        lock (_gate)
        {
            var kept = HeldRecordsLocked(cutoff);
            var purged = _governance.Values
                .Where(row => row.RecordedAt < cutoff && !kept.Contains(row.Record.RecordId))
                .Take(batch)
                .ToList();
            foreach (var row in purged)
            {
                _governance.Remove(row.Sequence);
                _governanceSequences.Remove(row.Record.RecordId);
            }
            foreach (var run in purged.Select(row => row.Record.RunId).OfType<Guid>().Distinct())
            {
                if (!_governance.Values.Any(row => row.Record.RunId == run))
                {
                    _governanceRunAttributes.Remove(run);
                }
            }
            return ValueTask.FromResult(purged.Count);
        }
    }

    /// <summary>
    /// The ids of the records a hold keeps at <paramref name="cutoff"/>: those its scope names, those related to
    /// it, and, to a fixed point, those related to a kept record. The caller must hold the gate.
    /// </summary>
    private HashSet<Guid> HeldRecordsLocked(DateTimeOffset cutoff)
    {
        var keeping = _governanceHolds.Values.Where(h => h.ReleasedAt is null || h.ReleasedAt >= cutoff).Select(h => h.Hold).ToList();
        var holdIds = keeping.Select(h => h.HoldId).ToHashSet();
        var kept = _governance.Values
            .Where(row => (row.Record.RelatedId is { } related && holdIds.Contains(related))
                || keeping.Any(h => h.Scope.Names(row.Record, RunAttributesLocked(row.Record.RunId))))
            .Select(row => row.Record.RecordId)
            .ToHashSet();
        var grew = kept.Count > 0;
        while (grew)
        {
            grew = false;
            foreach (var row in _governance.Values)
            {
                if (row.Record.RelatedId is { } related && kept.Contains(related) && kept.Add(row.Record.RecordId))
                {
                    grew = true;
                }
            }
        }
        return kept;
    }

    private IReadOnlySet<RunAttribute> RunAttributesLocked(Guid? runId)
        => runId is { } run && _governanceRunAttributes.TryGetValue(run, out var attributes) ? attributes : NoRunAttributes;

    private void RequireWritable(GovernanceHold hold)
    {
        ArgumentNullException.ThrowIfNull(hold);
        RequireActor(hold.Actor, $"hold {hold.HoldId}");
        if (hold.Scope is not (GovernanceHoldScope.Runs or GovernanceHoldScope.Capability))
        {
            throw new ArgumentException($"Hold {hold.HoldId} has a scope the store does not know: {hold.Scope?.GetType().Name ?? "null"}.", nameof(hold));
        }
        if (hold.Scope is GovernanceHoldScope.Capability { Name.Length: var length } && length > _bounds.MaxGovernanceTextLength)
        {
            throw new ArgumentException(
                $"The capability of hold {hold.HoldId} is {length} characters, more than the MaxGovernanceTextLength bound of {_bounds.MaxGovernanceTextLength}.",
                nameof(hold));
        }
        ArgumentNullException.ThrowIfNull(hold.Reason, nameof(hold));
        if (Encoding.UTF8.GetByteCount(hold.Reason) is var bytes && bytes > _bounds.MaxGovernanceDetailBytes)
        {
            throw new ArgumentException(
                $"The reason of hold {hold.HoldId} is {bytes} bytes, more than the MaxGovernanceDetailBytes bound of {_bounds.MaxGovernanceDetailBytes}.",
                nameof(hold));
        }
    }

    private void RequireActor(string actor, string what)
    {
        ArgumentException.ThrowIfNullOrEmpty(actor);
        if (actor.Length > _bounds.MaxGovernanceTextLength)
        {
            throw new ArgumentException(
                $"The actor of {what} is {actor.Length} characters, more than the MaxGovernanceTextLength bound of {_bounds.MaxGovernanceTextLength}.",
                nameof(actor));
        }
    }

    /// <inheritdoc/>
    public ValueTask<GovernanceExportClaim> ClaimGovernanceExportAsync(
        GovernanceExportClaimRequest request, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    /// <inheritdoc/>
    public ValueTask<GovernanceExportReportResult> ReportGovernanceExportAsync(
        string exporterId, string workerId, long exportedThrough, DateTimeOffset now, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<GovernanceExporterRow>> ListGovernanceExportersAsync(CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    /// <inheritdoc/>
    public ValueTask<bool> RemoveGovernanceExporterAsync(string exporterId, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    private void RequireWritable(GovernanceRecord record)
    {
        if (record.Detail is { Length: var length } && length > _bounds.MaxGovernanceDetailBytes)
        {
            throw new ArgumentException(
                $"The detail of governance record {record.RecordId} is {length} bytes, more than the MaxGovernanceDetailBytes bound of {_bounds.MaxGovernanceDetailBytes}.",
                nameof(record));
        }
        if (new[] { record.Actor, record.Subject, record.Agent, record.Deployment, record.Capability, record.Effect, record.Resource,
                record.PolicyVersion, record.Outcome, record.ReasonCode, record.ActionHash }.FirstOrDefault(t => t?.Length > _bounds.MaxGovernanceTextLength) is { } text)
        {
            throw new ArgumentException(
                $"Governance record {record.RecordId} has a text field of {text.Length} characters, more than the MaxGovernanceTextLength bound of {_bounds.MaxGovernanceTextLength}.",
                nameof(record));
        }
        if (record.RunAttributes.Count > 0 && record.RunId is null)
        {
            throw new ArgumentException($"Governance record {record.RecordId} has run attributes but names no run.", nameof(record));
        }
        if (record.RunAttributes.Any(a => a is null))
        {
            throw new ArgumentException($"Governance record {record.RecordId} has a null run attribute.", nameof(record));
        }
    }

    private int ClampPage(int limit, string name)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1, name);
        return Math.Min(limit, _bounds.MaxMonitorPageSize);
    }

    private bool Matches(GovernanceRecord record, GovernanceRecordQuery query)
        => (query.RecordId is null || record.RecordId == query.RecordId)
           && (query.RunId is null || record.RunId == query.RunId)
           && (query.ExecutionId is null || record.ExecutionId == query.ExecutionId)
           && (query.Kind is null || record.Kind == query.Kind)
           && (query.Attributes.Count == 0
               || (record.RunId is { } run && _governanceRunAttributes.TryGetValue(run, out var attributes) && attributes.IsSupersetOf(query.Attributes)));

    private GovernanceRecordRow ReadLocked(GovernanceRecordRow row)
        => row with
        {
            Record = row.Record with
            {
                Detail = row.Record.Detail?.ToArray(),
                RunAttributes = row.Record.RunId is { } run && _governanceRunAttributes.TryGetValue(run, out var attributes) ? [.. attributes] : [],
            },
        };

    private bool IsRecordedLocked(Guid recordId, IReadOnlyList<PendingGovernance> buffered)
        => _governanceSequences.ContainsKey(recordId)
           || buffered.Any(p => p switch
           {
               PendingGovernance.Decision d => d.Record.RecordId == recordId,
               PendingGovernance.Append a => a.Records.Any(r => r.RecordId == recordId),
               _ => false,
           });

    /// <summary>
    /// What a decision write does, checking the attempt, then the record id, then the epoch. The caller must hold
    /// the gate.
    /// </summary>
    private GovernanceWriteResult DecideLocked(GovernanceRecord decision, DateTimeOffset now, IReadOnlyList<PendingGovernance> buffered)
        => !_jobs.TryGetValue(decision.ExecutionId!.Value, out var job)
           || job.State != JobState.Leased || job.Attempt != decision.Attempt || !(job.LeaseExpiry > now)
            ? GovernanceWriteResult.AttemptNotLive
            : IsRecordedLocked(decision.RecordId, buffered)
                ? GovernanceWriteResult.AlreadyRecorded
                : decision.ControlEpoch != _controlEpoch
                    ? GovernanceWriteResult.EpochMoved
                    : GovernanceWriteResult.Recorded;

    private GovernanceHoldPlaceResult PlanPlaceHoldLocked(GovernanceHold hold, IReadOnlyList<PendingGovernance> buffered)
    {
        var existing = _governanceHolds.TryGetValue(hold.HoldId, out var row)
            ? row.Hold
            : buffered.OfType<PendingGovernance.PlaceHold>().FirstOrDefault(p => p.Hold.HoldId == hold.HoldId)?.Hold;
        return existing is null ? GovernanceHoldPlaceResult.Placed
            : existing == hold ? GovernanceHoldPlaceResult.AlreadyPresent
            : GovernanceHoldPlaceResult.Conflict;
    }

    private GovernanceHoldReleaseResult PlanReleaseHoldLocked(Guid holdId, IReadOnlyList<PendingGovernance> buffered)
    {
        if (buffered.OfType<PendingGovernance.ReleaseHold>().Any(r => r.HoldId == holdId))
        {
            return GovernanceHoldReleaseResult.AlreadyReleased;
        }
        return _governanceHolds.TryGetValue(holdId, out var row)
            ? row.ReleasedAt is null ? GovernanceHoldReleaseResult.Released : GovernanceHoldReleaseResult.AlreadyReleased
            : buffered.OfType<PendingGovernance.PlaceHold>().Any(p => p.Hold.HoldId == holdId)
                ? GovernanceHoldReleaseResult.Released
                : GovernanceHoldReleaseResult.NotFound;
    }

    /// <summary>Fails the commit when a buffered governance write no longer holds. The caller must hold the gate.</summary>
    private void ValidatePendingGovernanceLocked(IReadOnlyList<PendingGovernance> pending)
    {
        for (var i = 0; i < pending.Count; i++)
        {
            var preceding = pending.Take(i).ToList();
            var holds = pending[i] switch
            {
                PendingGovernance.Decision d => DecideLocked(d.Record, d.Now, preceding) is GovernanceWriteResult.Recorded or GovernanceWriteResult.AlreadyRecorded,
                PendingGovernance.PlaceHold p => PlanPlaceHoldLocked(p.Hold, preceding) != GovernanceHoldPlaceResult.Conflict,
                PendingGovernance.ReleaseHold r => PlanReleaseHoldLocked(r.HoldId, preceding) == GovernanceHoldReleaseResult.Released,
                _ => true,
            };
            if (!holds)
            {
                throw new InvalidOperationException($"Transactional governance commit failed: {pending[i]} no longer applies.");
            }
        }
    }

    private void ApplyPendingGovernanceLocked(PendingGovernance pending)
    {
        switch (pending)
        {
            case PendingGovernance.Decision d:
                AppendGovernanceRecordLocked(d.Record, d.Now);
                break;
            case PendingGovernance.Append a:
                foreach (var record in a.Records)
                {
                    AppendGovernanceRecordLocked(record, a.Now);
                }
                break;
            case PendingGovernance.PlaceHold p:
                PlaceGovernanceHoldLocked(p.Hold, p.Now);
                break;
            case PendingGovernance.ReleaseHold r:
                ReleaseGovernanceHoldLocked(r.HoldId, r.Actor, r.Now);
                break;
        }
    }

    /// <summary>Writes the record and adds its run attributes, unless its id exists. The caller must hold the gate.</summary>
    private void AppendGovernanceRecordLocked(GovernanceRecord record, DateTimeOffset now)
    {
        if (_governanceSequences.ContainsKey(record.RecordId))
        {
            return;
        }
        if (record.RunId is { } run && record.RunAttributes.Count > 0)
        {
            if (!_governanceRunAttributes.TryGetValue(run, out var attributes))
            {
                _governanceRunAttributes[run] = attributes = [];
            }
            attributes.UnionWith(record.RunAttributes);
        }
        var sequence = ++_governanceSequence;
        _governance.Add(sequence, new GovernanceRecordRow(sequence, now, record with { Detail = record.Detail?.ToArray(), RunAttributes = [] }));
        _governanceSequences.Add(record.RecordId, sequence);
    }

    private void PlaceGovernanceHoldLocked(GovernanceHold hold, DateTimeOffset now)
        => _governanceHolds.TryAdd(hold.HoldId, new GovernanceHoldRow(hold, now, null, null));

    private void ReleaseGovernanceHoldLocked(Guid holdId, string actor, DateTimeOffset now)
    {
        if (_governanceHolds.TryGetValue(holdId, out var row) && row.ReleasedAt is null)
        {
            _governanceHolds[holdId] = row with { ReleasedAt = now, ReleasedBy = actor };
        }
    }
}
