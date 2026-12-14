using System.Data.Common;

namespace BackWave.Storage.InMemory;

public sealed partial class InMemoryJobStore : IBudgetStore
{
    /// <inheritdoc/>
    public ValueTask<BudgetReserveResult> ReserveAsync(
        BudgetReservation reservation, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    /// <inheritdoc/>
    public ValueTask<BudgetCloseResult> SettleAsync(
        Guid reservationId, long? actual, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    /// <inheritdoc/>
    public ValueTask<BudgetCloseResult> ReleaseAsync(Guid reservationId, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    /// <inheritdoc/>
    public ValueTask<int> ReclaimAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    /// <inheritdoc/>
    public ValueTask<BudgetSetResult> SetBudgetAsync(
        NewBudget budget, NewJob? job, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<BudgetRow>> GetBudgetsAsync(IReadOnlyCollection<string> budgetKeys, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();
}
