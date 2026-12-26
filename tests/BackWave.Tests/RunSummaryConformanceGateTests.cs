using System.Data.Common;
using System.Data.SqlTypes;
using System.Text;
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
        GroupCountIgnoresTheFilter,
        GroupCountIgnoresItsLimit,
        GroupCountMergesTheWaitReasons,
        GroupCountMergesAttention,
        GroupCountAcceptsALimitOfZero,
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
        WriteDropsTheWalkStart,
        WriteKeepsTheWalkStartWhenGivenNone,
        ARefusedWriteStoresTheWalkStart,
        DirtyClaimDropsTheWalkStart,
        StaleClaimDropsTheWalkStart,
        ClaimClearsTheWalkStart,
        MarkClearsTheWalkStart,
        StartKeepsTheWalkStartOfALeftoverRow,
        ReturnsTheResultsInRunIdOrder,
        MisalignsTheWalkStartsOfABatch,
        MisalignsTheDueTimesOfABatch,
        MisalignsTheVersionsOfABatch,
        MisalignsAValueOfABatch,
        KeepsTheWalkStartOfAWriteThatLeavesTheRowDirty,
        StopsAtTheFirstRefusedWrite,
        RejectsAnEmptyWrite,
        AnEmptyWriteRefreshesEveryRow,
        AWriteOfNullWritesNothing,
        SkipsANullWrite,
        AcceptsTwoWritesOfOneRun,
        ChecksEachWriteAsItWrites,
        IgnoresTheWriteCap,
        RejectsAWriteOfExactlyTheCap,
        SkipsAWriteOfExactlyTheCap,
        MembersByIdKeepTheTags,
        MembersByIdKeepTheOutputOnTheJob,
        MembersByIdCarryTheOutputOfAFailedJob,
        MembersByIdDropTheOutput,
        MembersByIdTakeAJobOutsideAWorkflow,
        MembersByIdReadARepeatedIdTwice,
        MembersByIdReadOnlyTheFirstId,
        MembersByIdReadEveryMemberOfTheirWorkflows,
        IgnoresTheMembersByIdCap,
        RejectsAMembersByIdReadOfExactlyTheCap,
        AMembersByIdReadOfNullReadsNothing,
        KeepsAnEarlierWalkStart,
        KeepsTheWalkStartOfACleanRow,
        StaleMarkClearsTheWalkStart,
        SetAsideClearsTheWalkStart,
        ReplacesAnUnpairedSurrogate,
        WriteCutsTheLongestText,
        WriteReplacesNonAsciiText,
        WriteReplacesASurrogatePair,
        CountLimitsBeforeTheAttributeFilter,
        GroupCountLimitsBeforeTheAttributeFilter,
        CountIgnoresItsLimitWithAnAttributeFilter,
        GroupCountIgnoresItsLimitWithAnAttributeFilter,
        CountMatchesAnySegment,
        GroupCountMatchesAnySegment,
        CountOverflowsALimitAboveIntMax,
        GroupCountOverflowsALimitAboveIntMax,
        GroupCountReturnsAZeroGroupWhenNothingMatches,
        GroupCountMergesTheStatuses,
        StartWritesTheRowClean,
        StartDropsAValue,
        ListsOldestFirst,
        ClaimMatchesTheAgentCaseInsensitively,
        ClaimTakesNoAgentsAsEveryAgent,
        ClaimAcceptsALimitOfZero,
        CountAcceptsALimitOfZero,
        ListTakesANegativeLimitAsNoLimit,
        ClaimTakesANegativeLimitAsNoLimit,
        CountTakesANegativeLimitAsNoLimit,
        GroupCountTakesANegativeLimitAsNoLimit,
        ListAcceptsANullQuery,
        ClaimAcceptsANullQuery,
        CountAcceptsANullFilter,
        GroupCountAcceptsANullFilter,
        ParentCountIgnoresTheAttributes,
        ParentGroupCountIgnoresTheAttributes,
        ParentCountMatchesTheFirstSegment,
        ParentGroupCountMatchesTheFirstSegment,
        ParentCountLimitsBeforeTheAttributeFilter,
        ParentGroupCountLimitsBeforeTheAttributeFilter,
        StartAcceptsABudgetHold,
        DropsAHoldValue,
        KeepsAnOldHoldValue,
        KeepsTheHoldOfAWriteWithoutOne,
        FiltersOutHeldRows,
        CountsHeldRowsApart,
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
        ["grouped count"] = s => s.Clause_5_22_RunSummary_TheGroupedCount_CountsEachSetOfValues_AndReadsAtMostItsLimit(),
        ["parent and attribute"] = s => s.Clause_5_22_RunSummary_AParentAndAttributeFilter_MatchesTheChildrenWhoseCurrentSegmentHoldsTheAttribute(),
        ["page size"] = s => s.Clause_5_22_RunSummary_ALimitBelowOne_IsRejected_AndOneAboveTheCap_IsClamped(),
        ["null arguments"] = s => s.Clause_5_22_RunSummary_ANullQueryOrFilter_IsRejected(),
        ["purge"] = s => s.Clause_5_22_RunSummary_TheRowIsDeletedWithTheRunsLastSegment(),
        ["leftover row"] = s => s.Clause_5_22_RunSummary_AStartOverALeftoverRow_ReplacesIt(),
        ["no due time"] = s => s.Clause_5_22_RunSummary_ARowWrittenWithNoDueTime_IsNeverStale_AndAMarkStillMakesItDirty(),
        ["due time"] = s => s.Clause_5_22_RunSummary_ARowGoesStale_FromTheLaterOfItsDueTimeAndItsWrite(),
        ["stale order"] = s => s.Clause_5_22_RunSummary_AClaim_TakesStaleRowsEarliestStaleInstantFirst(),
        ["stale window"] = s => s.Clause_5_22_RunSummary_AClaimOfAStaleRow_RestartsItsStaleWindow(),
        ["members"] = s => s.Clause_5_22_RunSummary_AMemberRead_ReturnsEveryMemberOfEveryWorkflowThatHoldsTheRunsRow(),
        ["member read cap"] = s => s.Clause_5_22_RunSummary_AMemberRead_TakesUpToTheCap_AndRejectsMoreOrNull(),
        ["stale mark"] = s => s.Clause_5_22_RunSummary_AStaleMark_PutsACleanLiveRowFirstAmongTheStaleRows_AndLeavesEveryOtherRow(),
        ["walk start"] = s => s.Clause_5_22_RunSummary_AClaim_ReturnsTheWalkStartOfTheLastAcceptedWrite(),
        ["several runs"] = s => s.Clause_5_22_RunSummary_AWriteOfSeveralRuns_DecidesEachWriteOnItsOwn_InTheOrderOfTheWrites(),
        ["several accepted"] = s => s.Clause_5_22_RunSummary_AWriteOfSeveralAcceptedRuns_StoresEachWriteOnItsOwnRow(),
        ["write arguments"] = s => s.Clause_5_22_RunSummary_AWrite_ChecksEveryWriteBeforeItWritesAny(),
        ["write cap"] = s => s.Clause_5_22_RunSummary_AWrite_TakesUpToTheCap_AndRejectsMore(),
        ["members by id"] = s => s.Clause_5_22_RunSummary_AReadOfMembersByJobId_ReturnsEachWorkflowMemberItNamesOnce(),
        ["members by id cap"] = s => s.Clause_5_22_RunSummary_AReadOfMembersByJobId_TakesUpToTheCap_AndRejectsMoreOrNull(),
        ["budget hold"] = s => s.Clause_5_22_RunSummary_AWriteStoresItsBudgetHoldAsGiven_AndAWriteWithoutOneClearsIt(),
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
        { Fault.GroupCountIgnoresTheFilter, "filters" },
        { Fault.GroupCountIgnoresTheFilter, "grouped count" },
        { Fault.GroupCountIgnoresItsLimit, "grouped count" },
        { Fault.GroupCountMergesTheWaitReasons, "grouped count" },
        { Fault.GroupCountMergesAttention, "grouped count" },
        { Fault.GroupCountAcceptsALimitOfZero, "grouped count" },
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
        { Fault.WriteDropsTheWalkStart, "walk start" },
        { Fault.WriteKeepsTheWalkStartWhenGivenNone, "walk start" },
        { Fault.ARefusedWriteStoresTheWalkStart, "walk start" },
        { Fault.DirtyClaimDropsTheWalkStart, "walk start" },
        { Fault.StaleClaimDropsTheWalkStart, "walk start" },
        { Fault.ClaimClearsTheWalkStart, "walk start" },
        { Fault.MarkClearsTheWalkStart, "walk start" },
        { Fault.StartKeepsTheWalkStartOfALeftoverRow, "leftover row" },
        { Fault.ReturnsTheResultsInRunIdOrder, "several runs" },
        { Fault.MisalignsTheWalkStartsOfABatch, "several runs" },
        { Fault.MisalignsTheWalkStartsOfABatch, "several accepted" },
        { Fault.MisalignsTheDueTimesOfABatch, "several runs" },
        { Fault.MisalignsTheDueTimesOfABatch, "several accepted" },
        { Fault.KeepsTheWalkStartOfAWriteThatLeavesTheRowDirty, "several accepted" },
        { Fault.StopsAtTheFirstRefusedWrite, "several runs" },
        { Fault.AcceptsAStaleWrite, "several runs" },
        { Fault.WriteCreatesAMissingRow, "several runs" },
        { Fault.RejectsAnEmptyWrite, "several runs" },
        { Fault.AnEmptyWriteRefreshesEveryRow, "several runs" },
        { Fault.AWriteOfNullWritesNothing, "write arguments" },
        { Fault.SkipsANullWrite, "write arguments" },
        { Fault.AcceptsTwoWritesOfOneRun, "write arguments" },
        { Fault.ChecksEachWriteAsItWrites, "write arguments" },
        { Fault.IgnoresTheWriteCap, "write cap" },
        { Fault.RejectsAWriteOfExactlyTheCap, "write cap" },
        { Fault.SkipsAWriteOfExactlyTheCap, "write cap" },
        { Fault.MembersByIdKeepTheTags, "members by id" },
        { Fault.MembersByIdKeepTheOutputOnTheJob, "members by id" },
        { Fault.MembersByIdCarryTheOutputOfAFailedJob, "members by id" },
        { Fault.MembersByIdDropTheOutput, "members by id" },
        { Fault.MembersByIdTakeAJobOutsideAWorkflow, "members by id" },
        { Fault.MembersByIdReadARepeatedIdTwice, "members by id" },
        { Fault.MembersByIdReadOnlyTheFirstId, "members by id" },
        { Fault.MembersByIdReadEveryMemberOfTheirWorkflows, "members by id" },
        { Fault.IgnoresTheMembersByIdCap, "members by id cap" },
        { Fault.RejectsAMembersByIdReadOfExactlyTheCap, "members by id cap" },
        { Fault.AMembersByIdReadOfNullReadsNothing, "members by id cap" },
        { Fault.MisalignsTheVersionsOfABatch, "several runs" },
        { Fault.MisalignsTheVersionsOfABatch, "several accepted" },
        { Fault.KeepsAnEarlierWalkStart, "walk start" },
        { Fault.KeepsTheWalkStartOfACleanRow, "walk start" },
        { Fault.StaleMarkClearsTheWalkStart, "stale mark" },
        { Fault.SetAsideClearsTheWalkStart, "set aside" },
        { Fault.ReplacesAnUnpairedSurrogate, "wrong summary" },
        { Fault.ReplacesAnUnpairedSurrogate, "write arguments" },
        { Fault.WriteCutsTheLongestText, "write" },
        { Fault.WriteReplacesNonAsciiText, "write" },
        { Fault.WriteReplacesASurrogatePair, "write" },
        { Fault.CountLimitsBeforeTheAttributeFilter, "count limit" },
        { Fault.GroupCountLimitsBeforeTheAttributeFilter, "grouped count" },
        { Fault.CountIgnoresItsLimitWithAnAttributeFilter, "count limit" },
        { Fault.GroupCountIgnoresItsLimitWithAnAttributeFilter, "grouped count" },
        { Fault.CountMatchesAnySegment, "current segment" },
        { Fault.GroupCountMatchesAnySegment, "current segment" },
        { Fault.CountOverflowsALimitAboveIntMax, "count limit" },
        { Fault.GroupCountOverflowsALimitAboveIntMax, "grouped count" },
        { Fault.GroupCountReturnsAZeroGroupWhenNothingMatches, "grouped count" },
        { Fault.GroupCountMergesTheStatuses, "grouped count" },
        { Fault.StartWritesTheRowClean, "start values" },
        { Fault.ListsOldestFirst, "pages" },
        { Fault.ClaimMatchesTheAgentCaseInsensitively, "claim order" },
        { Fault.ClaimTakesNoAgentsAsEveryAgent, "claim order" },
        { Fault.ClaimAcceptsALimitOfZero, "page size" },
        { Fault.CountAcceptsALimitOfZero, "page size" },
        { Fault.GroupCountAcceptsALimitOfZero, "page size" },
        { Fault.ListTakesANegativeLimitAsNoLimit, "page size" },
        { Fault.ClaimTakesANegativeLimitAsNoLimit, "page size" },
        { Fault.CountTakesANegativeLimitAsNoLimit, "page size" },
        { Fault.GroupCountTakesANegativeLimitAsNoLimit, "page size" },
        { Fault.ListAcceptsANullQuery, "null arguments" },
        { Fault.ClaimAcceptsANullQuery, "null arguments" },
        { Fault.CountAcceptsANullFilter, "null arguments" },
        { Fault.GroupCountAcceptsANullFilter, "null arguments" },
        { Fault.ParentCountIgnoresTheAttributes, "parent and attribute" },
        { Fault.ParentGroupCountIgnoresTheAttributes, "parent and attribute" },
        { Fault.ParentCountMatchesTheFirstSegment, "parent and attribute" },
        { Fault.ParentGroupCountMatchesTheFirstSegment, "parent and attribute" },
        { Fault.ParentCountLimitsBeforeTheAttributeFilter, "parent and attribute" },
        { Fault.ParentGroupCountLimitsBeforeTheAttributeFilter, "parent and attribute" },
        { Fault.StartAcceptsABudgetHold, "wrong summary" },
        { Fault.KeepsTheHoldOfAWriteWithoutOne, "budget hold" },
        { Fault.FiltersOutHeldRows, "budget hold" },
        { Fault.CountsHeldRowsApart, "budget hold" },
    };

    public static TheoryData<string> EveryValueOfAHold => [.. typeof(RunSummaryBudgetHold).GetProperties().Select(value => value.Name)];

    [Theory]
    [MemberData(nameof(EveryValueOfAHold))]
    public async Task AWriteThatDropsOneValueOfAHold_TurnsTheBudgetHoldClauseRed(string value)
        => await Assert.ThrowsAnyAsync<XunitException>(() => Clauses["budget hold"](new PlantedSuite(Fault.DropsAHoldValue, faultedValue: value)));

    [Theory]
    [MemberData(nameof(EveryValueOfAHold))]
    public async Task AWriteThatKeepsOneValueOfTheOldHold_TurnsTheBudgetHoldClauseRed(string value)
        => await Assert.ThrowsAnyAsync<XunitException>(() => Clauses["budget hold"](new PlantedSuite(Fault.KeepsAnOldHoldValue, faultedValue: value)));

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
        var suite = new PlantedSuite(Fault.WriteKeepsAValue, faultedValue: value);

        await Assert.ThrowsAnyAsync<XunitException>(() => Clauses["write"](suite));
    }

    // A start that drops its segment or agent throws, the start values clause starts no run with an end time, and a
    // start's summary has no budget hold.
    public static TheoryData<string> EveryValueAStartDrops
        => [.. typeof(RunSummaryValues).GetProperties().Select(value => value.Name)
            .Except([
                nameof(RunSummaryValues.RunId), nameof(RunSummaryValues.Segment), nameof(RunSummaryValues.Agent), nameof(RunSummaryValues.EndedAt),
                nameof(RunSummaryValues.BudgetHold),
            ])];

    [Theory]
    [MemberData(nameof(EveryValueAStartDrops))]
    public async Task AStartThatDropsOneValue_TurnsTheStartValuesClauseRed(string value)
    {
        var suite = new PlantedSuite(Fault.StartDropsAValue, faultedValue: value);

        await Assert.ThrowsAnyAsync<XunitException>(() => Clauses["start values"](suite));
    }

    [Theory]
    [MemberData(nameof(EveryValueAWriteStores))]
    public async Task AWriteThatMovesOneValueToAnotherRowOfItsBatch_TurnsTheBatchClausesRed(string value)
    {
        await Assert.ThrowsAnyAsync<XunitException>(() => Clauses["several runs"](new PlantedSuite(Fault.MisalignsAValueOfABatch, faultedValue: value)));
        await Assert.ThrowsAnyAsync<XunitException>(() => Clauses["several accepted"](new PlantedSuite(Fault.MisalignsAValueOfABatch, faultedValue: value)));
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
        Fault fault, ITestOutputHelper? output = null, ConformanceCapabilities? capabilities = null, bool sqlServerOrder = false, string? faultedValue = null)
        : ConformanceSuite(output ?? new RecordingOutput())
    {
        protected override ConformanceCapabilities Capabilities
            => capabilities ?? ConformanceCapabilities.RunSummary | ConformanceCapabilities.FaultInjection;

        private PlantedSummaryStore? _store;

        protected override ValueTask<IJobStore> CreateStoreAsync(JobHistoryPolicy historyPolicy)
        {
            _store = new PlantedSummaryStore(new InMemoryJobStore(historyPolicy: historyPolicy), fault, sqlServerOrder: sqlServerOrder, faultedValue: faultedValue);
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
    /// old value of the summary value <paramref name="faultedValue"/> names, and with
    /// <see cref="Fault.MisalignsAValueOfABatch"/>, a write of several runs stores that value of each write on the row of
    /// the next.
    /// </summary>
    private sealed class PlantedSummaryStore(
        InMemoryJobStore memory, Fault fault, bool armed = false, bool sqlServerOrder = false, Dictionary<Guid, RunSummaryRow>? shadow = null,
        string? faultedValue = null)
        : DelegatingJobStore(memory), IJobStore, IRunIndexStore, IStateBlobStore, IAgentRunSummaryStore
    {
        private readonly Dictionary<Guid, RunSummaryRow> _seen = [];
        private readonly Dictionary<Guid, DateTimeOffset> _lastDueAt = [];
        private readonly HashSet<Guid> _writtenWithNoDueTime = [];
        private readonly Dictionary<Guid, byte[]> _discardedOutputs = [];
        private readonly Dictionary<Guid, Guid?> _lastWalkFrom = [];

        private readonly Dictionary<Guid, Guid?> _faultedWalkFromUntilAcceptedWrite = [];
        private TaskCompletionSource? _firstReader;

        public InMemoryJobStore Memory => memory;

        public Dictionary<Guid, RunSummaryRow> Shadow { get; } = shadow ?? [];

        private int Cap => memory.Bounds.MaxMonitorPageSize;

        // A fault keyed on the count of a list leaves a null list to the store's own check.
        private static int CountOf(IReadOnlyCollection<Guid>? ids) => ids?.Count ?? -1;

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
                case Fault.StartKeepsTheWalkStartOfALeftoverRow when summary is not null && _lastWalkFrom.TryGetValue(summary.RunId, out var leftover):
                    var restarted = await Start(summary, transaction);
                    if (restarted == WorkflowEnqueueResult.Ok)
                    {
                        _faultedWalkFromUntilAcceptedWrite[summary.RunId] = leftover;
                    }
                    return restarted;
                case Fault.ReplacesAnUnpairedSurrogate when summary is not null:
                    return await Start(WithEachText(summary, ThroughUtf8), transaction);
                case Fault.StartAcceptsABudgetHold when summary is { BudgetHold: not null }:
                    return await Start(summary with { BudgetHold = null }, transaction);
                case Fault.StartWritesTheRowClean when summary is not null:
                    var clean = await Start(summary, transaction);
                    if (clean == WorkflowEnqueueResult.Ok)
                    {
                        await WriteToMemoryAsync(summary, 1, null, now, cancellationToken);
                    }
                    return clean;
                case Fault.StartDropsAValue when summary is not null:
                    RunSummaryValues dropped = new()
                    {
                        RunId = summary.RunId, Segment = summary.Segment, Agent = summary.Agent, Version = default, Status = default, StartedAt = default,
                    };
                    return await Start(WithTheValueOf(summary, dropped, faultedValue!), transaction);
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

        public async ValueTask<IReadOnlyList<bool>> WriteRunSummariesAsync(
            IReadOnlyList<RunSummaryWrite> writes, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            switch (fault)
            {
                case Fault.AWriteOfNullWritesNothing when writes is null:
                    return [];
                case Fault.RejectsAnEmptyWrite when writes is { Count: 0 }:
                    throw new ArgumentException("A write of run summaries takes at least one write.", nameof(writes));
                case Fault.AnEmptyWriteRefreshesEveryRow when writes is { Count: 0 }:
                    foreach (var row in await CandidatesAsync(new(), cancellationToken))
                    {
                        await memory.SetAsideRunSummaryAsync(row.Summary.RunId, now, cancellationToken);
                    }
                    return [];
                case Fault.RejectsAWriteOfExactlyTheCap when writes is not null && writes.Count == Cap:
                    throw new ArgumentException($"A write of run summaries takes fewer than {Cap} writes.", nameof(writes));
                case Fault.SkipsAWriteOfExactlyTheCap when writes is not null && writes.Count == Cap:
                    RunSummaryArguments.RequireValidWrites(writes, memory.Bounds);
                    return [.. writes.Select(_ => true)];
                case Fault.IgnoresTheWriteCap:
                    var chunked = new List<bool>();
                    foreach (var chunk in writes.Chunk(Cap))
                    {
                        RunSummaryArguments.RequireValidWrites(chunk, memory.Bounds);
                        chunked.AddRange(await WriteEachAsync(chunk, now, cancellationToken));
                    }
                    return chunked;
                case Fault.SkipsANullWrite when writes is not null:
                    RunSummaryArguments.RequireValidWrites([.. writes.Where(write => write is not null)], memory.Bounds);
                    return await WriteEachAsync(writes, now, cancellationToken);
                case Fault.AcceptsTwoWritesOfOneRun when writes is not null:
                    foreach (var write in writes)
                    {
                        RunSummaryArguments.RequireValidWrites([write], memory.Bounds);
                    }
                    return await WriteEachAsync(writes, now, cancellationToken);
                case Fault.MisalignsTheWalkStartsOfABatch or Fault.MisalignsTheDueTimesOfABatch or Fault.MisalignsTheVersionsOfABatch
                    or Fault.MisalignsAValueOfABatch when writes is { Count: > 1 }:
                    RunSummaryArguments.RequireValidWrites(writes, memory.Bounds);
                    return await WriteEachAsync(
                        [.. writes.Select((write, i) => Misaligned(write, writes[(i + writes.Count - 1) % writes.Count]))], now, cancellationToken);
                case Fault.ReplacesAnUnpairedSurrogate when writes is not null:
                    writes = [.. writes.Select(write => write is { Summary: not null } ? write with { Summary = WithEachText(write.Summary, ThroughUtf8) } : write)];
                    break;
                case Fault.ChecksEachWriteAsItWrites when writes is not null:
                    var checkedSoFar = new List<bool>();
                    for (var i = 0; i < writes.Count; i++)
                    {
                        RunSummaryArguments.RequireValidWrites([.. writes.Take(i + 1)], memory.Bounds);
                        checkedSoFar.AddRange(await WriteEachAsync([writes[i]], now, cancellationToken));
                    }
                    return checkedSoFar;
            }
            ArgumentNullException.ThrowIfNull(writes);
            RunSummaryArguments.RequireValidWrites(writes, memory.Bounds);
            var written = await WriteEachAsync(writes, now, cancellationToken);
            return fault == Fault.ReturnsTheResultsInRunIdOrder
                ? [.. writes.Zip(written).OrderBy(pair => pair.First.Summary.RunId).Select(pair => pair.Second)]
                : written;
        }

        private RunSummaryWrite Misaligned(RunSummaryWrite write, RunSummaryWrite before) => fault switch
        {
            Fault.MisalignsTheWalkStartsOfABatch => write with { WalkFrom = before.WalkFrom },
            Fault.MisalignsTheDueTimesOfABatch => write with { DueAt = before.DueAt },
            Fault.MisalignsTheVersionsOfABatch => write with { Version = before.Version },
            _ => write with { Summary = WithTheValueOf(write.Summary, before.Summary, faultedValue!) },
        };

        private async ValueTask<List<bool>> WriteEachAsync(IReadOnlyList<RunSummaryWrite> writes, DateTimeOffset now, CancellationToken cancellationToken)
        {
            var written = new List<bool>();
            foreach (var write in writes)
            {
                var stopped = fault == Fault.StopsAtTheFirstRefusedWrite && written.Contains(false);
                written.Add(write is not null && !stopped
                    && await WriteOneAsync(write.Summary, write.Version, write.DueAt, now, write.WalkFrom, cancellationToken));
            }
            return written;
        }

        private async ValueTask<bool> WriteOneAsync(
            RunSummaryValues summary, long version, DateTimeOffset? dueAt, DateTimeOffset now, Guid? walkFrom, CancellationToken cancellationToken)
        {
            var before = (await CandidatesAsync(new(), cancellationToken)).FirstOrDefault(row => row.Summary.RunId == summary.RunId);
            if (fault == Fault.WriteKeepsAValue && before is not null)
            {
                summary = WithTheValueOf(summary, before.Summary, faultedValue!);
            }
            summary = (fault, summary.BudgetHold, before?.Summary.BudgetHold) switch
            {
                (Fault.DropsAHoldValue, { } hold, _) => summary with { BudgetHold = Dropped(hold, faultedValue!) },
                (Fault.KeepsAnOldHoldValue, { } hold, { } older) => summary with { BudgetHold = WithTheHoldValueOf(hold, older, faultedValue!) },
                (Fault.KeepsTheHoldOfAWriteWithoutOne, null, { } older) => summary with { BudgetHold = older },
                _ => summary,
            };
            summary = fault switch
            {
                Fault.WriteCutsTheLongestText => WithEachText(summary, text => text?.Length == memory.Bounds.MaxGovernanceTextLength ? text[..^1] : text),
                Fault.WriteReplacesNonAsciiText => WithEachText(summary, text => text is null ? null : new string([.. text.Select(c => char.IsAscii(c) ? c : '?')])),
                Fault.WriteReplacesASurrogatePair
                    => WithEachText(summary, text => text is null ? null : string.Concat(text.EnumerateRunes().Select(rune => rune.IsBmp ? rune.ToString() : "\uFFFD"))),
                _ => summary,
            };
            dueAt = fault switch
            {
                Fault.WriteStalesEveryRowFromItsRefresh => DateTimeOffset.MinValue,
                Fault.WriteKeepsTheLastDueTimeWhenGivenNone when dueAt is null && _lastDueAt.TryGetValue(summary.RunId, out var last) => last,
                _ => dueAt,
            };
            var leavesTheRowDirty = await DirtyVersionOfAsync(summary.RunId) > version;
            var earlierWalk = walkFrom is null ? null : _lastWalkFrom.GetValueOrDefault(summary.RunId);
            walkFrom = fault switch
            {
                Fault.KeepsAnEarlierWalkStart when earlierWalk is not null => earlierWalk,
                Fault.KeepsTheWalkStartOfACleanRow when earlierWalk is not null && before is not null && !IsDirty(summary.RunId) => earlierWalk,
                Fault.WriteDropsTheWalkStart => null,
                Fault.KeepsTheWalkStartOfAWriteThatLeavesTheRowDirty when leavesTheRowDirty => _lastWalkFrom.GetValueOrDefault(summary.RunId),
                Fault.WriteKeepsTheWalkStartWhenGivenNone when walkFrom is null && _lastWalkFrom.TryGetValue(summary.RunId, out var lastWalk) => lastWalk,
                _ => walkFrom,
            };
            var written = fault == Fault.StalesFromADueTimeBeforeTheWrite && dueAt < now
                ? await WriteStaleFromTheDueTimeAsync(summary, version, dueAt.Value, now, walkFrom, cancellationToken)
                : await WriteToMemoryAsync(summary, version, dueAt, now, cancellationToken, walkFrom);
            if (written)
            {
                _lastWalkFrom[summary.RunId] = walkFrom;
                _faultedWalkFromUntilAcceptedWrite.Remove(summary.RunId);
            }
            else if (fault == Fault.ARefusedWriteStoresTheWalkStart && before is not null)
            {
                _faultedWalkFromUntilAcceptedWrite[summary.RunId] = walkFrom;
            }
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
                    await WriteToMemoryAsync(before.Summary, clean, dueAt, now, cancellationToken, walkFrom);
                    await memory.SetAsideRunSummaryAsync(summary.RunId, before.RefreshedAt, cancellationToken);
                    break;
                case Fault.WriteLeavesTheRefreshTimeOfARowItLeavesDirty
                    when written && before is not null && await DirtyVersionOfAsync(summary.RunId) is { } dirty && dirty > version:
                    await memory.SetAsideRunSummaryAsync(summary.RunId, before.RefreshedAt, cancellationToken);
                    break;
                case Fault.AcceptsAStaleWrite when !written && await DirtyVersionOfAsync(summary.RunId) is { } current:
                    return await WriteToMemoryAsync(summary, current, dueAt, now, cancellationToken, walkFrom);
                case Fault.AcceptsAWriteAboveTheDirtyVersion when !written && await DirtyVersionOfAsync(summary.RunId) is { } below && version > below:
                    return await WriteToMemoryAsync(summary, below, dueAt, now, cancellationToken, walkFrom);
                case Fault.WriteCreatesAMissingRow when !written && await DirtyVersionOfAsync(summary.RunId) is null:
                    Keep(summary, now);
                    return true;
                case Fault.CleansTheRowOnEveryWrite when written && await DirtyVersionOfAsync(summary.RunId) is { } latest:
                    await WriteToMemoryAsync(summary, latest, dueAt, now, cancellationToken, walkFrom);
                    break;
            }
            return written;
        }

        public async ValueTask<IReadOnlyList<MemberRead>> ReadMembersAsync(IReadOnlyCollection<Guid> jobIds, CancellationToken cancellationToken = default)
        {
            switch (fault)
            {
                case Fault.AMembersByIdReadOfNullReadsNothing when jobIds is null:
                    return [];
                case Fault.RejectsAMembersByIdReadOfExactlyTheCap when CountOf(jobIds) == Cap:
                    throw new ArgumentException($"A read of members takes fewer than {Cap} ids.", nameof(jobIds));
                case Fault.IgnoresTheMembersByIdCap:
                case Fault.MembersByIdReadARepeatedIdTwice:
                    if (fault == Fault.MembersByIdReadARepeatedIdTwice)
                    {
                        RunSummaryArguments.MemberIds(jobIds, memory.Bounds);
                    }
                    var pieces = new List<MemberRead>();
                    foreach (var chunk in jobIds.Chunk(fault == Fault.IgnoresTheMembersByIdCap ? Cap : 1))
                    {
                        pieces.AddRange(await memory.ReadMembersAsync(chunk, cancellationToken));
                    }
                    return pieces;
                case Fault.MembersByIdReadOnlyTheFirstId:
                    jobIds = [.. jobIds.Take(1)];
                    break;
                case Fault.MembersByIdReadEveryMemberOfTheirWorkflows:
                    var everyMember = new HashSet<Guid>();
                    foreach (var named in await memory.ReadMembersAsync(jobIds, cancellationToken))
                    {
                        everyMember.UnionWith((await memory.GetWorkflowAsync(named.Job.WorkflowId!.Value, cancellationToken))!.Members.Select(job => job.JobId));
                    }
                    jobIds = everyMember;
                    break;
            }
            var read = await memory.ReadMembersAsync(jobIds, cancellationToken);
            switch (fault)
            {
                case Fault.MembersByIdKeepTheTags:
                    var tagged = new List<MemberRead>();
                    foreach (var member in read)
                    {
                        tagged.Add(member with { Job = member.Job with { Tags = (await memory.GetJobAsync(member.Job.JobId, cancellationToken))!.Tags } });
                    }
                    return tagged;
                case Fault.MembersByIdKeepTheOutputOnTheJob:
                    return [.. read.Select(member => member with { Job = member.Job with { Output = member.Output } })];
                case Fault.MembersByIdCarryTheOutputOfAFailedJob:
                    return [.. read.Select(member => _discardedOutputs.TryGetValue(member.Job.JobId, out var discarded) ? member with { Output = discarded } : member)];
                case Fault.MembersByIdDropTheOutput:
                    return [.. read.Select(member => member with { Output = null })];
                case Fault.MembersByIdTakeAJobOutsideAWorkflow:
                    var outside = read.ToList();
                    foreach (var id in jobIds.Distinct().Except(read.Select(member => member.Job.JobId)))
                    {
                        if (await memory.GetJobAsync(id, cancellationToken) is { } job)
                        {
                            outside.Add(new MemberRead(job with { Tags = JobTags.Empty, Output = null }, null));
                        }
                    }
                    return outside;
            }
            return read;
        }

        public async ValueTask<IReadOnlyList<RunMember>> ReadRunMembersAsync(IReadOnlyCollection<Guid> runIds, CancellationToken cancellationToken = default)
        {
            switch (fault)
            {
                case Fault.AMemberReadOfNullReadsNothing when runIds is null:
                    return [];
                case Fault.RejectsAMemberReadOfExactlyTheCap when CountOf(runIds) == Cap:
                    throw new ArgumentException($"A member read takes fewer than {Cap} ids.", nameof(runIds));
                case Fault.IgnoresTheMemberReadCap:
                case Fault.MembersReadARepeatedIdTwice:
                    if (fault == Fault.MembersReadARepeatedIdTwice)
                    {
                        RunSummaryArguments.ReadIds(runIds, memory.Bounds);
                    }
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
            if (fault is Fault.MembersCarryTheOutputOfAFailedMember or Fault.MembersByIdCarryTheOutputOfAFailedJob
                && outcome is not JobOutcome.Success && output is { } discarded)
            {
                _discardedOutputs[jobId] = discarded.ToArray();
            }
            return memory.ReportOutcomeAsync(jobId, workerId, attempt, outcome, now, failureDetail, addedTags, output, cancellationToken);
        }

        private static RunSummaryValues WithTheValueOf(RunSummaryValues summary, RunSummaryValues source, string value) => value switch
        {
            nameof(RunSummaryValues.Segment) => summary with { Segment = source.Segment },
            nameof(RunSummaryValues.Agent) => summary with { Agent = source.Agent },
            nameof(RunSummaryValues.Version) => summary with { Version = source.Version },
            nameof(RunSummaryValues.Principal) => summary with { Principal = source.Principal },
            nameof(RunSummaryValues.Subject) => summary with { Subject = source.Subject },
            nameof(RunSummaryValues.ParentRunId) => summary with { ParentRunId = source.ParentRunId },
            nameof(RunSummaryValues.Status) => summary with { Status = source.Status },
            nameof(RunSummaryValues.WaitReason) => summary with { WaitReason = source.WaitReason },
            nameof(RunSummaryValues.WaitingSince) => summary with { WaitingSince = source.WaitingSince },
            nameof(RunSummaryValues.Attention) => summary with { Attention = source.Attention },
            nameof(RunSummaryValues.FailureReason) => summary with { FailureReason = source.FailureReason },
            nameof(RunSummaryValues.NodeExecutions) => summary with { NodeExecutions = source.NodeExecutions },
            nameof(RunSummaryValues.StartedAt) => summary with { StartedAt = source.StartedAt },
            nameof(RunSummaryValues.EndedAt) => summary with { EndedAt = source.EndedAt },
            nameof(RunSummaryValues.BudgetHold) => summary with { BudgetHold = source.BudgetHold },
            _ => throw new ArgumentOutOfRangeException(nameof(value), value, "Add a case that takes this summary value from the source."),
        };

        private static RunSummaryBudgetHold WithTheHoldValueOf(RunSummaryBudgetHold hold, RunSummaryBudgetHold source, string value) => value switch
        {
            nameof(RunSummaryBudgetHold.Effect) => hold with { Effect = source.Effect },
            nameof(RunSummaryBudgetHold.ScopeKey) => hold with { ScopeKey = source.ScopeKey },
            nameof(RunSummaryBudgetHold.ScopeValue) => hold with { ScopeValue = source.ScopeValue },
            nameof(RunSummaryBudgetHold.Unit) => hold with { Unit = source.Unit },
            nameof(RunSummaryBudgetHold.Bound) => hold with { Bound = source.Bound },
            nameof(RunSummaryBudgetHold.Since) => hold with { Since = source.Since },
            _ => throw new ArgumentOutOfRangeException(nameof(value), value, "Add a case that takes this hold value from the source."),
        };

        // A store that drops a column reads it back as NULL: no hold for the effect, which says whether the row has one,
        // and a stand-in text, no bound, or the earliest instant for the others.
        private static RunSummaryBudgetHold? Dropped(RunSummaryBudgetHold hold, string value)
            => value == nameof(RunSummaryBudgetHold.Effect)
                ? null
                : WithTheHoldValueOf(hold, new() { Effect = "-", ScopeKey = "-", ScopeValue = "-", Unit = "-", Bound = null, Since = DateTimeOffset.MinValue }, value);

        private static RunSummaryValues WithEachText(RunSummaryValues summary, Func<string?, string?> change) => summary with
        {
            Agent = change(summary.Agent)!, Principal = change(summary.Principal), Subject = change(summary.Subject), FailureReason = change(summary.FailureReason),
        };

        // Encoding.UTF8 replaces an unpaired surrogate with U+FFFD.
        private static string? ThroughUtf8(string? text) => text is null ? null : Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(text));

        public async ValueTask MarkRunsDirtyAsync(IReadOnlyCollection<Guid> runIds, CancellationToken cancellationToken = default)
        {
            switch (fault)
            {
                case Fault.MarksARepeatedIdTwice:
                    RunSummaryArguments.MarkIds(runIds, memory.Bounds);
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
                case Fault.RejectsAMarkOfExactlyTheCap when CountOf(runIds) == Cap:
                    throw new ArgumentException($"A mark takes fewer than {Cap} ids.", nameof(runIds));
                case Fault.SkipsAMarkOfExactlyTheCap when CountOf(runIds) == Cap:
                    return;
                case Fault.MarkSkipsARowWrittenWithNoDueTime:
                    runIds = [.. runIds.Where(id => !_writtenWithNoDueTime.Contains(id))];
                    break;
            }
            await memory.MarkRunsDirtyAsync(runIds, cancellationToken);
            if (fault == Fault.MarkClearsTheWalkStart)
            {
                foreach (var id in runIds)
                {
                    _faultedWalkFromUntilAcceptedWrite[id] = null;
                }
            }
        }

        public async ValueTask MarkRunsStaleAsync(IReadOnlyCollection<Guid> runIds, CancellationToken cancellationToken = default)
        {
            switch (fault)
            {
                case Fault.StaleMarkMarksDirty:
                    await memory.MarkRunsDirtyAsync(runIds, cancellationToken);
                    return;
                case Fault.StaleMarkChangesNothing:
                    RunSummaryArguments.MarkIds(runIds, memory.Bounds);
                    return;
                case Fault.StaleMarkTakesOnlyItsFirstId:
                    await memory.MarkRunsStaleAsync([.. RunSummaryArguments.MarkIds(runIds, memory.Bounds).Take(1)], cancellationToken);
                    return;
                case Fault.IgnoresTheStaleMarkCap:
                    foreach (var chunk in runIds.Chunk(Cap))
                    {
                        await memory.MarkRunsStaleAsync(chunk, cancellationToken);
                    }
                    return;
                case Fault.RejectsAStaleMarkOfExactlyTheCap when CountOf(runIds) == Cap:
                    throw new ArgumentException($"A stale mark takes fewer than {Cap} ids.", nameof(runIds));
                case Fault.StaleMarkClearsTheWalkStart:
                    await memory.MarkRunsStaleAsync(runIds, cancellationToken);
                    foreach (var id in runIds)
                    {
                        _faultedWalkFromUntilAcceptedWrite[id] = null;
                    }
                    return;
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
                    await WriteToMemoryAsync(values, version, null, now, cancellationToken);
                    return kept;
                case Fault.SetAsideClearsTheWalkStart when indexed:
                    _faultedWalkFromUntilAcceptedWrite[runId] = null;
                    break;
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
                case Fault.ClaimAcceptsANullQuery when query is null:
                    query = new() { RefreshedBefore = DateTimeOffset.MaxValue, StaleBefore = DateTimeOffset.MinValue };
                    break;
                case Fault.ClaimAcceptsALimitOfZero:
                    query = query with { Limit = Math.Max(query.Limit, 1) };
                    break;
                case Fault.ClaimTakesANegativeLimitAsNoLimit when query.Limit < 0:
                    query = query with { Limit = int.MaxValue };
                    break;
                case Fault.ClaimMatchesTheAgentCaseInsensitively when query.Agents is { } named:
                    var agents = (await CandidatesAsync(new(), cancellationToken)).Select(row => row.Summary.Agent).Distinct();
                    query = query with { Agents = [.. agents.Where(agent => named.Contains(agent, StringComparer.OrdinalIgnoreCase))] };
                    break;
                case Fault.ClaimTakesNoAgentsAsEveryAgent when query.Agents is { Count: 0 }:
                    query = query with { Agents = null };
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
                        await WriteToMemoryAsync(values[row.RunId], row.Version, null, now, cancellationToken);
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
            var dirtyGroup = fault is Fault.DirtyClaimDropsTheWalkStart or Fault.StaleClaimDropsTheWalkStart
                ? memory.PeekDirtyRunSummaries(query with { StaleBefore = DateTimeOffset.MinValue, Limit = Cap }).Select(row => row.RunId).ToHashSet()
                : [];
            IReadOnlyList<DirtyRunSummary> claimedRows = [
                .. (await memory.ClaimDirtyRunSummariesAsync(query, now, cancellationToken)).Select(row => fault switch
                {
                    Fault.DirtyClaimDropsTheWalkStart when dirtyGroup.Contains(row.RunId) => row with { WalkFrom = null },
                    Fault.StaleClaimDropsTheWalkStart when !dirtyGroup.Contains(row.RunId) => row with { WalkFrom = null },
                    _ when _faultedWalkFromUntilAcceptedWrite.TryGetValue(row.RunId, out var walkFrom) => row with { WalkFrom = walkFrom },
                    _ => row,
                }),
            ];
            if (fault == Fault.ClaimClearsTheWalkStart)
            {
                foreach (var row in claimedRows)
                {
                    _faultedWalkFromUntilAcceptedWrite[row.RunId] = null;
                }
            }
            return claimedRows;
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
            query = fault == Fault.ListAcceptsANullQuery ? query ?? new() : query ?? throw new ArgumentNullException(nameof(query));
            var filter = query.Filter;
            switch (fault)
            {
                case Fault.AcceptsAPageSizeOfZero:
                    return await memory.ListRunSummariesAsync(query with { Limit = Math.Max(query.Limit, 1) }, cancellationToken);
                case Fault.ListTakesANegativeLimitAsNoLimit when query.Limit < 0:
                    return await memory.ListRunSummariesAsync(query with { Limit = int.MaxValue }, cancellationToken);
                case Fault.ListsOldestFirst:
                    var oldestFirst = (await CandidatesAsync(filter, cancellationToken))
                        .Where(row => query.After is not { } cursor || Compare(Cursor(row), cursor) > 0).ToList();
                    oldestFirst.Sort((x, y) => Compare(Cursor(x), Cursor(y)));
                    return [.. oldestFirst.Take(RunSummaryArguments.PageSize(query.Limit, memory.Bounds))];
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
                case Fault.FiltersOutHeldRows when filter.Status is not null:
                    return await ListInProcessAsync(query, filter, row => new(row.BudgetHold is not { Bound: not null }), cancellationToken);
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
                case Fault.CountAcceptsANullFilter:
                    filter ??= new();
                    break;
                case Fault.CountAcceptsALimitOfZero:
                    limit = Math.Max(limit, 1);
                    break;
                case Fault.CountTakesANegativeLimitAsNoLimit when limit < 0:
                case Fault.CountIgnoresItsLimit:
                case Fault.CountIgnoresItsLimitWithAnAttributeFilter when filter.Attributes.Count > 0:
                    limit = long.MaxValue;
                    break;
                case Fault.CountIgnoresTheFilter:
                    filter = new();
                    break;
                case Fault.CountOverflowsALimitAboveIntMax when ACastToIntReadsNothing(limit):
                    return 0;
                case Fault.CountLimitsBeforeTheAttributeFilter when filter.Attributes.Count > 0:
                    return (await ProbeTheAttributeRowsAsync(filter, limit, cancellationToken)).Count;
                case Fault.CountMatchesAnySegment when filter.Attributes.Count > 0:
                    return Math.Min(limit, (await MatchAnySegmentAsync(filter, cancellationToken)).Count);
                case Fault.ParentCountIgnoresTheAttributes when filter is { ParentRunId: not null, Attributes.Count: > 0 }:
                    filter = filter with { Attributes = [] };
                    break;
                case Fault.ParentCountMatchesTheFirstSegment when filter is { ParentRunId: not null, Attributes.Count: > 0 }:
                    return (await ReadTheChildrenAsync(filter, limit, firstSegment: true, limitFirst: false, cancellationToken)).Count;
                case Fault.ParentCountLimitsBeforeTheAttributeFilter when filter is { ParentRunId: not null, Attributes.Count: > 0 }:
                    return (await ReadTheChildrenAsync(filter, limit, firstSegment: false, limitFirst: true, cancellationToken)).Count;
            }
            if (Shadow.Count > 0 && IsEveryRow(filter))
            {
                return Math.Min(limit, (await CandidatesAsync(filter, cancellationToken)).Count);
            }
            return await memory.CountRunSummariesAsync(filter, limit, cancellationToken);
        }

        public async ValueTask<IReadOnlyList<RunSummaryGroupCount>> CountRunSummaryGroupsAsync(
            RunSummaryFilter filter, long limit, CancellationToken cancellationToken = default)
        {
            switch (fault)
            {
                case Fault.GroupCountAcceptsANullFilter:
                    filter ??= new();
                    break;
                case Fault.GroupCountIgnoresTheFilter:
                    filter = new();
                    break;
                case Fault.GroupCountTakesANegativeLimitAsNoLimit when limit < 0:
                case Fault.GroupCountIgnoresItsLimit:
                case Fault.GroupCountIgnoresItsLimitWithAnAttributeFilter when filter.Attributes.Count > 0:
                    limit = long.MaxValue;
                    break;
                case Fault.GroupCountAcceptsALimitOfZero:
                    limit = Math.Max(limit, 1);
                    break;
                case Fault.GroupCountOverflowsALimitAboveIntMax when ACastToIntReadsNothing(limit):
                    return [];
                case Fault.GroupCountLimitsBeforeTheAttributeFilter when filter.Attributes.Count > 0:
                    return GroupsOf(await ProbeTheAttributeRowsAsync(filter, limit, cancellationToken));
                case Fault.GroupCountMatchesAnySegment when filter.Attributes.Count > 0:
                    return GroupsOf((await MatchAnySegmentAsync(filter, cancellationToken)).Take((int)Math.Min(limit, int.MaxValue)));
                case Fault.ParentGroupCountIgnoresTheAttributes when filter is { ParentRunId: not null, Attributes.Count: > 0 }:
                    filter = filter with { Attributes = [] };
                    break;
                case Fault.ParentGroupCountMatchesTheFirstSegment when filter is { ParentRunId: not null, Attributes.Count: > 0 }:
                    return GroupsOf(await ReadTheChildrenAsync(filter, limit, firstSegment: true, limitFirst: false, cancellationToken));
                case Fault.ParentGroupCountLimitsBeforeTheAttributeFilter when filter is { ParentRunId: not null, Attributes.Count: > 0 }:
                    return GroupsOf(await ReadTheChildrenAsync(filter, limit, firstSegment: false, limitFirst: true, cancellationToken));
            }
            var groups = await memory.CountRunSummaryGroupsAsync(filter, limit, cancellationToken);
            return fault switch
            {
                Fault.GroupCountMergesTheWaitReasons => Merge(groups, group => group with { WaitReason = null }),
                Fault.GroupCountMergesAttention => Merge(groups, group => group with { Attention = false }),
                Fault.GroupCountMergesTheStatuses => Merge(groups, group => group with { Status = 0 }),
                Fault.GroupCountReturnsAZeroGroupWhenNothingMatches when groups.Count == 0 => [new RunSummaryGroupCount(0, null, false, 0)],
                Fault.CountsHeldRowsApart => [.. GroupsOf((await CandidatesAsync(filter, cancellationToken)).Select(row => row.Summary)
                    .Select(row => row.BudgetHold is null ? row : row with { WaitReason = row.WaitReason + 100 }))],
                _ => groups,
            };

            static RunSummaryGroupCount[] Merge(IEnumerable<RunSummaryGroupCount> groups, Func<RunSummaryGroupCount, RunSummaryGroupCount> key)
                => [.. groups.GroupBy(group => key(group with { Count = 0 })).Select(merged => merged.Key with { Count = merged.Sum(group => group.Count) })];
        }

        // A cast that keeps the low 32 bits turns long.MaxValue into -1, and a take of a negative count reads nothing.
        private static bool ACastToIntReadsNothing(long limit) => limit > int.MaxValue && unchecked((int)limit) < 1;

        private static RunSummaryGroupCount[] GroupsOf(IEnumerable<RunSummaryValues> rows)
            => [.. rows.GroupBy(row => (row.Status, row.WaitReason, row.Attention))
                .Select(group => new RunSummaryGroupCount(group.Key.Status, group.Key.WaitReason, group.Key.Attention, group.LongCount()))];

        /// <summary>
        /// Reads an attribute filter the way a SQL store drives it, but limits too early: it takes the first
        /// attribute's run index rows in index order up to <paramref name="limit"/>, and only then probes the row whose
        /// current segment each names, so an index row of an earlier segment uses up the limit and counts nothing.
        /// </summary>
        private async ValueTask<List<RunSummaryValues>> ProbeTheAttributeRowsAsync(RunSummaryFilter filter, long limit, CancellationToken cancellationToken)
        {
            var bySegment = (await CandidatesAsync(filter with { Attributes = [] }, cancellationToken)).ToDictionary(row => row.Summary.Segment, row => row.Summary);
            var driver = filter.Attributes.First();
            var matched = new List<RunSummaryValues>();
            foreach (var workflowId in await memory.FindRunsAsync(driver.Key, driver.Value, null, (int)Math.Min(limit, Cap), cancellationToken))
            {
                if (bySegment.TryGetValue(workflowId, out var row) && filter.Attributes.All((await memory.GetRunAttributesAsync(workflowId, cancellationToken)).Contains))
                {
                    matched.Add(row);
                }
            }
            return matched;
        }

        private async ValueTask<List<RunSummaryValues>> ReadTheChildrenAsync(
            RunSummaryFilter filter, long limit, bool firstSegment, bool limitFirst, CancellationToken cancellationToken)
        {
            var children = await CandidatesAsync(filter with { Attributes = [] }, cancellationToken);
            children.Sort((x, y) => Compare(Cursor(y), Cursor(x)));
            var take = (int)Math.Min(limit, int.MaxValue);
            var matched = new List<RunSummaryValues>();
            foreach (var row in limitFirst ? children.Take(take) : children)
            {
                var segment = firstSegment ? row.Summary.RunId : row.Summary.Segment;
                if (filter.Attributes.All((await memory.GetRunAttributesAsync(segment, cancellationToken)).Contains))
                {
                    matched.Add(row.Summary);
                }
            }
            return [.. matched.Take(take)];
        }

        private async ValueTask<List<RunSummaryValues>> MatchAnySegmentAsync(RunSummaryFilter filter, CancellationToken cancellationToken)
        {
            var matched = new List<RunSummaryValues>();
            foreach (var row in await CandidatesAsync(filter with { Attributes = [] }, cancellationToken))
            {
                foreach (var segment in await memory.FindRunsAsync(RunAttribute.RunKey, row.Summary.RunId.ToString("D"), null, Cap, cancellationToken))
                {
                    if (filter.Attributes.All((await memory.GetRunAttributesAsync(segment, cancellationToken)).Contains))
                    {
                        matched.Add(row.Summary);
                        break;
                    }
                }
            }
            return matched;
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
            RunSummaryValues summary, long version, DateTimeOffset dueAt, DateTimeOffset now, Guid? walkFrom, CancellationToken cancellationToken)
        {
            var written = await WriteToMemoryAsync(summary, version, dueAt, dueAt, cancellationToken, walkFrom);
            if (written)
            {
                await memory.SetAsideRunSummaryAsync(summary.RunId, now, cancellationToken);
            }
            return written;
        }

        private ValueTask<bool> RestampStaleRowAsync(RunSummaryValues summary, long version, DateTimeOffset now, CancellationToken cancellationToken)
            => WriteToMemoryAsync(summary, version, now, now, cancellationToken);

        private async ValueTask<bool> WriteToMemoryAsync(
            RunSummaryValues summary, long version, DateTimeOffset? dueAt, DateTimeOffset now, CancellationToken cancellationToken, Guid? walkFrom = null)
            => (await memory.WriteRunSummariesAsync([new RunSummaryWrite(summary, version, dueAt, walkFrom)], now, cancellationToken))[0];

        private async ValueTask<long?> VersionOfACleanRowWithAStaleInstantAsync(Guid runId)
            => IsDirty(runId) ? null : await DirtyVersionOfAsync(runId);

        private bool IsDirty(Guid runId)
            => memory.PeekDirtyRunSummaries(new() { RefreshedBefore = DateTimeOffset.MaxValue, StaleBefore = DateTimeOffset.MinValue, Limit = Cap })
                .Any(row => row.RunId == runId);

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
