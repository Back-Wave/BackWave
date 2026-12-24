using System.Data.Common;
using BackWave.Conformance;
using BackWave.Storage;
using BackWave.Storage.InMemory;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace BackWave.Tests;

/// <summary>
/// Proves the governance audit clauses can fail. Each planted fault breaks one guarantee of an otherwise correct
/// store and must turn its clause red; the same store with no fault passes every clause, so each red comes from
/// the planted fault alone. A store without the capability skips the clauses and says so.
/// </summary>
public sealed class GovernanceAuditConformanceGateTests
{
    public enum Fault
    {
        None,
        DropsTheApprover,
        ReportsARepeatRecorded,
        IgnoresTheEpoch,
        IgnoresTheLeaseExpiry,
        CascadesWithThePurge,
        IgnoresTheHoldScope,
        EndsTheReleaseWindowATickEarly,
        SkipsTheFirstRowOfALaterPage,
        IgnoresTheAttributeFilter,
        TakesAnUnknownOutcomeAsOpen,
        KeepsTheValidPrefixOfABatch,
        IgnoresTheCallersTransaction,
        DropsTheAuditHold,
        IgnoresTheAttemptNumber,
        IgnoresTheLeasedState,
        ChecksTheEpochBeforeTheAttempt,
        DropsTheRelatedRecordsRule,
        KeepsTheHoldAfterTheLift,
        WritesTheControlChangeOutsideTheTransaction,
        TakesAZombieRetryAsAlreadyRecorded,
        DeletesAControlWithAnOpenHold,
        WidensTheRunOfARepeat,
        IgnoresTheCapabilityScope,
        TruncatesALongText,
        DropsTheControlsRun,
        DropsTheRelatedRecordChain,
        StopsTheChainAfterOneLink,
        AcceptsTheRunOfAnyScope,
        IgnoresTheRecordIdFilter,
        IgnoresTheActionIdFilter,
        IgnoresTheApprovalUse,
        IgnoresAnOpenApprovalUse,
        DropsTheApprovalId,
        ForgetsTheExecutionOfADecision,
        IgnoresTheWorkflowOfADecision,
        ForgetsTheRunOfADecision,
        TakesADeadLetterAsSettled,
        KeepsOnlyEffectDecisions,
    }

    private static readonly Dictionary<string, Func<ConformanceSuite, Task>> Clauses = new()
    {
        ["round trip"] = s => s.Clause_5_19_GovernanceAudit_ARecordReadsBackFieldForField(),
        ["repeat"] = s => s.Clause_5_19_GovernanceAudit_ARepeatedRecordId_IsAlreadyRecorded_AndStoresOneRow(),
        ["epoch"] = s => s.Clause_5_19_GovernanceAudit_ADecisionUnderAMovedEpoch_IsEpochMoved_AndStoresNothing(),
        ["attempt"] = s => s.Clause_5_19_GovernanceAudit_ADecisionOfAnAttemptThatIsNotLive_IsAttemptNotLive_AndStoresNothing(),
        ["survive"] = s => s.Clause_5_19_GovernanceAudit_RecordsSurviveThePurgeOfTheirRunsWorkflow(),
        ["holds"] = s => s.Clause_5_19_GovernanceAudit_ThePurge_SkipsRecordsUnderAHold_UntilOneWindowAfterItsRelease(),
        ["list"] = s => s.Clause_5_19_GovernanceAudit_TheListPagesInSequenceOrder_AndFiltersExactly(),
        ["open dispatches"] = s => s.Clause_5_19_GovernanceAudit_OpenDispatches_AreTheAllowsWithNoOutcome_AndAnUnknownAndAKnownOutcomeCoexist(),
        ["faulted"] = s => s.Clause_5_19_GovernanceAudit_AFaultedWrite_LeavesNothing(),
        ["transaction"] = s => s.Clause_5_19_GovernanceAudit_WritesCommitAndRollBackWithTheCallersTransaction(),
        ["control change"] = s => s.Clause_5_19_GovernanceAudit_AControlChange_IsRecordedWithItsEpoch_AndAQuarantineHoldsUntilItsLift(),
        ["concurrent"] = s => s.Clause_5_19_GovernanceAudit_ConcurrentWritesOfOneRecordId_StoreItOnce(),
        ["zombie"] = s => s.Clause_5_19_GovernanceAudit_AZombieRetryOfARecordedDecision_IsAttemptNotLive(),
        ["orphan cleanup"] = s => s.Clause_5_19_GovernanceAudit_TheOrphanCleanup_KeepsAControlWhoseHoldIsOpen(),
        ["capability hold"] = s => s.Clause_5_19_GovernanceAudit_ACapabilityHold_KeepsTheRecordsOfItsCapability(),
        ["record id"] = s => s.Clause_5_19_GovernanceAudit_ARecordIdFilter_ReadsThatRecordAlone(),
        ["action id"] = s => s.Clause_5_19_GovernanceAudit_AnActionIdFilter_ReadsEveryRecordOfThatAction(),
        ["related chain"] = s => s.Clause_5_19_GovernanceAudit_ThePurge_KeepsTheRecordsRelatedToAKeptRecord_ToAFixedPoint(),
        ["approval"] = s => s.Clause_5_19_GovernanceAudit_AnApproval_AllowsOneActionOnly(),
        ["open execution"] = s => s.Clause_5_19_GovernanceAudit_ThePurge_KeepsTheDecisionsOfAnOpenExecution_UntilItsJobAndItsWorkflowEnd(),
        ["run floor"] = s => s.Clause_5_19_GovernanceAudit_ThePurge_KeepsTheDecisionsOfARun_UntilEveryMemberSucceedsOrIsCancelled(),
    };

