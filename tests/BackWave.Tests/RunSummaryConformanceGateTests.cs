using System.Data.Common;
using System.Data.SqlTypes;
using BackWave.Conformance;
using BackWave.Storage;
using BackWave.Storage.InMemory;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace BackWave.Tests;

public sealed class RunSummaryConformanceGateTests
{
    public enum Fault
    {
        None,
        StartsWithoutTheRow,
        WritesARowForARejectedStart,
        ValidatesTheSummaryAfterTheStart,
        TearsAFaultedStart,
        IgnoresTheCallersTransaction,
        MarksARepeatedIdTwice,
        IgnoresTheMarkCap,
        RejectsAMarkOfExactlyTheCap,
        SkipsAMarkOfExactlyTheCap,
        CleansTheRowOnEveryWrite,
        WriteKeepsAValue,
        WriteLeavesTheRefreshTimeOfARowItLeavesDirty,
        AcceptsAStaleWrite,
        AcceptsAWriteAboveTheDirtyVersion,
        WriteCreatesAMissingRow,
        SetAsideKeepsTheRowOfARunNoWorkflowIndexes,
        SetAsideChecksOnlyTheRunsOwnWorkflow,
        SetAsideLeavesTheRefreshTime,
        SetAsideCleansTheRow,
        IgnoresStaleRows,
        PutsStaleRowsFirst,
        IgnoresTheAgentsFilter,
        IgnoresRefreshedBefore,
        ListsADirtyRowRefreshedAtRefreshedBefore,
        CutsStaleRowsAtRefreshedBefore,
        ClaimLeavesTheRefreshTime,
        ClaimSetsTheRefreshTimeOfRowsPastTheLimit,
        ClaimCleansTheRow,
        ClaimMarksTheRow,
        ClaimReadsThenWrites,
        RepeatsTheCursorRow,
        DropsTiesOfTheCursorTime,
        MatchesTheAgentCaseInsensitively,
        MatchesAnyOfTheAttributes,
        CountIgnoresTheFilter,
        MatchesTheAttributesOfTheFirstSegment,
        CountIgnoresItsLimit,
        AcceptsAPageSizeOfZero,
        IgnoresThePageCap,
        KeepsTheRowAfterThePurge,
        KeepsTheRowWhenOneSweepDeletesEverySegment,
        StartKeepsALeftoverRow,
        WriteStalesEveryRowFromItsRefresh,
        WriteKeepsTheLastDueTimeWhenGivenNone,
        MarkSkipsARowWrittenWithNoDueTime,
        StalesFromADueTimeBeforeTheWrite,
        ARefusedWriteSetsTheStaleInstant,
        OrdersStaleRowsByRefreshTime,
        ClaimLeavesTheStaleInstant,
        MembersDropHasParent,
        MembersKeepTheTags,
        MembersKeepTheOutputOnTheJob,
        MembersCarryTheOutputOfAFailedMember,
        MembersLeaveOutALaterWorkflow,
        MembersComeOutOfSequence,
        MembersMatchTheRunIdInAnyCase,
        MembersIgnoreTheRunIds,
        MembersNameTheFirstRunAsked,
        MembersReadARepeatedIdTwice,
        IgnoresTheMemberReadCap,
        RejectsAMemberReadOfExactlyTheCap,
        AMemberReadOfNullReadsNothing,
        StaleMarkMarksDirty,
        StaleMarkChangesNothing,
        StaleMarkTakesOnlyItsFirstId,
        IgnoresTheStaleMarkCap,
        RejectsAStaleMarkOfExactlyTheCap,
    }

    private static readonly Dictionary<string, Func<ConformanceSuite, Task>> Clauses = new()
    {
        ["start values"] = s => s.Clause_5_22_RunSummary_ARunStart_WritesTheRowDirtyWithTheStartValues(),
        ["rejected start"] = s => s.Clause_5_22_RunSummary_ARejectedRunStart_WritesNoRow(),
        ["wrong summary"] = s => s.Clause_5_22_RunSummary_AStartWhoseSummaryNamesAnotherRunOrIsNotValid_ThrowsAndWritesNothing(),
        ["faulted start"] = s => s.Clause_5_22_RunSummary_ARunStartInterruptedBeforeCommit_WritesNoRow(),
        ["caller transaction"] = s => s.Clause_5_22_RunSummary_ARunStartCommitsAndRollsBackWithTheCallersTransaction(),
        ["mark"] = s => s.Clause_5_22_RunSummary_AMark_MakesARowDirtyOncePerCall(),
        ["write"] = s => s.Clause_5_22_RunSummary_AWriteAtTheReadVersion_CleansTheRow_AndAMarkAfterTheReadKeepsItDirty(),
        ["stale write"] = s => s.Clause_5_22_RunSummary_AStaleWrite_IsRefused_AndAWriteNeverCreatesARow(),
        ["set aside"] = s => s.Clause_5_22_RunSummary_ASetAside_DeletesTheRowOfARunNoWorkflowIndexes_AndMovesAnyOtherRowBack(),
        ["claim order"] = s => s.Clause_5_22_RunSummary_AClaim_TakesDirtyRowsBeforeStaleOnes_OldestRefreshFirst(),
        ["refreshed before"] = s => s.Clause_5_22_RunSummary_AClaim_LeavesOutADirtyRowRefreshedAtOrAfterTheRefreshedBeforeInstant(),
        ["claim refresh time"] = s => s.Clause_5_22_RunSummary_AClaim_SetsTheRefreshTimeOfEachRowItReturns(),
        ["claim values"] = s => s.Clause_5_22_RunSummary_AClaim_LeavesTheValuesAndVersionsOfItsRows(),
        ["second claim"] = s => s.Clause_5_22_RunSummary_ASecondClaim_SkipsTheRowsOfTheFirst_UntilItsRefreshTimePasses(),
        ["concurrent claims"] = s => s.Clause_5_22_RunSummary_ConcurrentClaims_ReturnDisjointRows_AndTogetherEveryRowThatNeedsARefresh(),
        ["pages"] = s => s.Clause_5_22_RunSummary_TheListPagesAThousandRunsNewestFirst_WithNoDuplicateAndNoGap(),
        ["filters"] = s => s.Clause_5_22_RunSummary_EveryFilter_MatchesExactly(),
        ["current segment"] = s => s.Clause_5_22_RunSummary_AnAttributeFilter_MatchesTheRowsCurrentSegment(),
        ["count limit"] = s => s.Clause_5_22_RunSummary_TheCount_StopsAtItsLimit(),
        ["page size"] = s => s.Clause_5_22_RunSummary_ALimitBelowOne_IsRejected_AndOneAboveTheCap_IsClamped(),
        ["purge"] = s => s.Clause_5_22_RunSummary_TheRowIsDeletedWithTheRunsLastSegment(),
        ["leftover row"] = s => s.Clause_5_22_RunSummary_AStartOverALeftoverRow_ReplacesIt(),
        ["no due time"] = s => s.Clause_5_22_RunSummary_ARowWrittenWithNoDueTime_IsNeverStale_AndAMarkStillMakesItDirty(),
        ["due time"] = s => s.Clause_5_22_RunSummary_ARowGoesStale_FromTheLaterOfItsDueTimeAndItsWrite(),
        ["stale order"] = s => s.Clause_5_22_RunSummary_AClaim_TakesStaleRowsEarliestStaleInstantFirst(),
        ["stale window"] = s => s.Clause_5_22_RunSummary_AClaimOfAStaleRow_RestartsItsStaleWindow(),
        ["members"] = s => s.Clause_5_22_RunSummary_AMemberRead_ReturnsEveryMemberOfEveryWorkflowThatHoldsTheRunsRow(),
        ["member read cap"] = s => s.Clause_5_22_RunSummary_AMemberRead_TakesUpToTheCap_AndRejectsMoreOrNull(),
        ["stale mark"] = s => s.Clause_5_22_RunSummary_AStaleMark_PutsACleanLiveRowFirstAmongTheStaleRows_AndLeavesEveryOtherRow(),
    };

