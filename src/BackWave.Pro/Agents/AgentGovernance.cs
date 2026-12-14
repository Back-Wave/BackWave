using BackWave.Storage;

namespace BackWave.Pro.Agents;

/// <summary>A read of the governance audit trail through <see cref="AgentOperator.ListGovernanceRecordsAsync"/>.</summary>
public sealed record AgentGovernanceQuery
{
    /// <summary>The last sequence of the previous page, or 0 for the first page.</summary>
    public long After { get; init; }

    /// <summary>The largest page, at least 1. Defaults to 100.</summary>
    public int Limit { get; init; } = 100;

    /// <summary>Only the records of this run, or null.</summary>
    public Guid? RunId { get; init; }

    /// <summary>Only the records of this kind, or null.</summary>
    public GovernanceRecordKind? Kind { get; init; }

    /// <summary>Only the records of runs that started with every one of these scope attributes.</summary>
    public ScopeAttributes Attributes { get; init; } = ScopeAttributes.Empty;
}

/// <summary>
/// What <see cref="AgentControlGates.AuthorizeViewGovernance"/> lets one read see: every record, or only the
/// records of runs with some scope attributes, and the protected detail or not.
/// </summary>
public sealed record GovernanceAccess
{
    private GovernanceAccess(ScopeAttributes filter) => Filter = filter;

    /// <summary>Every record, the records that name no run included, without the detail.</summary>
    public static GovernanceAccess Everything { get; } = new(ScopeAttributes.Empty);

    /// <summary>Only the records of runs that started with every one of <paramref name="attributes"/>, without the detail.</summary>
    /// <param name="attributes">At least one scope attribute, for example <c>tenant=acme</c>.</param>
    /// <returns>The access.</returns>
    /// <exception cref="ArgumentException"><paramref name="attributes"/> is empty. Use <see cref="Everything"/> to see every record.</exception>
    public static GovernanceAccess Only(ScopeAttributes attributes)
    {
        ArgumentNullException.ThrowIfNull(attributes);
        return attributes.Count > 0
            ? new(attributes)
            : throw new ArgumentException("A filtered access names at least one scope attribute. Use GovernanceAccess.Everything to see every record.", nameof(attributes));
    }

    /// <summary>The scope attributes every record's run must have; empty for every record.</summary>
    public ScopeAttributes Filter { get; }

    /// <summary>
    /// Whether the read sees each record's protected <see cref="GovernanceRecord.Detail"/>: parameters, policy
    /// traces, and free-text reasons. False by default, which returns the detail as null.
    /// </summary>
    public bool ViewSensitiveData { get; init; }
}

/// <summary>The governance records BackWave Agents writes, as pure functions of committed data.</summary>
internal static class AgentGovernance
{
    /// <summary>The records <see cref="AgentCleanup"/> deletes in one store call.</summary>
    public const int PurgeBatch = 500;

    /// <summary>
    /// The <see cref="GovernanceRecordKind.RunStarted"/> record of <paramref name="seed"/>'s run, with the run's
    /// index rows as its audit attributes. Its id comes from the run alone, so every write of it is one record.
    /// </summary>
    public static GovernanceRecord RunStarted(AgentSeed seed) => new()
    {
        RecordId = GovernanceRecordIds.Derive(seed.RunId, GovernanceRecordKind.RunStarted, 0),
        Kind = GovernanceRecordKind.RunStarted,
        RunId = seed.RunId,
        SegmentId = seed.RunId,
        ActorKind = GovernanceActorKind.Application,
        Actor = seed.Principal,
        Subject = seed.Subject,
        Agent = seed.Agent,
        DefinitionVersion = seed.Version,
        Deployment = seed.Deployment,
        ControlEpoch = seed.StartEpoch,
        RunAttributes = AgentRuns.IndexRows(seed),
    };

    /// <summary>
    /// Records <see cref="GovernanceRecordKind.OutcomeUnknown"/> for every open dispatch whose execution no
    /// attempt runs again: its job is gone or ended.
    /// </summary>
    /// <returns>How many it recorded.</returns>
    public static ValueTask<int> SweepOpenDispatchesAsync(IJobStore store, DateTimeOffset now, CancellationToken cancellationToken)
        => throw new NotSupportedException("The governance sweep is not supported yet.");

    /// <summary>Deletes every record past <paramref name="retention"/> at <paramref name="now"/> that no hold keeps, a batch at a time.</summary>
    public static async ValueTask<int> PurgeAsync(IGovernanceAuditStore audit, DateTimeOffset now, TimeSpan retention, CancellationToken cancellationToken)
    {
        var cutoff = now - retention;
        var total = 0;
        int purged;
        do
        {
            purged = await audit.PurgeGovernanceRecordsAsync(cutoff, PurgeBatch, cancellationToken).ConfigureAwait(false);
            total += purged;
        }
        while (purged > 0);
        return total;
    }
}