    public static TheoryData<Fault, string> PlantedFaults => new()
    {
        { Fault.DropsTheApprover, "round trip" },
        { Fault.ReportsARepeatRecorded, "repeat" },
        { Fault.ReportsARepeatRecorded, "concurrent" },
        { Fault.IgnoresTheEpoch, "epoch" },
        { Fault.IgnoresTheLeaseExpiry, "attempt" },
        { Fault.CascadesWithThePurge, "survive" },
        { Fault.IgnoresTheHoldScope, "holds" },
        { Fault.EndsTheReleaseWindowATickEarly, "holds" },
        { Fault.SkipsTheFirstRowOfALaterPage, "list" },
        { Fault.IgnoresTheAttributeFilter, "list" },
        { Fault.TakesAnUnknownOutcomeAsOpen, "open dispatches" },
        { Fault.KeepsTheValidPrefixOfABatch, "faulted" },
        { Fault.IgnoresTheCallersTransaction, "transaction" },
        { Fault.DropsTheAuditHold, "control change" },
        { Fault.IgnoresTheAttemptNumber, "attempt" },
        { Fault.IgnoresTheLeasedState, "attempt" },
        { Fault.ChecksTheEpochBeforeTheAttempt, "attempt" },
        { Fault.DropsTheRelatedRecordsRule, "holds" },
        { Fault.KeepsTheHoldAfterTheLift, "control change" },
        { Fault.WritesTheControlChangeOutsideTheTransaction, "control change" },
        { Fault.TakesAZombieRetryAsAlreadyRecorded, "zombie" },
        { Fault.DeletesAControlWithAnOpenHold, "orphan cleanup" },
        { Fault.WidensTheRunOfARepeat, "repeat" },
        { Fault.IgnoresTheCapabilityScope, "capability hold" },
        { Fault.TruncatesALongText, "faulted" },
        { Fault.DropsTheControlsRun, "control change" },
        { Fault.DropsTheRelatedRecordChain, "related chain" },
        { Fault.StopsTheChainAfterOneLink, "related chain" },
        { Fault.AcceptsTheRunOfAnyScope, "control change" },
        { Fault.IgnoresTheRecordIdFilter, "record id" },
        { Fault.IgnoresTheActionIdFilter, "action id" },
        { Fault.IgnoresTheApprovalUse, "approval" },
        { Fault.IgnoresAnOpenApprovalUse, "approval" },
        { Fault.DropsTheApprovalId, "round trip" },
        { Fault.DropsTheApprovalId, "approval" },
        { Fault.ForgetsTheExecutionOfADecision, "open execution" },
        { Fault.IgnoresTheWorkflowOfADecision, "open execution" },
        { Fault.ForgetsTheRunOfADecision, "run floor" },
        { Fault.TakesADeadLetterAsSettled, "run floor" },
        { Fault.KeepsOnlyEffectDecisions, "run floor" },
    };

    public static TheoryData<string> EveryClause => [.. Clauses.Keys];