    public static TheoryData<Fault, string> PlantedFaults => new()
    {
        { Fault.StartsWithoutTheRow, "start values" },
        { Fault.WritesARowForARejectedStart, "rejected start" },
        { Fault.ValidatesTheSummaryAfterTheStart, "wrong summary" },
        { Fault.TearsAFaultedStart, "faulted start" },
        { Fault.IgnoresTheCallersTransaction, "caller transaction" },
        { Fault.MarksARepeatedIdTwice, "mark" },
        { Fault.IgnoresTheMarkCap, "mark" },
        { Fault.RejectsAMarkOfExactlyTheCap, "mark" },
        { Fault.SkipsAMarkOfExactlyTheCap, "mark" },
        { Fault.CleansTheRowOnEveryWrite, "write" },
        { Fault.WriteLeavesTheRefreshTimeOfARowItLeavesDirty, "write" },
        { Fault.AcceptsAStaleWrite, "stale write" },
        { Fault.AcceptsAWriteAboveTheDirtyVersion, "stale write" },
        { Fault.WriteCreatesAMissingRow, "stale write" },
        { Fault.SetAsideKeepsTheRowOfARunNoWorkflowIndexes, "set aside" },
        { Fault.SetAsideChecksOnlyTheRunsOwnWorkflow, "set aside" },
        { Fault.SetAsideLeavesTheRefreshTime, "set aside" },
        { Fault.SetAsideCleansTheRow, "set aside" },
        { Fault.IgnoresStaleRows, "claim order" },
        { Fault.PutsStaleRowsFirst, "claim order" },
        { Fault.IgnoresTheAgentsFilter, "claim order" },
        { Fault.IgnoresRefreshedBefore, "refreshed before" },
        { Fault.ListsADirtyRowRefreshedAtRefreshedBefore, "refreshed before" },
        { Fault.CutsStaleRowsAtRefreshedBefore, "refreshed before" },
        { Fault.ClaimLeavesTheRefreshTime, "claim refresh time" },
        { Fault.ClaimSetsTheRefreshTimeOfRowsPastTheLimit, "claim refresh time" },
        { Fault.ClaimCleansTheRow, "claim values" },
        { Fault.ClaimMarksTheRow, "claim values" },
        { Fault.ClaimLeavesTheRefreshTime, "second claim" },
        { Fault.ClaimLeavesTheRefreshTime, "concurrent claims" },
        { Fault.ClaimReadsThenWrites, "concurrent claims" },
        { Fault.RepeatsTheCursorRow, "pages" },
        { Fault.DropsTiesOfTheCursorTime, "pages" },
        { Fault.MatchesTheAgentCaseInsensitively, "filters" },
        { Fault.MatchesAnyOfTheAttributes, "filters" },
        { Fault.CountIgnoresTheFilter, "filters" },
        { Fault.MatchesTheAttributesOfTheFirstSegment, "current segment" },
        { Fault.CountIgnoresItsLimit, "count limit" },
        { Fault.AcceptsAPageSizeOfZero, "page size" },
        { Fault.IgnoresThePageCap, "page size" },
        { Fault.KeepsTheRowAfterThePurge, "purge" },
        { Fault.KeepsTheRowWhenOneSweepDeletesEverySegment, "purge" },
        { Fault.StartKeepsALeftoverRow, "leftover row" },
        { Fault.WriteStalesEveryRowFromItsRefresh, "no due time" },
        { Fault.WriteStalesEveryRowFromItsRefresh, "due time" },
        { Fault.WriteStalesEveryRowFromItsRefresh, "stale order" },
        { Fault.WriteKeepsTheLastDueTimeWhenGivenNone, "no due time" },
        { Fault.MarkSkipsARowWrittenWithNoDueTime, "no due time" },
        { Fault.StalesFromADueTimeBeforeTheWrite, "due time" },
        { Fault.ARefusedWriteSetsTheStaleInstant, "due time" },
        { Fault.OrdersStaleRowsByRefreshTime, "stale order" },
        { Fault.ClaimLeavesTheStaleInstant, "stale window" },
        { Fault.ClaimLeavesTheStaleInstant, "second claim" },
        { Fault.ClaimLeavesTheStaleInstant, "concurrent claims" },
        { Fault.MembersDropHasParent, "members" },
        { Fault.MembersKeepTheTags, "members" },
        { Fault.MembersKeepTheOutputOnTheJob, "members" },
        { Fault.MembersCarryTheOutputOfAFailedMember, "members" },
        { Fault.MembersLeaveOutALaterWorkflow, "members" },
        { Fault.MembersComeOutOfSequence, "members" },
        { Fault.MembersMatchTheRunIdInAnyCase, "members" },
        { Fault.MembersIgnoreTheRunIds, "members" },
        { Fault.MembersNameTheFirstRunAsked, "members" },
        { Fault.MembersReadARepeatedIdTwice, "members" },
        { Fault.IgnoresTheMemberReadCap, "member read cap" },
        { Fault.RejectsAMemberReadOfExactlyTheCap, "member read cap" },
        { Fault.AMemberReadOfNullReadsNothing, "member read cap" },
        { Fault.StaleMarkMarksDirty, "stale mark" },
        { Fault.StaleMarkChangesNothing, "stale mark" },
        { Fault.StaleMarkTakesOnlyItsFirstId, "stale mark" },
        { Fault.IgnoresTheStaleMarkCap, "stale mark" },
        { Fault.RejectsAStaleMarkOfExactlyTheCap, "stale mark" },
    };

