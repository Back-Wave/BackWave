using BackWave.Storage;

namespace BackWave.Tests;

public sealed class BudgetReserveResultTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData(GovernanceWriteResult.Recorded, null)]
    [InlineData(GovernanceWriteResult.AlreadyRecorded, typeof(BudgetReserveResult.AlreadyReserved))]
    [InlineData(GovernanceWriteResult.AttemptNotLive, typeof(BudgetReserveResult.AttemptNotLive))]
    [InlineData(GovernanceWriteResult.EpochMoved, typeof(BudgetReserveResult.EpochMoved))]
    [InlineData(GovernanceWriteResult.ApprovalUsed, typeof(BudgetReserveResult.ApprovalUsed))]
    public void AReservation_GoesOnOnlyWhenItsDecisionWouldBeRecorded(GovernanceWriteResult? decided, Type? refusal)
        => Assert.Equal(refusal, BudgetReserveResult.RefusalOf(decided)?.GetType());

    [Fact]
    public void ADecisionWriteResultAReservationDoesNotKnow_Throws_AndNeverReserves()
        => Assert.Throws<InvalidOperationException>(() => BudgetReserveResult.RefusalOf((GovernanceWriteResult)int.MaxValue));
}