    [Theory]
    [MemberData(nameof(PlantedFaults))]
    public async Task APlantedFault_TurnsItsClauseRed(Fault fault, string clause)
    {
        var suite = new PlantedSuite(fault);

        await Assert.ThrowsAnyAsync<XunitException>(() => Clauses[clause](suite));
    }

    [Theory]
    [MemberData(nameof(EveryClause))]
    public async Task TheUnfaultedStore_PassesEveryClause(string clause)
    {
        var output = new RecordingOutput();

        await Clauses[clause](new PlantedSuite(Fault.None, output));

        Assert.Empty(output.Lines);
    }

    [Theory]
    [MemberData(nameof(EveryClause))]
    public async Task AStoreWithoutTheCapability_SkipsEveryClause_AndSaysSo(string clause)
    {
        var output = new RecordingOutput();

        await Clauses[clause](new WithoutGovernanceAudit(output));

        var line = Assert.Single(output.Lines);
        Assert.StartsWith("skipped: GovernanceAudit not declared", line);
    }

    [Fact]
    public async Task DeclaringTheCapability_ForAStoreWithoutIt_FailsTheClause()
    {
        var suite = new WithoutGovernanceAudit(new RecordingOutput(), ConformanceCapabilities.GovernanceAudit);

        var failure = await Assert.ThrowsAsync<FailException>(suite.Clause_5_19_GovernanceAudit_ARecordReadsBackFieldForField);

        Assert.Contains(nameof(IGovernanceAuditStore), failure.Message);
    }

    [Fact]
    public async Task AStoreWithTheCapability_ThatDoesNotDeclareIt_FailsTheClause()
    {
        var suite = new PlantedSuite(Fault.None, new RecordingOutput(), ConformanceCapabilities.None);

        var failure = await Assert.ThrowsAsync<FailException>(suite.Clause_5_19_GovernanceAudit_ARecordReadsBackFieldForField);

        Assert.Contains("does not declare GovernanceAudit", failure.Message);
    }

    private sealed class PlantedSuite(Fault fault, ITestOutputHelper? output = null, ConformanceCapabilities? capabilities = null)
        : ConformanceSuite(output ?? new RecordingOutput())
    {
        protected override ConformanceCapabilities Capabilities => capabilities ?? ConformanceCapabilities.GovernanceAudit;

        protected override ValueTask<IJobStore> CreateStoreAsync(JobHistoryPolicy historyPolicy)
            => ValueTask.FromResult<IJobStore>(new PlantedAuditStore(new InMemoryJobStore(historyPolicy: historyPolicy), fault));

        protected override DbTransaction BeginTransaction(IJobStore store) => ((PlantedAuditStore)store).Memory.BeginTransaction();
    }

    private sealed class WithoutGovernanceAudit(ITestOutputHelper output, ConformanceCapabilities capabilities = ConformanceCapabilities.None)
        : ConformanceSuite(output)
    {
        protected override ConformanceCapabilities Capabilities => capabilities;

        protected override ValueTask<IJobStore> CreateStoreAsync(JobHistoryPolicy historyPolicy)
            => ValueTask.FromResult<IJobStore>(new DelegatingJobStore(new InMemoryJobStore(historyPolicy: historyPolicy)));
    }