    public static TheoryData<string> EveryClause => [.. Clauses.Keys];

    public static TheoryData<string> EveryValueAWriteStores
        => [.. typeof(RunSummaryValues).GetProperties().Select(value => value.Name).Where(name => name != nameof(RunSummaryValues.RunId))];

    [Theory]
    [MemberData(nameof(PlantedFaults))]
    public async Task APlantedFault_TurnsItsClauseRed(Fault fault, string clause)
    {
        var suite = new PlantedSuite(fault);

        await Assert.ThrowsAnyAsync<XunitException>(() => Clauses[clause](suite));
    }

    [Theory]
    [MemberData(nameof(EveryValueAWriteStores))]
    public async Task AWriteThatKeepsTheOldValueOfOneValue_TurnsTheWriteClauseRed(string value)
    {
        var suite = new PlantedSuite(Fault.WriteKeepsAValue, keptValue: value);

        await Assert.ThrowsAnyAsync<XunitException>(() => Clauses["write"](suite));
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
    public async Task AStoreThatOrdersRunIdsInSqlServerUniqueidentifierOrder_PassesEveryClause(string clause)
    {
        var output = new RecordingOutput();

        for (var run = 0; run < (clause == "pages" ? 1 : 16); run++)
        {
            await Clauses[clause](new PlantedSuite(Fault.None, output, sqlServerOrder: true));
        }

        Assert.Empty(output.Lines);
    }

    [Theory]
    [MemberData(nameof(EveryClause))]
    public async Task AStoreWithoutTheCapability_SkipsEveryClause_AndSaysSo(string clause)
    {
        var output = new RecordingOutput();

        await Clauses[clause](new WithoutRunSummary(output));

        var line = Assert.Single(output.Lines);
        Assert.StartsWith("skipped: RunSummary not declared", line);
    }

    [Fact]
    public async Task DeclaringTheCapability_ForAStoreWithoutIt_FailsTheClause()
    {
        var suite = new WithoutRunSummary(new RecordingOutput(), ConformanceCapabilities.RunSummary);

        var failure = await Assert.ThrowsAsync<FailException>(suite.Clause_5_22_RunSummary_TheCount_StopsAtItsLimit);

        Assert.Contains(nameof(IAgentRunSummaryStore), failure.Message);
    }

    [Fact]
    public async Task AStoreWithTheCapability_ThatDoesNotDeclareIt_FailsTheClause()
    {
        var suite = new PlantedSuite(Fault.None, new RecordingOutput(), ConformanceCapabilities.None);

        var failure = await Assert.ThrowsAsync<FailException>(suite.Clause_5_22_RunSummary_TheCount_StopsAtItsLimit);

        Assert.Contains("does not declare RunSummary", failure.Message);
    }

    private sealed class PlantedSuite(
        Fault fault, ITestOutputHelper? output = null, ConformanceCapabilities? capabilities = null, bool sqlServerOrder = false, string? keptValue = null)
        : ConformanceSuite(output ?? new RecordingOutput())
    {
        protected override ConformanceCapabilities Capabilities
            => capabilities ?? ConformanceCapabilities.RunSummary | ConformanceCapabilities.FaultInjection;

        private PlantedSummaryStore? _store;

        protected override ValueTask<IJobStore> CreateStoreAsync(JobHistoryPolicy historyPolicy)
        {
            _store = new PlantedSummaryStore(new InMemoryJobStore(historyPolicy: historyPolicy), fault, sqlServerOrder: sqlServerOrder, keptValue: keptValue);
            return ValueTask.FromResult<IJobStore>(_store);
        }

        protected override DbTransaction BeginTransaction(IJobStore store) => _store!.Memory.BeginTransaction();

        protected override ValueTask<IJobStore?> CreateFaultArmedStoreAsync(string failpoint)
            => ValueTask.FromResult<IJobStore?>(new PlantedSummaryStore(_store!.Memory, fault, armed: true, shadow: _store.Shadow));
    }

    private sealed class WithoutRunSummary(ITestOutputHelper output, ConformanceCapabilities capabilities = ConformanceCapabilities.None)
        : ConformanceSuite(output)
    {
        protected override ConformanceCapabilities Capabilities => capabilities;

        protected override ValueTask<IJobStore> CreateStoreAsync(JobHistoryPolicy historyPolicy)
            => ValueTask.FromResult<IJobStore>(new DelegatingJobStore(new InMemoryJobStore(historyPolicy: historyPolicy)));
    }

    /// <summary>
    /// With <paramref name="sqlServerOrder"/>, the list orders run ids of one start time the way SQL Server sorts a
    /// <c>uniqueidentifier</c>, which is not Guid order. With <see cref="Fault.WriteKeepsAValue"/>, a write keeps the
    /// old value of the summary value <paramref name="keptValue"/> names.
    /// </summary>
    private sealed class PlantedSummaryStore(
        InMemoryJobStore memory, Fault fault, bool armed = false, bool sqlServerOrder = false, Dictionary<Guid, RunSummaryRow>? shadow = null,
        string? keptValue = null)
        : DelegatingJobStore(memory), IJobStore, IRunIndexStore, IStateBlobStore, IAgentRunSummaryStore
    {
        private readonly Dictionary<Guid, RunSummaryRow> _seen = [];
        private readonly Dictionary<Guid, DateTimeOffset> _lastDueAt = [];
        private readonly HashSet<Guid> _writtenWithNoDueTime = [];
        private readonly Dictionary<Guid, byte[]> _discardedOutputs = [];
        private TaskCompletionSource? _firstReader;

        public InMemoryJobStore Memory => memory;

        public Dictionary<Guid, RunSummaryRow> Shadow { get; } = shadow ?? [];

        private int Cap => memory.Bounds.MaxMonitorPageSize;

        public async ValueTask<WorkflowEnqueueResult> StartRunAsync(
            WorkflowDefinition workflow, DateTimeOffset now, ReadOnlyMemory<byte> stateAddress, ReadOnlyMemory<byte> state,
            IReadOnlyCollection<RunAttribute> attributes, IReadOnlyCollection<NewBudget>? budgets = null, RunSummaryValues? summary = null,
            DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        {
            ValueTask<WorkflowEnqueueResult> Start(RunSummaryValues? row, DbTransaction? tx)
                => memory.StartRunAsync(workflow, now, stateAddress, state, attributes, budgets, row, tx, cancellationToken);

            if (armed)
            {
                if (fault == Fault.TearsAFaultedStart && summary is not null)
                {
                    Keep(summary, now);
                }
                throw new FaultInjectedException("run-start");
            }
            switch (fault)
            {
                case Fault.StartsWithoutTheRow:
                    return await Start(null, transaction);
                case Fault.WritesARowForARejectedStart when summary is not null:
                    try
                    {
                        var started = await Start(summary, transaction);
                        if (started != WorkflowEnqueueResult.Ok)
                        {
                            Keep(summary, now);
                        }
                        return started;
                    }
                    catch
                    {
                        Keep(summary, now);
                        throw;
                    }
                case Fault.ValidatesTheSummaryAfterTheStart when summary is not null:
                    try
                    {
                        RunSummaryArguments.RequireStartOf(summary, workflow.WorkflowId, memory.Bounds);
                    }
                    catch (ArgumentException)
                    {
                        await Start(null, transaction);
                        throw;
                    }
                    break;
                case Fault.IgnoresTheCallersTransaction when summary is not null && transaction is not null:
                    var buffered = await Start(null, transaction);
                    if (buffered == WorkflowEnqueueResult.Ok)
                    {
                        Keep(summary, now);
                    }
                    return buffered;
                case Fault.StartKeepsALeftoverRow when summary is not null
                    && (await CandidatesAsync(new(), cancellationToken)).Any(row => row.Summary.RunId == summary.RunId):
                    return await Start(null, transaction);
                case Fault.KeepsTheRowAfterThePurge when summary is not null:
                    var kept = await Start(summary, transaction);
                    if (kept == WorkflowEnqueueResult.Ok)
                    {
                        Keep(summary, now);
                    }
                    return kept;
            }
            return await Start(summary, transaction);
        }

        public async ValueTask<bool> WriteRunSummaryAsync(
            RunSummaryValues summary, long version, DateTimeOffset? dueAt, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            var before = (await CandidatesAsync(new(), cancellationToken)).FirstOrDefault(row => row.Summary.RunId == summary.RunId);
            if (fault == Fault.WriteKeepsAValue && before is not null)
            {
                summary = WithTheOldValue(summary, before.Summary, keptValue!);
            }
            dueAt = fault switch
            {
                Fault.WriteStalesEveryRowFromItsRefresh => DateTimeOffset.MinValue,
                Fault.WriteKeepsTheLastDueTimeWhenGivenNone when dueAt is null && _lastDueAt.TryGetValue(summary.RunId, out var last) => last,
                _ => dueAt,
            };
            var written = fault == Fault.StalesFromADueTimeBeforeTheWrite && dueAt < now
                ? await WriteStaleFromTheDueTimeAsync(summary, version, dueAt.Value, now, cancellationToken)
                : await memory.WriteRunSummaryAsync(summary, version, dueAt, now, cancellationToken);
            if (written && dueAt is { } given)
            {
                _lastDueAt[summary.RunId] = given;
                _writtenWithNoDueTime.Remove(summary.RunId);
            }
            else if (written)
            {
                _writtenWithNoDueTime.Add(summary.RunId);
            }
            switch (fault)
            {
                case Fault.ARefusedWriteSetsTheStaleInstant when !written && before is not null && await VersionOfACleanRowWithAStaleInstantAsync(summary.RunId) is { } clean:
                    await memory.WriteRunSummaryAsync(before.Summary, clean, dueAt, now, cancellationToken);
                    await memory.SetAsideRunSummaryAsync(summary.RunId, before.RefreshedAt, cancellationToken);
                    break;
                case Fault.WriteLeavesTheRefreshTimeOfARowItLeavesDirty
                    when written && before is not null && await DirtyVersionOfAsync(summary.RunId) is { } dirty && dirty > version:
                    await memory.SetAsideRunSummaryAsync(summary.RunId, before.RefreshedAt, cancellationToken);
                    break;
                case Fault.AcceptsAStaleWrite when !written && await DirtyVersionOfAsync(summary.RunId) is { } current:
                    return await memory.WriteRunSummaryAsync(summary, current, dueAt, now, cancellationToken);
                case Fault.AcceptsAWriteAboveTheDirtyVersion when !written && await DirtyVersionOfAsync(summary.RunId) is { } below && version > below:
                    return await memory.WriteRunSummaryAsync(summary, below, dueAt, now, cancellationToken);
                case Fault.WriteCreatesAMissingRow when !written && await DirtyVersionOfAsync(summary.RunId) is null:
                    Keep(summary, now);
                    return true;
                case Fault.CleansTheRowOnEveryWrite when written && await DirtyVersionOfAsync(summary.RunId) is { } latest:
                    await memory.WriteRunSummaryAsync(summary, latest, dueAt, now, cancellationToken);
                    break;
            }
            return written;
        }

        public async ValueTask<IReadOnlyList<RunMember>> ReadRunMembersAsync(IReadOnlyCollection<Guid> runIds, CancellationToken cancellationToken = default)
        {
            switch (fault)
            {
                case Fault.AMemberReadOfNullReadsNothing when runIds is null:
                    return [];
                case Fault.RejectsAMemberReadOfExactlyTheCap when runIds.Count == Cap:
                    throw new ArgumentException($"A member read takes fewer than {Cap} ids.", nameof(runIds));
                case Fault.IgnoresTheMemberReadCap:
                case Fault.MembersReadARepeatedIdTwice:
                    var pieces = new List<RunMember>();
                    foreach (var chunk in runIds.Chunk(fault == Fault.IgnoresTheMemberReadCap ? Cap : 1))
                    {
                        pieces.AddRange(await memory.ReadRunMembersAsync(chunk, cancellationToken));
                    }
                    return pieces;
                case Fault.MembersIgnoreTheRunIds:
                    runIds = [.. (await CandidatesAsync(new(), cancellationToken)).Select(row => row.Summary.RunId)];
                    break;
            }
            var members = await memory.ReadRunMembersAsync(runIds, cancellationToken);
            switch (fault)
            {
                case Fault.MembersDropHasParent:
                    return [.. members.Select(member => member with { HasParent = false })];
                case Fault.MembersKeepTheOutputOnTheJob:
                    return [.. members.Select(member => member with { Job = member.Job with { Output = member.Output } })];
                case Fault.MembersCarryTheOutputOfAFailedMember:
                    return [.. members.Select(member => _discardedOutputs.TryGetValue(member.Job.JobId, out var discarded) ? member with { Output = discarded } : member)];
                case Fault.MembersComeOutOfSequence:
                    return [.. members.GroupBy(member => member.Job.WorkflowId).SelectMany(workflow => workflow.Reverse())];
                case Fault.MembersNameTheFirstRunAsked:
                    return [.. members.Select(member => member with { RunId = runIds.First() })];
                case Fault.MembersLeaveOutALaterWorkflow:
                    var firstWorkflow = new Dictionary<Guid, Guid?>();
                    return [.. members.Where(member => firstWorkflow.TryAdd(member.RunId, member.Job.WorkflowId) || firstWorkflow[member.RunId] == member.Job.WorkflowId)];
                case Fault.MembersKeepTheTags:
                    var tagged = new List<RunMember>();
                    foreach (var member in members)
                    {
                        tagged.Add(member with { Job = member.Job with { Tags = (await memory.GetJobAsync(member.Job.JobId, cancellationToken))!.Tags } });
                    }
                    return tagged;
                case Fault.MembersMatchTheRunIdInAnyCase:
                    var anyCase = members.ToList();
                    foreach (var runId in runIds.Distinct())
                    {
                        foreach (var workflowId in await memory.FindRunsAsync(RunAttribute.RunKey, runId.ToString("D").ToUpperInvariant(), null, Cap, cancellationToken))
                        {
                            var graph = (await memory.GetWorkflowAsync(workflowId, cancellationToken))!;
                            anyCase.AddRange(graph.Members.Select(job => new RunMember(runId, job with { Tags = JobTags.Empty, Output = null }, false, null)));
                        }
                    }
                    return anyCase;
            }
            return members;
        }

        ValueTask<OutcomeResult> IJobStore.ReportOutcomeAsync(
            Guid jobId, string workerId, int attempt, JobOutcome outcome, DateTimeOffset now, string? failureDetail, JobTags? addedTags,
            ReadOnlyMemory<byte>? output, CancellationToken cancellationToken)
        {
            if (fault == Fault.MembersCarryTheOutputOfAFailedMember && outcome is not JobOutcome.Success && output is { } discarded)
            {
                _discardedOutputs[jobId] = discarded.ToArray();
            }
            return memory.ReportOutcomeAsync(jobId, workerId, attempt, outcome, now, failureDetail, addedTags, output, cancellationToken);
        }

        private static RunSummaryValues WithTheOldValue(RunSummaryValues summary, RunSummaryValues old, string value) => value switch
        {
            nameof(RunSummaryValues.Segment) => summary with { Segment = old.Segment },
            nameof(RunSummaryValues.Agent) => summary with { Agent = old.Agent },
            nameof(RunSummaryValues.Version) => summary with { Version = old.Version },
            nameof(RunSummaryValues.Principal) => summary with { Principal = old.Principal },
            nameof(RunSummaryValues.Subject) => summary with { Subject = old.Subject },
            nameof(RunSummaryValues.ParentRunId) => summary with { ParentRunId = old.ParentRunId },
            nameof(RunSummaryValues.Status) => summary with { Status = old.Status },
            nameof(RunSummaryValues.WaitReason) => summary with { WaitReason = old.WaitReason },
            nameof(RunSummaryValues.WaitingSince) => summary with { WaitingSince = old.WaitingSince },
            nameof(RunSummaryValues.Attention) => summary with { Attention = old.Attention },
            nameof(RunSummaryValues.FailureReason) => summary with { FailureReason = old.FailureReason },
            nameof(RunSummaryValues.NodeExecutions) => summary with { NodeExecutions = old.NodeExecutions },
            nameof(RunSummaryValues.StartedAt) => summary with { StartedAt = old.StartedAt },
            nameof(RunSummaryValues.EndedAt) => summary with { EndedAt = old.EndedAt },
            _ => throw new ArgumentOutOfRangeException(nameof(value), value, "Add a case that keeps the old value of this summary value."),
        };

        public async ValueTask MarkRunsDirtyAsync(IReadOnlyCollection<Guid> runIds, CancellationToken cancellationToken = default)
        {
            switch (fault)
            {
                case Fault.MarksARepeatedIdTwice:
                    foreach (var id in runIds)
                    {
                        await memory.MarkRunsDirtyAsync([id], cancellationToken);
                    }
                    return;
                case Fault.IgnoresTheMarkCap:
                    foreach (var chunk in runIds.Chunk(Cap))
                    {
                        await memory.MarkRunsDirtyAsync(chunk, cancellationToken);
                    }
                    return;
                case Fault.RejectsAMarkOfExactlyTheCap when runIds.Count == Cap:
                    throw new ArgumentException($"A mark takes fewer than {Cap} ids.", nameof(runIds));
                case Fault.SkipsAMarkOfExactlyTheCap when runIds.Count == Cap:
                    return;
                case Fault.MarkSkipsARowWrittenWithNoDueTime:
                    runIds = [.. runIds.Where(id => !_writtenWithNoDueTime.Contains(id))];
                    break;
            }
            await memory.MarkRunsDirtyAsync(runIds, cancellationToken);
        }

        public async ValueTask MarkRunsStaleAsync(IReadOnlyCollection<Guid> runIds, CancellationToken cancellationToken = default)
        {
            switch (fault)
            {
                case Fault.StaleMarkMarksDirty:
                    await memory.MarkRunsDirtyAsync(runIds, cancellationToken);
                    return;
                case Fault.StaleMarkChangesNothing:
                    return;
                case Fault.StaleMarkTakesOnlyItsFirstId:
                    await memory.MarkRunsStaleAsync([.. runIds.Take(1)], cancellationToken);
                    return;
                case Fault.IgnoresTheStaleMarkCap:
                    foreach (var chunk in runIds.Chunk(Cap))
                    {
                        await memory.MarkRunsStaleAsync(chunk, cancellationToken);
                    }
                    return;
                case Fault.RejectsAStaleMarkOfExactlyTheCap when runIds.Count == Cap:
                    throw new ArgumentException($"A stale mark takes fewer than {Cap} ids.", nameof(runIds));
            }
            await memory.MarkRunsStaleAsync(runIds, cancellationToken);
        }

        public async ValueTask<bool> SetAsideRunSummaryAsync(Guid runId, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            var run = new RunAttribute(RunAttribute.RunKey, runId.ToString("D"));
            var indexed = (await memory.FindRunsAsync(run.Key, run.Value, null, 1, cancellationToken)).Count > 0;
            switch (fault)
            {
                case Fault.SetAsideKeepsTheRowOfARunNoWorkflowIndexes when !indexed:
                case Fault.SetAsideLeavesTheRefreshTime when indexed:
                    return false;
                case Fault.SetAsideChecksOnlyTheRunsOwnWorkflow when !(await memory.GetRunAttributesAsync(runId, cancellationToken)).Contains(run):
                    return true;
                case Fault.SetAsideCleansTheRow when indexed && await DirtyVersionOfAsync(runId) is { } version:
                    var kept = await memory.SetAsideRunSummaryAsync(runId, now, cancellationToken);
                    var values = (await CandidatesAsync(new(), cancellationToken)).Single(row => row.Summary.RunId == runId).Summary;
                    await memory.WriteRunSummaryAsync(values, version, null, now, cancellationToken);
                    return kept;
            }
            return await memory.SetAsideRunSummaryAsync(runId, now, cancellationToken);
        }

        public ValueTask<RunSummaryReconcileResult> ReconcileRunSummariesAsync(
            int limit, DateTimeOffset endedBefore, CancellationToken cancellationToken = default)
            => memory.ReconcileRunSummariesAsync(limit, endedBefore, cancellationToken);

        async ValueTask<int> IJobStore.PurgeTerminalAsync(
            TerminalStateClass stateClass, DateTimeOffset terminalBefore, int maxJobs, CancellationToken cancellationToken)
        {
            if (fault != Fault.KeepsTheRowWhenOneSweepDeletesEverySegment)
            {
                return await memory.PurgeTerminalAsync(stateClass, terminalBefore, maxJobs, cancellationToken);
            }
            var before = await CandidatesAsync(new(), cancellationToken);
            var segments = new Dictionary<Guid, int>();
            foreach (var row in before)
            {
                segments[row.Summary.RunId] = (await memory.FindRunsAsync(RunAttribute.RunKey, row.Summary.RunId.ToString("D"), null, Cap, cancellationToken)).Count;
            }
            var purged = await memory.PurgeTerminalAsync(stateClass, terminalBefore, maxJobs, cancellationToken);
            var after = (await CandidatesAsync(new(), cancellationToken)).Select(row => row.Summary.RunId).ToHashSet();
            foreach (var row in before.Where(row => !after.Contains(row.Summary.RunId) && segments[row.Summary.RunId] > 1))
            {
                Keep(row.Summary, row.RefreshedAt);
            }
            return purged;
        }

        public async ValueTask<IReadOnlyList<DirtyRunSummary>> ClaimDirtyRunSummariesAsync(
            DirtyRunSummaryQuery query, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            switch (fault)
            {
                case Fault.AcceptsAPageSizeOfZero:
                    query = query with { Limit = Math.Max(query.Limit, 1) };
                    break;
                case Fault.IgnoresStaleRows:
                    query = query with { StaleBefore = DateTimeOffset.MinValue };
                    break;
                case Fault.IgnoresTheAgentsFilter:
                    query = query with { Agents = null };
                    break;
                case Fault.IgnoresRefreshedBefore:
                    query = query with { RefreshedBefore = DateTimeOffset.MaxValue };
                    break;
                case Fault.ListsADirtyRowRefreshedAtRefreshedBefore when query.RefreshedBefore < DateTimeOffset.MaxValue:
                    query = query with { RefreshedBefore = query.RefreshedBefore.AddTicks(1) };
                    break;
                case Fault.CutsStaleRowsAtRefreshedBefore when query.StaleBefore > query.RefreshedBefore:
                    query = query with { StaleBefore = query.RefreshedBefore };
                    break;
                case Fault.PutsStaleRowsFirst:
                    var dirty = memory.PeekDirtyRunSummaries(query with { StaleBefore = DateTimeOffset.MinValue, Limit = Cap });
                    var all = memory.PeekDirtyRunSummaries(query with { Limit = Cap });
                    return [.. all.Except(dirty).Concat(dirty).Take(query.Limit)];
                case Fault.ClaimLeavesTheRefreshTime:
                    return memory.PeekDirtyRunSummaries(query);
                case Fault.ClaimLeavesTheStaleInstant:
                    var held = memory.PeekDirtyRunSummaries(query);
                    foreach (var row in held)
                    {
                        await memory.SetAsideRunSummaryAsync(row.RunId, now, cancellationToken);
                    }
                    return held;
                case Fault.OrdersStaleRowsByRefreshTime:
                    var rows = (await CandidatesAsync(new(), cancellationToken)).ToDictionary(row => row.Summary.RunId);
                    var dirtyRows = memory.PeekDirtyRunSummaries(query with { StaleBefore = DateTimeOffset.MinValue, Limit = Cap });
                    var staleRows = memory.PeekDirtyRunSummaries(query with { Limit = Cap }).Except(dirtyRows)
                        .OrderBy(row => rows[row.RunId].RefreshedAt).ThenBy(row => row.RunId);
                    IReadOnlyList<DirtyRunSummary> byRefresh = [.. dirtyRows.Concat(staleRows).Take(Math.Min(query.Limit, Cap))];
                    foreach (var row in byRefresh)
                    {
                        _ = dirtyRows.Contains(row)
                            ? await memory.SetAsideRunSummaryAsync(row.RunId, now, cancellationToken)
                            : await RestampStaleRowAsync(rows[row.RunId].Summary, row.Version, now, cancellationToken);
                    }
                    return byRefresh;
                case Fault.ClaimSetsTheRefreshTimeOfRowsPastTheLimit:
                    var due = memory.PeekDirtyRunSummaries(query with { Limit = Cap });
                    var taken = await memory.ClaimDirtyRunSummariesAsync(query, now, cancellationToken);
                    foreach (var row in due.Except(taken))
                    {
                        await memory.SetAsideRunSummaryAsync(row.RunId, now, cancellationToken);
                    }
                    return taken;
                case Fault.ClaimCleansTheRow:
                    var cleaned = await memory.ClaimDirtyRunSummariesAsync(query, now, cancellationToken);
                    var values = (await CandidatesAsync(new(), cancellationToken)).ToDictionary(row => row.Summary.RunId, row => row.Summary);
                    foreach (var row in cleaned)
                    {
                        await memory.WriteRunSummaryAsync(values[row.RunId], row.Version, null, now, cancellationToken);
                    }
                    return cleaned;
                case Fault.ClaimMarksTheRow:
                    var marked = await memory.ClaimDirtyRunSummariesAsync(query, now, cancellationToken);
                    await memory.MarkRunsDirtyAsync([.. marked.Select(row => row.RunId)], cancellationToken);
                    return marked;
                case Fault.ClaimReadsThenWrites:
                    var read = memory.PeekDirtyRunSummaries(query);
                    var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    if (Interlocked.CompareExchange(ref _firstReader, waiting, null) is { } first)
                    {
                        first.TrySetResult();
                    }
                    else
                    {
                        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
                    }
                    foreach (var row in read)
                    {
                        await memory.SetAsideRunSummaryAsync(row.RunId, now, cancellationToken);
                    }
                    return read;
            }
            return await memory.ClaimDirtyRunSummariesAsync(query, now, cancellationToken);
        }

        public async ValueTask<IReadOnlyList<RunSummaryRow>> ListRunSummariesAsync(RunSummaryQuery query, CancellationToken cancellationToken = default)
        {
            var page = await ListAsync(query, cancellationToken);
            foreach (var row in page)
            {
                _seen[row.Summary.RunId] = row;
            }
            return page;
        }

        private async ValueTask<IReadOnlyList<RunSummaryRow>> ListAsync(RunSummaryQuery query, CancellationToken cancellationToken)
        {
            var filter = query.Filter;
            switch (fault)
            {
                case Fault.AcceptsAPageSizeOfZero:
                    return await memory.ListRunSummariesAsync(query with { Limit = Math.Max(query.Limit, 1) }, cancellationToken);
                case Fault.IgnoresThePageCap when query.Limit > Cap:
                    var first = await memory.ListRunSummariesAsync(query, cancellationToken);
                    var rest = first.Count > 0 ? await memory.ListRunSummariesAsync(query with { After = Cursor(first[^1]) }, cancellationToken) : [];
                    return [.. first, .. rest.Take(query.Limit - first.Count)];
                case Fault.RepeatsTheCursorRow when query.After is { } after:
                    var next = await memory.ListRunSummariesAsync(query, cancellationToken);
                    return [_seen[after.RunId], .. next.Take(query.Limit - 1)];
                case Fault.DropsTiesOfTheCursorTime when query.After is { } after:
                    return await ListInProcessAsync(query with { After = null }, filter, row => new(row.StartedAt < after.StartedAt), cancellationToken);
                case Fault.MatchesTheAgentCaseInsensitively when filter.Agent is { } agent:
                    return await ListInProcessAsync(
                        query, filter with { Agent = null }, row => new(string.Equals(row.Agent, agent, StringComparison.OrdinalIgnoreCase)), cancellationToken);
                case Fault.MatchesAnyOfTheAttributes when filter.Attributes.Count > 1:
                    return await ListInProcessAsync(
                        query, filter with { Attributes = [] },
                        async row => (await memory.GetRunAttributesAsync(row.Segment, cancellationToken)).Any(filter.Attributes.Contains), cancellationToken);
                case Fault.MatchesTheAttributesOfTheFirstSegment when filter.Attributes.Count > 0:
                    return await ListInProcessAsync(
                        query, filter with { Attributes = [] },
                        async row => filter.Attributes.All((await memory.GetRunAttributesAsync(row.RunId, cancellationToken)).Contains), cancellationToken);
            }
            if (sqlServerOrder || (Shadow.Count > 0 && IsEveryRow(filter)))
            {
                return await ListInProcessAsync(query, filter, _ => new(true), cancellationToken);
            }
            return await memory.ListRunSummariesAsync(query, cancellationToken);
        }

        public async ValueTask<long> CountRunSummariesAsync(RunSummaryFilter filter, long limit, CancellationToken cancellationToken = default)
        {
            switch (fault)
            {
                case Fault.AcceptsAPageSizeOfZero:
                    limit = Math.Max(limit, 1);
                    break;
                case Fault.CountIgnoresItsLimit:
                    limit = long.MaxValue;
                    break;
                case Fault.CountIgnoresTheFilter:
                    filter = new();
                    break;
            }
            if (Shadow.Count > 0 && IsEveryRow(filter))
            {
                return Math.Min(limit, (await CandidatesAsync(filter, cancellationToken)).Count);
            }
            return await memory.CountRunSummariesAsync(filter, limit, cancellationToken);
        }

        private async ValueTask<IReadOnlyList<RunSummaryRow>> ListInProcessAsync(
            RunSummaryQuery query, RunSummaryFilter filter, Func<RunSummaryValues, ValueTask<bool>> matches, CancellationToken cancellationToken)
        {
            var limit = RunSummaryArguments.PageSize(query.Limit, memory.Bounds);
            var rows = new List<RunSummaryRow>();
            foreach (var row in await CandidatesAsync(filter, cancellationToken))
            {
                if ((query.After is not { } after || Compare(Cursor(row), after) < 0) && await matches(row.Summary))
                {
                    rows.Add(row);
                }
            }
            rows.Sort((x, y) => Compare(Cursor(y), Cursor(x)));
            return [.. rows.Take(limit)];
        }

        private async ValueTask<List<RunSummaryRow>> CandidatesAsync(RunSummaryFilter filter, CancellationToken cancellationToken)
        {
            var rows = new List<RunSummaryRow>();
            RunSummaryCursor? after = null;
            while (await memory.ListRunSummariesAsync(new() { Filter = filter, After = after, Limit = Cap }, cancellationToken) is { Count: > 0 } page)
            {
                rows.AddRange(page);
                after = Cursor(page[^1]);
            }
            if (IsEveryRow(filter))
            {
                var stored = rows.Select(row => row.Summary.RunId).ToHashSet();
                rows.AddRange(Shadow.Values.Where(row => !stored.Contains(row.Summary.RunId)));
            }
            return rows;
        }

        private int Compare(RunSummaryCursor x, RunSummaryCursor y)
        {
            var byTime = x.StartedAt.CompareTo(y.StartedAt);
            if (byTime != 0)
            {
                return byTime;
            }
            return sqlServerOrder ? new SqlGuid(x.RunId).CompareTo(new SqlGuid(y.RunId)) : x.RunId.CompareTo(y.RunId);
        }

        private async ValueTask<bool> WriteStaleFromTheDueTimeAsync(
            RunSummaryValues summary, long version, DateTimeOffset dueAt, DateTimeOffset now, CancellationToken cancellationToken)
        {
            var written = await memory.WriteRunSummaryAsync(summary, version, dueAt, dueAt, cancellationToken);
            if (written)
            {
                await memory.SetAsideRunSummaryAsync(summary.RunId, now, cancellationToken);
            }
            return written;
        }

        private ValueTask<bool> RestampStaleRowAsync(RunSummaryValues summary, long version, DateTimeOffset now, CancellationToken cancellationToken)
            => memory.WriteRunSummaryAsync(summary, version, now, now, cancellationToken);

        private async ValueTask<long?> VersionOfACleanRowWithAStaleInstantAsync(Guid runId)
            => memory.PeekDirtyRunSummaries(new() { RefreshedBefore = DateTimeOffset.MaxValue, StaleBefore = DateTimeOffset.MinValue, Limit = Cap })
                .Any(row => row.RunId == runId) ? null : await DirtyVersionOfAsync(runId);

        private ValueTask<long?> DirtyVersionOfAsync(Guid runId)
            => ValueTask.FromResult(memory.PeekDirtyRunSummaries(new() { RefreshedBefore = DateTimeOffset.MaxValue, StaleBefore = DateTimeOffset.MaxValue, Limit = Cap })
                .FirstOrDefault(row => row.RunId == runId)?.Version);

        private void Keep(RunSummaryValues summary, DateTimeOffset now) => Shadow[summary.RunId] = new RunSummaryRow(summary, now);

        private static RunSummaryCursor Cursor(RunSummaryRow row) => new(row.Summary.StartedAt, row.Summary.RunId);

        private static bool IsEveryRow(RunSummaryFilter filter)
            => filter is { Agent: null, Status: null, WaitReason: null, Attention: false, ParentRunId: null, Attributes.Count: 0 };

        public ValueTask<IReadOnlyList<Guid>> FindRunsAsync(string key, string value, Guid? after, int limit, CancellationToken cancellationToken = default)
            => memory.FindRunsAsync(key, value, after, limit, cancellationToken);

        public ValueTask<IReadOnlyList<RunAttribute>> GetRunAttributesAsync(Guid workflowId, CancellationToken cancellationToken = default)
            => memory.GetRunAttributesAsync(workflowId, cancellationToken);

        public ValueTask<StateBlobPutResult> PutStateBlobAsync(
            Guid workflowId, ReadOnlyMemory<byte> address, ReadOnlyMemory<byte> content,
            DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => memory.PutStateBlobAsync(workflowId, address, content, transaction, cancellationToken);

        public ValueTask<ReadOnlyMemory<byte>?> GetStateBlobAsync(
            Guid workflowId, ReadOnlyMemory<byte> address, CancellationToken cancellationToken = default)
            => memory.GetStateBlobAsync(workflowId, address, cancellationToken);
    }

    private sealed class RecordingOutput : ITestOutputHelper
    {
        public List<string> Lines { get; } = [];

        public void WriteLine(string message) => Lines.Add(message);

        public void WriteLine(string format, params object[] args) => Lines.Add(string.Format(format, args));
    }
}
