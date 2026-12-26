using System.Data.Common;

namespace BackWave.Storage;

/// <summary>
/// An optional store capability (detected at runtime as <c>store is IRunIndexStore</c>, like
/// <see cref="IStateBlobStore"/>) that indexes runs by key/value attribute, so a scope-wide operator
/// action can find every run in a scope. BackWave Agents starts every run through
/// <see cref="StartRunAsync"/> and finds runs with <see cref="FindRunsAsync"/>.
/// <para>
/// An index row is <c>(key, value, workflow id)</c>. A run's rows are written in the same transaction as
/// the workflow they point at, for example by <see cref="StartRunAsync"/> with the run's workflow, root
/// member, and initial state blob, and are deleted only with that workflow. A store that implements this
/// interface also implements <see cref="IStateBlobStore"/>.
/// </para>
/// </summary>
/// <remarks>
/// Like every Agents store interface, this interface can change in a minor release of BackWave. A custom store
/// that implements it can need changes when you upgrade.
/// </remarks>
public interface IRunIndexStore
{
    /// <summary>
    /// Creates <paramref name="workflow"/>, stores <paramref name="state"/> under
    /// <paramref name="stateAddress"/> in it, writes its <paramref name="attributes"/> as index rows,
    /// creates its <paramref name="budgets"/>, and writes its <paramref name="summary"/> row, all in one
    /// transaction. When the workflow is rejected, nothing is written: no workflow, no blob, no index row, no
    /// budget, and no summary row.
    /// </summary>
    /// <param name="workflow">The new workflow with its root members. Must not be an append.</param>
    /// <param name="now">The enqueue instant of the workflow's members.</param>
    /// <param name="stateAddress">The initial state blob's address. Exactly 32 bytes.</param>
    /// <param name="state">The initial state blob. At most <see cref="StoreBounds.MaxStateBlobBytes"/> bytes.</param>
    /// <param name="attributes">
    /// The index rows of the run. A key may repeat with different values; an exact duplicate row is written once.
    /// </param>
    /// <param name="budgets">
    /// Optional. The run's own budgets, each naming <paramref name="workflow"/> and created with consumed 0, so a
    /// run with a budget has its row from its start (see <see cref="IBudgetStore"/>). A store that does not
    /// implement <see cref="IBudgetStore"/> rejects a collection that is not empty.
    /// </param>
    /// <param name="summary">
    /// Optional. The run's summary row (see <see cref="IAgentRunSummaryStore"/>), written dirty, so a refresher reads
    /// the run and the run lists from its start. The new row is at dirty version 1 and clean version 0, its refresh time
    /// is <paramref name="now"/>, and it has no walk start and no stale instant until a write sets them. Its <see cref="RunSummaryValues.RunId"/> and
    /// <see cref="RunSummaryValues.Segment"/> are the id of <paramref name="workflow"/>. A row the run id already has,
    /// which a retention sweep of a store version that kept no summaries can leave behind, is replaced: the start
    /// writes its values and versions as for a new row. A store that does not implement
    /// <see cref="IAgentRunSummaryStore"/> rejects a summary that is not null.
    /// </param>
    /// <param name="transaction">
    /// Optional. When supplied, everything commits or rolls back with the caller's transaction, and the
    /// result is provisional: <see cref="WorkflowEnqueueResult.Ok"/> means the run is written only if the
    /// transaction commits. A store whose <see cref="IJobStore.SupportsTransactionalEnqueue"/> is
    /// <c>false</c> rejects a non-null transaction.
    /// </param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>
    /// <see cref="WorkflowEnqueueResult.Ok"/> when everything was written, else the reason the workflow was
    /// rejected, for example <see cref="WorkflowEnqueueResult.DuplicateWorkflow"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="workflow"/> or <paramref name="attributes"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="workflow"/> is an append, <paramref name="stateAddress"/> is not 32 bytes,
    /// <paramref name="attributes"/> holds a null, a budget's terms are not valid (see <see cref="NewBudget"/>),
    /// a budget names another workflow, two budgets have one key, <paramref name="summary"/> names another run or
    /// segment, has a <see cref="RunSummaryValues.BudgetHold"/>, or is not valid (see
    /// <see cref="RunSummaryValues.Validate"/>), or <paramref name="transaction"/> is not a
    /// transaction of this store. Nothing is written.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// A <paramref name="transaction"/> was supplied to a store that does not support transactional writes,
    /// <paramref name="budgets"/> is not empty and the store does not keep budgets, or <paramref name="summary"/> is
    /// not null and the store does not keep run summaries.
    /// </exception>
    /// <exception cref="StateBlobTooLargeException">
    /// <paramref name="state"/> is larger than <see cref="StoreBounds.MaxStateBlobBytes"/>. Nothing is written.
    /// </exception>
    ValueTask<WorkflowEnqueueResult> StartRunAsync(
        WorkflowDefinition workflow, DateTimeOffset now, ReadOnlyMemory<byte> stateAddress, ReadOnlyMemory<byte> state,
        IReadOnlyCollection<RunAttribute> attributes, IReadOnlyCollection<NewBudget>? budgets = null, RunSummaryValues? summary = null,
        DbTransaction? transaction = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads one page of the workflows indexed under <paramref name="key"/> = <paramref name="value"/>, in a
    /// total order on the workflow id that the store defines and keeps the same across pages. It is the
    /// store's native sort order of the id, which need not be <see cref="Guid.CompareTo(Guid)"/>. A page
    /// shorter than <paramref name="limit"/>, after the clamp, is the last, so paging from null to a short or
    /// empty page returns every indexed workflow once. Keys and values match ordinally and case-sensitively.
    /// </summary>
    /// <param name="key">The attribute key.</param>
    /// <param name="value">The attribute value.</param>
    /// <param name="after">
    /// The last workflow id of the previous page, or null for the first page. The page holds only ids after
    /// it in the store's order, never <paramref name="after"/> itself.
    /// </param>
    /// <param name="limit">
    /// The largest page to return, at least 1. A larger value than <see cref="StoreBounds.MaxMonitorPageSize"/>
    /// is clamped down to it.
    /// </param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>
    /// Up to <paramref name="limit"/> workflow ids after <paramref name="after"/>, fewer only when no more follow;
    /// empty past the last.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="limit"/> is less than 1.</exception>
    ValueTask<IReadOnlyList<Guid>> FindRunsAsync(
        string key, string value, Guid? after, int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the index rows of <paramref name="workflowId"/>, in ascending ordinal order of key and then value,
    /// each once. A workflow with no rows, one that does not exist, and one that was purged read as empty.
    /// </summary>
    /// <param name="workflowId">The workflow.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The workflow's rows; empty when it has none.</returns>
    ValueTask<IReadOnlyList<RunAttribute>> GetRunAttributesAsync(Guid workflowId, CancellationToken cancellationToken = default);
}

/// <summary>One index row of a run: a key and a value, both compared ordinally and case-sensitively.</summary>
public sealed record RunAttribute
{
    /// <summary>
    /// The key of the row that names the run a workflow belongs to. Its value is the run id in <c>"D"</c>
    /// format. A run whose work spans several workflows has this row on each of them.
    /// </summary>
    public const string RunKey = "$run";

    /// <summary>The longest key a store accepts, in characters.</summary>
    public const int MaxKeyLength = 64;

    /// <summary>The longest value a store accepts, in characters.</summary>
    public const int MaxValueLength = 128;

    /// <summary>Creates a row.</summary>
    /// <param name="key">1 to <see cref="MaxKeyLength"/> characters.</param>
    /// <param name="value">1 to <see cref="MaxValueLength"/> characters.</param>
    /// <exception cref="ArgumentException">The key or the value is empty or too long.</exception>
    public RunAttribute(string key, string value)
    {
        Key = Require(key, MaxKeyLength, nameof(key));
        Value = Require(value, MaxValueLength, nameof(value));
    }

    /// <summary>The attribute key.</summary>
    public string Key { get; }

    /// <summary>The attribute value.</summary>
    public string Value { get; }

    private static string Require(string text, int maxLength, string name)
        => string.IsNullOrEmpty(text) || text.Length > maxLength
            ? throw new ArgumentException($"A run attribute {name} must be 1 to {maxLength} characters; got {text?.Length ?? 0}.", name)
            : text;
}