    /// <summary>The In-Memory store's governance audit with one planted fault. With <see cref="Fault.None"/> every call forwards unchanged.</summary>
    private sealed class PlantedAuditStore(InMemoryJobStore memory, Fault fault)
        : DelegatingJobStore(memory), IJobStore, IGovernanceAuditStore, IAgentControlStore, IRunIndexStore
    {
        private static readonly GovernanceHoldScope Nowhere = new GovernanceHoldScope.Runs(new("$nowhere", "-"));
        private readonly Dictionary<Guid, (GovernanceHoldScope Scope, DateTimeOffset? ReleasedAt)> _rewritten = [];
        private readonly Dictionary<Guid, Guid> _aliases = [];
        private readonly HashSet<Guid> _hidden = [];
        private readonly Dictionary<Guid, Guid?> _relatedOf = [];
        private readonly Dictionary<Guid, Guid> _hiddenRelations = [];
        private readonly Dictionary<Guid, Guid> _hiddenApprovals = [];

        public InMemoryJobStore Memory => memory;

        private Guid Alias(Guid holdId) => _aliases.GetValueOrDefault(holdId, holdId);

        private static ControlRow Row(NewControl control, DateTimeOffset now, long epoch) => new()
        {
            ControlId = control.ControlId,
            ScopeKind = control.ScopeKind,
            ScopeKey = control.ScopeKey,
            ScopeValue = control.ScopeValue,
            Verb = control.Verb,
            Capability = control.Capability,
            Actor = control.Actor,
            Reason = control.Reason,
            CreatedAt = now,
            Epoch = epoch,
            AuditHold = control.AuditHold,
            RunId = control.RunId,
        };

        private string Cut(string text) => text[..Math.Min(text.Length, memory.Bounds.MaxGovernanceTextLength)];

        private GovernanceHold Truncated(GovernanceHold hold) => hold with
        {
            Actor = Cut(hold.Actor),
            Reason = hold.Reason[..Math.Min(hold.Reason.Length, memory.Bounds.MaxGovernanceDetailBytes / 2)],
            Scope = hold.Scope is GovernanceHoldScope.Capability capability ? new GovernanceHoldScope.Capability(Cut(capability.Name)) : hold.Scope,
        };

        /// <summary>
        /// The record as the store sees it under a related-record fault: its relation to another record is hidden,
        /// always, or only when that record is itself related to a record.
        /// </summary>
        private GovernanceRecord Unrelated(GovernanceRecord record)
        {
            var hide = record.RelatedId is { } related && _relatedOf.TryGetValue(related, out var next)
                && (fault == Fault.DropsTheRelatedRecordChain || (fault == Fault.StopsTheChainAfterOneLink && next is { } n && _relatedOf.ContainsKey(n)));
            _relatedOf.TryAdd(record.RecordId, record.RelatedId);
            if (!hide)
            {
                return record;
            }
            _hiddenRelations[record.RecordId] = record.RelatedId!.Value;
            return record with { RelatedId = null };
        }

        private GovernanceRecord Truncated(GovernanceRecord record)
            => record with { Actor = CutOrNull(record.Actor), Effect = CutOrNull(record.Effect), Resource = CutOrNull(record.Resource) };

        private string? CutOrNull(string? text) => text is null ? null : Cut(text);

        public async ValueTask<GovernanceWriteResult> RecordDecisionAsync(
            GovernanceRecord decision, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        {
            var job = decision.ExecutionId is { } executionId ? await memory.GetJobAsync(executionId, cancellationToken) : null;
            var epoch = await memory.ReadControlEpochAsync(cancellationToken);
            var recorded = (await memory.ListGovernanceRecordsAsync(new GovernanceRecordQuery { ExecutionId = decision.ExecutionId, Limit = 200 }, cancellationToken))
                .Any(r => r.Record.RecordId == decision.RecordId);
            return fault switch
            {
                Fault.IgnoresTheEpoch => await memory.RecordDecisionAsync(decision with { ControlEpoch = epoch }, now, transaction, cancellationToken),
                Fault.IgnoresTheLeaseExpiry => await memory.RecordDecisionAsync(decision, now - TimeSpan.FromDays(1), transaction, cancellationToken),
                Fault.IgnoresTheCallersTransaction => await memory.RecordDecisionAsync(decision, now, null, cancellationToken),
                Fault.IgnoresTheAttemptNumber when job is { State: JobState.Leased } =>
                    await memory.RecordDecisionAsync(decision with { Attempt = job.Attempt }, now, transaction, cancellationToken),
                Fault.IgnoresTheLeasedState when job is { State: not JobState.Leased } && job.Attempt == decision.Attempt && decision.ControlEpoch == epoch =>
                    (await memory.AppendGovernanceRecordsAsync([decision], now, transaction, cancellationToken))[0],
                Fault.ChecksTheEpochBeforeTheAttempt when decision.ControlEpoch != epoch => GovernanceWriteResult.EpochMoved,
                Fault.TakesAZombieRetryAsAlreadyRecorded when recorded => GovernanceWriteResult.AlreadyRecorded,
                Fault.TruncatesALongText => await memory.RecordDecisionAsync(Truncated(decision), now, transaction, cancellationToken),
                Fault.IgnoresTheApprovalUse or Fault.IgnoresAnOpenApprovalUse when decision.ApprovalId is { } approval
                    && (fault == Fault.IgnoresTheApprovalUse || transaction is not null) =>
                    await RecordWithHiddenApprovalAsync(decision, approval, now, transaction, cancellationToken),
                _ => await memory.RecordDecisionAsync(decision, now, transaction, cancellationToken),
            };
        }

        /// <summary>Records <paramref name="decision"/> without its approval, which reads back as if it were stored.</summary>
        private async ValueTask<GovernanceWriteResult> RecordWithHiddenApprovalAsync(
            GovernanceRecord decision, Guid approval, DateTimeOffset now, DbTransaction? transaction, CancellationToken cancellationToken)
        {
            var result = await memory.RecordDecisionAsync(decision with { ApprovalId = null }, now, transaction, cancellationToken);
            if (result == GovernanceWriteResult.Recorded)
            {
                _hiddenApprovals[decision.RecordId] = approval;
            }
            return result;
        }

        public async ValueTask<IReadOnlyList<GovernanceWriteResult>> AppendGovernanceRecordsAsync(
            IReadOnlyList<GovernanceRecord> records, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        {
            switch (fault)
            {
                case Fault.ReportsARepeatRecorded:
                    await memory.AppendGovernanceRecordsAsync(records, now, transaction, cancellationToken);
                    return [.. records.Select(_ => GovernanceWriteResult.Recorded)];
                case Fault.KeepsTheValidPrefixOfABatch:
                    var results = new List<GovernanceWriteResult>();
                    foreach (var record in records)
                    {
                        results.AddRange(await memory.AppendGovernanceRecordsAsync([record], now, transaction, cancellationToken));
                    }
                    return results;
                case Fault.IgnoresTheCallersTransaction:
                    return await memory.AppendGovernanceRecordsAsync(records, now, null, cancellationToken);
                case Fault.TruncatesALongText:
                    return await memory.AppendGovernanceRecordsAsync([.. records.Select(Truncated)], now, transaction, cancellationToken);
                case Fault.DropsTheRelatedRecordChain or Fault.StopsTheChainAfterOneLink:
                    return await memory.AppendGovernanceRecordsAsync([.. records.Select(Unrelated)], now, transaction, cancellationToken);
                case Fault.WidensTheRunOfARepeat:
                    var written = await memory.AppendGovernanceRecordsAsync(records, now, transaction, cancellationToken);
                    var widening = records
                        .Where((record, i) => written[i] == GovernanceWriteResult.AlreadyRecorded && record.RunAttributes.Count > 0)
                        .Select(record => record with { RecordId = Guid.NewGuid() })
                        .ToList();
                    if (widening.Count > 0)
                    {
                        await memory.AppendGovernanceRecordsAsync(widening, now, transaction, cancellationToken);
                    }
                    return written;
                case Fault.ForgetsTheExecutionOfADecision or Fault.IgnoresTheWorkflowOfADecision:
                    var forgotten = new List<GovernanceRecord>();
                    foreach (var record in records)
                    {
                        var forget = record.Kind == GovernanceRecordKind.EffectDecision
                            && (fault == Fault.ForgetsTheExecutionOfADecision
                                || (record.ExecutionId is { } execution && (await memory.GetJobAsync(execution, cancellationToken))?.WorkflowId is not null));
                        forgotten.Add(forget ? record with { ExecutionId = null } : record);
                    }
                    return await memory.AppendGovernanceRecordsAsync(forgotten, now, transaction, cancellationToken);
                case Fault.ForgetsTheRunOfADecision:
                    return await memory.AppendGovernanceRecordsAsync(
                        [.. records.Select(r => r.Kind is GovernanceRecordKind.EffectDecision or GovernanceRecordKind.SignalDecision ? r with { RunId = null } : r)],
                        now, transaction, cancellationToken);
                case Fault.KeepsOnlyEffectDecisions:
                    return await memory.AppendGovernanceRecordsAsync(
                        [.. records.Select(r => r.Kind == GovernanceRecordKind.SignalDecision ? r with { RunId = null, ExecutionId = null } : r)],
                        now, transaction, cancellationToken);
                default:
                    return await memory.AppendGovernanceRecordsAsync(records, now, transaction, cancellationToken);
            }
        }

        public async ValueTask<IReadOnlyList<GovernanceRecordRow>> ListGovernanceRecordsAsync(
            GovernanceRecordQuery query, CancellationToken cancellationToken = default)
        {
            var page = await memory.ListGovernanceRecordsAsync(
                fault switch
                {
                    Fault.IgnoresTheAttributeFilter => query with { Attributes = [] },
                    Fault.IgnoresTheRecordIdFilter => query with { RecordId = null },
                    Fault.IgnoresTheActionIdFilter => query with { ActionId = null },
                    _ => query,
                },
                cancellationToken);
            page = [.. page.Select(r => _hiddenRelations.TryGetValue(r.Record.RecordId, out var related) ? r with { Record = r.Record with { RelatedId = related } } : r)];
            page = [.. page.Select(r => _hiddenApprovals.TryGetValue(r.Record.RecordId, out var approval) ? r with { Record = r.Record with { ApprovalId = approval } } : r)];
            return fault switch
            {
                Fault.DropsTheApprover => [.. page.Select(r => r with { Record = r.Record with { Approver = null } })],
                Fault.DropsTheApprovalId => [.. page.Select(r => r with { Record = r.Record with { ApprovalId = null } })],
                Fault.SkipsTheFirstRowOfALaterPage when query.After > 0 => [.. page.Skip(1)],
                _ => page,
            };
        }

        public async ValueTask<IReadOnlyList<GovernanceRecordRow>> ListOpenDispatchesAsync(
            Guid? executionId, long after, int limit, CancellationToken cancellationToken = default)
        {
            var open = await memory.ListOpenDispatchesAsync(executionId, after, limit, cancellationToken);
            if (fault != Fault.TakesAnUnknownOutcomeAsOpen || executionId is null)
            {
                return open;
            }
            var all = await memory.ListGovernanceRecordsAsync(new GovernanceRecordQuery { ExecutionId = executionId, Limit = 200 }, cancellationToken);
            var known = all.Where(r => r.Record.Kind == GovernanceRecordKind.Outcome).Select(r => r.Record.RelatedId).ToHashSet();
            return
            [
                .. all.Where(r => r.Record is { Kind: GovernanceRecordKind.EffectDecision, Decision: GovernanceDecision.Allow }
                    && r.Sequence > after && !known.Contains(r.Record.RecordId)),
            ];
        }

        public ValueTask<GovernanceHoldPlaceResult> PlaceGovernanceHoldAsync(
            GovernanceHold hold, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        {
            if (fault == Fault.IgnoresTheHoldScope || (fault == Fault.IgnoresTheCapabilityScope && hold.Scope is GovernanceHoldScope.Capability))
            {
                _rewritten[hold.HoldId] = (hold.Scope, null);
                return memory.PlaceGovernanceHoldAsync(hold with { Scope = Nowhere }, now, transaction, cancellationToken);
            }
            if (fault == Fault.TruncatesALongText)
            {
                return memory.PlaceGovernanceHoldAsync(Truncated(hold), now, transaction, cancellationToken);
            }
            if (fault == Fault.DropsTheRelatedRecordsRule && !_aliases.ContainsKey(hold.HoldId))
            {
                _aliases[hold.HoldId] = Guid.NewGuid();
            }
            return memory.PlaceGovernanceHoldAsync(
                hold with { HoldId = Alias(hold.HoldId) }, now, fault == Fault.IgnoresTheCallersTransaction ? null : transaction, cancellationToken);
        }

        public async ValueTask<GovernanceHoldReleaseResult> ReleaseGovernanceHoldAsync(
            Guid holdId, string actor, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        {
            if (fault == Fault.TruncatesALongText)
            {
                return await memory.ReleaseGovernanceHoldAsync(holdId, Cut(actor), now, transaction, cancellationToken);
            }
            if (fault != Fault.EndsTheReleaseWindowATickEarly)
            {
                return await memory.ReleaseGovernanceHoldAsync(Alias(holdId), actor, now, transaction, cancellationToken);
            }
            var released = await memory.ReleaseGovernanceHoldAsync(holdId, actor, now - TimeSpan.FromTicks(1), transaction, cancellationToken);
            if (released == GovernanceHoldReleaseResult.Released)
            {
                _rewritten[holdId] = ((await memory.GetGovernanceHoldAsync(holdId, cancellationToken))!.Hold.Scope, now);
            }
            return released;
        }

        public async ValueTask<GovernanceHoldRow?> GetGovernanceHoldAsync(Guid holdId, CancellationToken cancellationToken = default)
        {
            var row = await memory.GetGovernanceHoldAsync(Alias(holdId), cancellationToken);
            if (row is not null && _aliases.ContainsKey(holdId))
            {
                row = row with { Hold = row.Hold with { HoldId = holdId } };
            }
            return row is not null && _rewritten.TryGetValue(holdId, out var real)
                ? row with { Hold = row.Hold with { Scope = real.Scope }, ReleasedAt = real.ReleasedAt ?? row.ReleasedAt }
                : row;
        }

        ValueTask<OutcomeResult> IJobStore.ReportOutcomeAsync(
            Guid jobId, string workerId, int attempt, JobOutcome outcome, DateTimeOffset now,
            string? failureDetail, JobTags? addedTags, ReadOnlyMemory<byte>? output, CancellationToken cancellationToken)
            => memory.ReportOutcomeAsync(
                jobId, workerId, attempt,
                fault == Fault.TakesADeadLetterAsSettled && outcome is JobOutcome.Failure { NextDueTime: null } failure ? new JobOutcome.Cancelled(failure.Error) : outcome,
                now, failureDetail, addedTags, output, cancellationToken);

        public ValueTask<int> PurgeGovernanceRecordsAsync(DateTimeOffset cutoff, int maxRecords, CancellationToken cancellationToken = default)
            => memory.PurgeGovernanceRecordsAsync(cutoff, maxRecords, cancellationToken);

        public ValueTask<GovernanceExportClaim> ClaimGovernanceExportAsync(GovernanceExportClaimRequest request, CancellationToken cancellationToken = default)
            => memory.ClaimGovernanceExportAsync(request, cancellationToken);

        public ValueTask<GovernanceExportReportResult> ReportGovernanceExportAsync(
            string exporterId, string workerId, long exportedThrough, DateTimeOffset now, CancellationToken cancellationToken = default)
            => memory.ReportGovernanceExportAsync(exporterId, workerId, exportedThrough, now, cancellationToken);

        public ValueTask<IReadOnlyList<GovernanceExporterRow>> ListGovernanceExportersAsync(CancellationToken cancellationToken = default)
            => memory.ListGovernanceExportersAsync(cancellationToken);

        public ValueTask<bool> RemoveGovernanceExporterAsync(string exporterId, CancellationToken cancellationToken = default)
            => memory.RemoveGovernanceExporterAsync(exporterId, cancellationToken);

        async ValueTask<int> IJobStore.PurgeTerminalAsync(
            TerminalStateClass stateClass, DateTimeOffset terminalBefore, int maxJobs, CancellationToken cancellationToken)
        {
            var purged = await memory.PurgeTerminalAsync(stateClass, terminalBefore, maxJobs, cancellationToken);
            if (fault == Fault.CascadesWithThePurge)
            {
                while (await memory.PurgeGovernanceRecordsAsync(DateTimeOffset.MaxValue, 500, cancellationToken) > 0)
                {
                }
            }
            return purged;
        }

        public async ValueTask<ControlApplyResult> ApplyControlAsync(
            NewControl control, NewJob? job, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        {
            switch (fault)
            {
                case Fault.DropsTheAuditHold:
                    return await memory.ApplyControlAsync(control with { AuditHold = null }, job, now, transaction, cancellationToken);
                case Fault.DropsTheControlsRun:
                    return await memory.ApplyControlAsync(control with { RunId = null }, job, now, transaction, cancellationToken);
                case Fault.AcceptsTheRunOfAnyScope when control is not { ScopeKind: ControlScopeKind.Level, ScopeKey: "execution" }:
                    return await memory.ApplyControlAsync(control with { RunId = null }, job, now, transaction, cancellationToken);
                case Fault.TruncatesALongText:
                    return await memory.ApplyControlAsync(
                        control with { Actor = control.Actor[..Math.Min(control.Actor.Length, memory.Bounds.MaxGovernanceTextLength)] },
                        job, now, transaction, cancellationToken);
                case Fault.KeepsTheHoldAfterTheLift when control.AuditHold is { } scope:
                    var unheld = await memory.ApplyControlAsync(control with { AuditHold = null }, job, now, transaction, cancellationToken);
                    if (unheld == ControlApplyResult.Applied)
                    {
                        await memory.PlaceGovernanceHoldAsync(
                            new GovernanceHold { HoldId = control.ControlId, Scope = scope, Actor = control.Actor, Reason = control.Reason },
                            now, transaction, cancellationToken);
                    }
                    return unheld;
                case Fault.WritesTheControlChangeOutsideTheTransaction when transaction is not null:
                    var epoch = await memory.ReadControlEpochAsync(cancellationToken) + 1;
                    var applied = await memory.ApplyControlAsync(control, job, now, transaction, cancellationToken);
                    if (applied == ControlApplyResult.Applied)
                    {
                        await memory.AppendGovernanceRecordsAsync([ControlChangeRecords.Of(Row(control, now, epoch), epoch)], now, null, cancellationToken);
                    }
                    return applied;
                default:
                    return await memory.ApplyControlAsync(control, job, now, transaction, cancellationToken);
            }
        }

        public ValueTask<ControlLiftResult> LiftControlAsync(
            Guid controlId, string actor, NewJob? job, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => _hidden.Contains(controlId)
                ? ValueTask.FromResult(ControlLiftResult.NotFound)
                : memory.LiftControlAsync(controlId, actor, job, now, transaction, cancellationToken);

        public async ValueTask<ControlSet> ReadControlsAsync(CancellationToken cancellationToken = default)
        {
            var read = await memory.ReadControlsAsync(cancellationToken);
            return read with { Active = [.. read.Active.Where(c => !_hidden.Contains(c.ControlId))] };
        }

        public ValueTask<long> ReadControlEpochAsync(CancellationToken cancellationToken = default) => memory.ReadControlEpochAsync(cancellationToken);

        public async ValueTask<ControlRow?> GetControlAsync(Guid controlId, CancellationToken cancellationToken = default)
            => _hidden.Contains(controlId) ? null : await memory.GetControlAsync(controlId, cancellationToken);

        public ValueTask<ControlWakeResult> WakeWhileActiveAsync(
            Guid controlId, Guid jobId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
            => memory.WakeWhileActiveAsync(controlId, jobId, actor, now, cancellationToken);

        public ValueTask<ControlCancelResult> MarkWorkflowCancelledWhileActiveAsync(
            Guid controlId, Guid workflowId, DateTimeOffset now, CancellationToken cancellationToken = default)
            => memory.MarkWorkflowCancelledWhileActiveAsync(controlId, workflowId, now, cancellationToken);

        public ValueTask<ControlCancelResult> CancelJobWhileActiveAsync(
            Guid controlId, Guid jobId, string actor, DateTimeOffset now, CancellationToken cancellationToken = default)
            => memory.CancelJobWhileActiveAsync(controlId, jobId, actor, now, cancellationToken);

        public async ValueTask<int> DeleteOrphanedControlsAsync(CancellationToken cancellationToken = default)
        {
            var deleted = await memory.DeleteOrphanedControlsAsync(cancellationToken);
            if (fault != Fault.DeletesAControlWithAnOpenHold)
            {
                return deleted;
            }
            foreach (var control in (await ReadControlsAsync(cancellationToken)).Active)
            {
                var gone = control.ScopeKind == ControlScopeKind.Level && Guid.TryParse(control.ScopeValue, out var id) && control.ScopeKey switch
                {
                    "run" => (await memory.FindRunsAsync(RunAttribute.RunKey, control.ScopeValue, null, 1, cancellationToken)).Count == 0,
                    "execution" => await memory.GetJobAsync(id, cancellationToken) is null,
                    _ => false,
                };
                if (gone && _hidden.Add(control.ControlId))
                {
                    deleted++;
                }
            }
            return deleted;
        }

        public ValueTask<WorkflowEnqueueResult> StartRunAsync(
            WorkflowDefinition workflow, DateTimeOffset now, ReadOnlyMemory<byte> stateAddress, ReadOnlyMemory<byte> state,
            IReadOnlyCollection<RunAttribute> attributes, IReadOnlyCollection<NewBudget>? budgets = null, RunSummaryValues? summary = null, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => memory.StartRunAsync(workflow, now, stateAddress, state, attributes, budgets, summary, transaction, cancellationToken);

        public ValueTask<IReadOnlyList<Guid>> FindRunsAsync(string key, string value, Guid? after, int limit, CancellationToken cancellationToken = default)
            => memory.FindRunsAsync(key, value, after, limit, cancellationToken);

        public ValueTask<IReadOnlyList<RunAttribute>> GetRunAttributesAsync(Guid workflowId, CancellationToken cancellationToken = default)
            => memory.GetRunAttributesAsync(workflowId, cancellationToken);
    }

    private sealed class RecordingOutput : ITestOutputHelper
    {
        public List<string> Lines { get; } = [];

        public void WriteLine(string message) => Lines.Add(message);

        public void WriteLine(string format, params object[] args) => Lines.Add(string.Format(format, args));
    }
}
