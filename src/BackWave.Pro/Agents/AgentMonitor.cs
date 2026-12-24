using System.Text.Json;
using BackWave.Jobs;
using BackWave.Monitor;
using BackWave.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace BackWave.Pro.Agents;

/// <summary>
/// The reads of BackWave Agents for an operator's console: a filtered list and counts of runs, an agent's definition,
/// the budgets a run draws on, the slots of a run with what each one decided, and the states a slot received and
/// committed. It only reads. Every read first asks its gate in <see cref="AgentsBuilder.Controls"/>, before it reads
/// the store: <see cref="AgentControlGates.AuthorizeViewRuns"/> for runs, a definition, budgets, and slots, and
/// <see cref="AgentControlGates.AuthorizeViewRunState"/> for states. A read whose gate is not set is denied. Get it
/// with <c>monitor.Agents(services)</c>, or from DI after <c>UseAgents</c>.
/// </summary>
public sealed class AgentMonitor
{
    /// <summary>The most runs <see cref="CountRunsAsync"/> counts. When more runs match, the count is <see cref="MaxCount"/> and reports <see cref="AgentRunCount.AtLeast"/>.</summary>
    public const int MaxCount = 10_000;

    /// <summary>
    /// The most matching runs <see cref="CountRunsByStatusAsync"/> reads. When more match, every count it gives reports
    /// <see cref="AgentRunCount.AtLeast"/>.
    /// </summary>
    public const int MaxRunsCountedByStatus = 100_000;

    private readonly IJobStore _store;
    private readonly AgentCatalog _catalog;
    private readonly TimeProvider _clock;

    internal AgentMonitor(IJobStore store, AgentCatalog catalog, TimeProvider clock)
    {
        _store = AgentCatalog.HasCapabilities(store) ? store : throw AgentCatalog.MissingCapability(store);
        _catalog = catalog;
        _clock = clock;
    }

    /// <summary>
    /// Reads one page of the runs that match <see cref="AgentRunListQuery.Filter"/>, newest first: by start time
    /// descending, then by run id descending. Run ids compare in the store's own order. On SQL Server and Oracle they
    /// compare as their native id types, so runs that started at the same instant can come in an order other than the
    /// one <see cref="Guid.CompareTo(Guid)"/> gives.
    /// <para>
    /// The list reads each run's summary row, which a refresher on every host keeps in step with the run. The
    /// refresher makes a pass every 2 seconds. A change shows at the first pass more than 3 seconds after the run's
    /// previous refresh, on any host, so within about 5 seconds while the refresher keeps up. One pass on a host reads
    /// at most 500 runs in all: the changed runs first, the oldest refresh first, then the stale runs. A run's start
    /// counts as its first refresh. A delay or a deadline that passes shows once the slot that goes on from it starts.
    /// A host that stops cleanly writes its last notes to the refresher as it stops.
    /// </para>
    /// <para>
    /// A run is stale when it had a slot due or running at its last refresh, and 5 minutes have passed since the later
    /// of that refresh and the slot's due time. Some changes show only once the run is stale: a change on a host that
    /// died before it noted the change, a change by a node of an earlier BackWave version during a rolling deploy,
    /// which notes none, a change on a host that already holds 100,000 notes it has not written, and the dead letter of a node
    /// that runs out of attempts when the lease of a host that died expires. A run that waits
    /// with no due time, for example for a signal or a child run with no deadline, is never stale, so it
    /// costs the refresher nothing while it waits. Every host also reconciles the summaries when it starts and then
    /// once an hour, and notes each run that has a slot in its current segment that ended after the run's last
    /// refresh and before the reconcile started. So a change of that kind that ends a slot shows within about an
    /// hour, also when the run is not stale.
    /// A late refresh reads only the runs whose <see cref="AgentRunSummary.EndedAt"/> is null.
    /// </para>
    /// <para>
    /// A run without a summary row gets a placeholder row: every run of a Postgres store when the upgrade adds the
    /// summaries, and, through the hourly reconcile, a run that a node of an earlier version started. Until the
    /// refresher reads the run, its placeholder lists it as <see cref="AgentRunStatus.Running"/> with
    /// <see cref="AgentRunSummary.Version"/> 0, no principal, subject, or node executions,
    /// <see cref="AgentRunSummary.StartedAt"/> set to when its newest segment was created, and
    /// <see cref="AgentRunSummary.RefreshedAt"/> set to <see cref="DateTimeOffset.MinValue"/>. The refresher reads the
    /// placeholders before newer changes, so after an upgrade newer changes lag until it has read them. Only a host that
    /// registers the run's agent reads the run, so the placeholder of a run whose agent no host registers stays until
    /// the retention sweep deletes the run.
    /// </para>
    /// <para>
    /// <see cref="IAgentClient.GetRunAsync"/> always reads the run as it is now. The filter applies before the limit,
    /// so a filter on a tenant's attribute returns full pages of that tenant's runs.
    /// </para>
    /// <para>
    /// In a test on <c>BackWaveHarness</c>, which runs no hosted service, the harness makes one refresher pass at the
    /// end of each <c>RunDueAsync</c> and <c>AdvanceAsync</c> call, and the 3 seconds are virtual time. Advance 4
    /// seconds or more after a change before you assert the list.
    /// </para>
    /// </summary>
    /// <param name="query">The filter, the position, and the page size, or null for the first 50 runs of every run.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>
    /// The page. Paging from a null <see cref="AgentRunListQuery.After"/> with each page's <see cref="AgentRunPage.Next"/>
    /// until it is null lists each matching run once.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <see cref="AgentRunListQuery.Limit"/> is less than 1, or more than the store's <see cref="StoreBounds.MaxMonitorPageSize"/>.
    /// </exception>
    /// <exception cref="ArgumentException">The filter's <see cref="AgentRunFilter.Agent"/> holds the NUL character (U+0000).</exception>
    /// <exception cref="UnauthorizedAccessException">
    /// The <see cref="AgentControlGates.AuthorizeViewRuns"/> gate denied the request, which it sees as an
    /// <see cref="AgentOperatorRequest.ListRuns"/> with the filter, or the gate is not set.
    /// </exception>
    /// <example>
    /// <code>
    /// var monitor = services.GetRequiredService&lt;AgentMonitor&gt;();
    /// var query = new AgentRunListQuery { Filter = new AgentRunFilter { NeedsAttention = true } };
    /// var page = await monitor.ListRunsAsync(query);
    /// while (true)
    /// {
    ///     foreach (var run in page.Runs)
    ///     {
    ///         Console.WriteLine($"{run.RunId} {run.Agent} {run.Status} {run.Wait?.Reason} {run.FailureReason}");
    ///     }
    ///     if (page.Next is not { } next)
    ///     {
    ///         break;
    ///     }
    ///     page = await monitor.ListRunsAsync(query with { After = next });
    /// }
    /// </code>
    /// </example>
    public async ValueTask<AgentRunPage> ListRunsAsync(AgentRunListQuery? query = null, CancellationToken cancellationToken = default)
    {
        query ??= new AgentRunListQuery();
        if (query.Limit < 1 || query.Limit > _store.Bounds.MaxMonitorPageSize)
        {
            throw new ArgumentOutOfRangeException(
                nameof(query), query.Limit, $"The page limit is from 1 to the store's MaxMonitorPageSize, {_store.Bounds.MaxMonitorPageSize}.");
        }
        var filter = query.Filter ?? new AgentRunFilter();
        await _catalog.Controls.AuthorizeAsync(new AgentOperatorRequest.ListRuns(filter), cancellationToken).ConfigureAwait(false);
        var summaries = (IAgentRunSummaryStore)_store;
        var storeFilter = AgentRunSummaries.Filter(filter);
        var rows = await summaries.ListRunSummariesAsync(
            new RunSummaryQuery
            {
                Filter = storeFilter,
                After = query.After is { } after ? new RunSummaryCursor(after.StartedAt, after.RunId) : null,
                Limit = query.Limit + 1,
            },
            cancellationToken).ConfigureAwait(false);
        var runs = rows.Take(query.Limit).Select(AgentRunSummaries.View).ToList();
        if (runs.Count < query.Limit)
        {
            return new AgentRunPage(runs, null);
        }
        var next = new AgentRunCursor(runs[^1].StartedAt, runs[^1].RunId);
        var storeReadOnePastThePage = query.Limit < _store.Bounds.MaxMonitorPageSize;
        var more = storeReadOnePastThePage
            ? rows.Count > query.Limit
            : await AnyRunAfterAsync(summaries, storeFilter, next, cancellationToken).ConfigureAwait(false);
        return new AgentRunPage(runs, more ? next : null);
    }

    private static async ValueTask<bool> AnyRunAfterAsync(
        IAgentRunSummaryStore summaries, RunSummaryFilter filter, AgentRunCursor cursor, CancellationToken cancellationToken)
        => (await summaries.ListRunSummariesAsync(
            new RunSummaryQuery { Filter = filter, After = new RunSummaryCursor(cursor.StartedAt, cursor.RunId), Limit = 1 },
            cancellationToken).ConfigureAwait(false)).Count > 0;

    /// <summary>
    /// Counts the runs that match <paramref name="filter"/>, up to <see cref="MaxCount"/>. It counts the same summary
    /// rows <see cref="ListRunsAsync"/> lists, so it lags the runs as the list does.
    /// </summary>
    /// <param name="filter">The runs to count, or null for every run.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>
    /// The count. When more than <see cref="MaxCount"/> runs match, <see cref="AgentRunCount.Count"/> is
    /// <see cref="MaxCount"/> and <see cref="AgentRunCount.AtLeast"/> is true.
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="filter"/>'s <see cref="AgentRunFilter.Agent"/> holds the NUL character (U+0000).</exception>
    /// <exception cref="UnauthorizedAccessException">
    /// The <see cref="AgentControlGates.AuthorizeViewRuns"/> gate denied the request, which it sees as an
    /// <see cref="AgentOperatorRequest.ListRuns"/> with the filter, or the gate is not set.
    /// </exception>
    /// <example>
    /// <code>
    /// var waiting = await monitor.CountRunsAsync(new AgentRunFilter { Status = AgentRunStatus.Waiting });
    /// Console.WriteLine(waiting.AtLeast ? $"{waiting.Count}+ waiting" : $"{waiting.Count} waiting");
    /// </code>
    /// </example>
    public async ValueTask<AgentRunCount> CountRunsAsync(AgentRunFilter? filter = null, CancellationToken cancellationToken = default)
    {
        filter ??= new AgentRunFilter();
        await _catalog.Controls.AuthorizeAsync(new AgentOperatorRequest.ListRuns(filter), cancellationToken).ConfigureAwait(false);
        var counted = await ((IAgentRunSummaryStore)_store).CountRunSummariesAsync(AgentRunSummaries.Filter(filter), MaxCount + 1, cancellationToken)
            .ConfigureAwait(false);
        return counted > MaxCount ? new AgentRunCount(MaxCount, AtLeast: true) : new AgentRunCount(counted, AtLeast: false);
    }

    /// <summary>
    /// Counts the runs that match <paramref name="filter"/> by status and by wait reason, and the runs among them that
    /// need a person, in one read of the store. A count of more than <see cref="MaxCount"/> runs is <see cref="MaxCount"/> and
    /// reports <see cref="AgentRunCount.AtLeast"/>, as <see cref="CountRunsAsync"/> does, so a runs list can show every tab's
    /// count from one call. It counts the same summary rows <see cref="ListRunsAsync"/> lists, so it lags the runs as
    /// the list does.
    /// <para>
    /// The read stops after <see cref="MaxRunsCountedByStatus"/> matching runs, so its cost does not grow past that many rows.
    /// When more runs match, it counts only some of them, in no set order, and every count reports
    /// <see cref="AgentRunCount.AtLeast"/>, even a count below <see cref="MaxCount"/> or of 0. Narrow the filter, for
    /// example by agent or by an attribute, for exact counts.
    /// </para>
    /// </summary>
    /// <param name="filter">
    /// The runs to count, or null for every run. A filter that sets <see cref="AgentRunFilter.Status"/>,
    /// <see cref="AgentRunFilter.WaitReason"/>, or <see cref="AgentRunFilter.NeedsAttention"/> counts only the runs that
    /// match it too, so the other groups count 0.
    /// </param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>
    /// The counts. <see cref="AgentRunCounts.ByStatus"/> and <see cref="AgentRunCounts.ByWaitReason"/> hold every value
    /// of their enum as a key.
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="filter"/>'s <see cref="AgentRunFilter.Agent"/> holds the NUL character (U+0000).</exception>
    /// <exception cref="UnauthorizedAccessException">
    /// The <see cref="AgentControlGates.AuthorizeViewRuns"/> gate denied the request, which it sees as an
    /// <see cref="AgentOperatorRequest.ListRuns"/> with the filter, or the gate is not set.
    /// </exception>
    /// <example>
    /// <code>
    /// var monitor = services.GetRequiredService&lt;AgentMonitor&gt;();
    /// var counts = await monitor.CountRunsByStatusAsync(new AgentRunFilter { Agent = "triage" });
    /// string Text(AgentRunCount count) => count.AtLeast ? $"{count.Count}+" : $"{count.Count}";
    /// Console.WriteLine($"needs attention {Text(counts.NeedsAttention)} of {Text(counts.All)}");
    /// Console.WriteLine($"running {Text(counts.ByStatus[AgentRunStatus.Running])}, failed {Text(counts.ByStatus[AgentRunStatus.Failed])}");
    /// Console.WriteLine($"waiting for an approval {Text(counts.ByWaitReason[AgentWaitReason.Approval])}");
    /// </code>
    /// </example>
    public async ValueTask<AgentRunCounts> CountRunsByStatusAsync(AgentRunFilter? filter = null, CancellationToken cancellationToken = default)
    {
        filter ??= new AgentRunFilter();
        await _catalog.Controls.AuthorizeAsync(new AgentOperatorRequest.ListRuns(filter), cancellationToken).ConfigureAwait(false);
        var groups = await ((IAgentRunSummaryStore)_store).CountRunSummaryGroupsAsync(
            AgentRunSummaries.Filter(filter), MaxRunsCountedByStatus + 1, cancellationToken).ConfigureAwait(false);
        return AgentRunSummaries.Counts(groups, MaxCount, MaxRunsCountedByStatus);
    }

    /// <summary>Reads the definition of an agent as this host registers it: its version, its nodes, its capabilities, and its limits.</summary>
    /// <param name="agent">The agent's name, as <see cref="AgentRun.Agent"/> shows it.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The definition, or null when this host registers no agent with that name.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="agent"/> is null.</exception>
    /// <exception cref="UnauthorizedAccessException">The <see cref="AgentControlGates.AuthorizeViewRuns"/> gate denied the request, or is not set.</exception>
    /// <example>
    /// <code>
    /// var monitor = services.GetRequiredService&lt;AgentMonitor&gt;();
    /// var definition = await monitor.GetDefinitionAsync(run.Agent);
    /// </code>
    /// </example>
    public async ValueTask<AgentDefinitionView?> GetDefinitionAsync(string agent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        await _catalog.Controls.AuthorizeAsync(new AgentOperatorRequest.ViewDefinition(agent), cancellationToken).ConfigureAwait(false);
        if (_catalog.FindOrDefault(agent) is not { Definition: var definition, Limits: var limits })
        {
            return null;
        }
        return new AgentDefinitionView
        {
            Name = definition.Name,
            Version = definition.Version,
            StartNode = definition.StartNode,
            Nodes = definition.NodeNames,
            Capabilities = definition.Capabilities,
            MaxNodeExecutions = limits.MaxNodeExecutions,
            MaxDuration = limits.MaxDuration,
            NodesPerSegment = limits.NodesPerSegment,
        };
    }

    /// <summary>
    /// Reads every budget that a spend of the run draws on: the run's own, that of each run above a child run, and
    /// each budget the host sets whose scope matches the run, in each unit the host's effects spend or a budget
    /// counts. A budget that no spend has created yet is left out.
    /// </summary>
    /// <param name="runId">The run.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>
    /// The budgets, by unit, then the run's own, the runs above it from its parent up, the agent's, the scope
    /// attributes' by key, and the global one; empty when none exists. Null when no agent run has this id.
    /// </returns>
    /// <exception cref="UnauthorizedAccessException">The <see cref="AgentControlGates.AuthorizeViewRuns"/> gate denied the request, or is not set.</exception>
    /// <exception cref="InvalidOperationException">This host does not register the run's agent with <c>UseAgents</c>.</exception>
    /// <example>
    /// <code>
    /// foreach (var budget in await monitor.GetRunBudgetsAsync(runId) ?? [])
    /// {
    ///     Console.WriteLine($"{budget.Scope.Key}={budget.Scope.Value} {budget.Consumed}/{budget.Limit} {budget.Unit}");
    /// }
    /// </code>
    /// </example>
    public async ValueTask<IReadOnlyList<AgentBudgetView>?> GetRunBudgetsAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        await _catalog.Controls.AuthorizeAsync(new AgentOperatorRequest.ViewBudgets(runId), cancellationToken).ConfigureAwait(false);
        var segment = await RunSegments.CurrentAsync(_store, runId, cancellationToken).ConfigureAwait(false);
        if (await _store.GetWorkflowAsync(segment, cancellationToken).ConfigureAwait(false) is not { } graph
            || AgentRuns.Root(graph) is not (_, { } seed)
            || seed.RunId != runId)
        {
            return null;
        }
        return await BudgetsAsync(seed, segment, cancellationToken).ConfigureAwait(false);
    }

    internal async ValueTask<IReadOnlyList<AgentBudgetView>> ReadRunBudgetsAsync(AgentRunRead.Projected read, CancellationToken cancellationToken)
    {
        await _catalog.Controls.AuthorizeAsync(new AgentOperatorRequest.ViewBudgets(read.RunId), cancellationToken).ConfigureAwait(false);
        var current = read.Graph.Kept[^1];
        return await BudgetsAsync(current.Seed, current.Segment, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The governed step a budget holds <paramref name="read"/>'s run at: its effect, the budget that holds it, and the
    /// bound the effect asks that budget to reserve. Null when no budget holds the run. Ask
    /// <see cref="ReadRunBudgetsAsync"/> first: this read names a budget and an amount, under the same gate.
    /// </summary>
    internal BudgetHold? BudgetHoldOf(AgentRunRead.Projected read)
    {
        if (read.Run.Wait?.Reason != AgentWaitReason.BudgetExhausted)
        {
            return null;
        }
        var (kept, held) = read.Graph.Kept.SelectMany(segment => segment.Slots.Select(slot => (segment, slot)))
            .LastOrDefault(pair => pair.slot.Output is SlotOutput.Paused { Reason: HoldReason.BudgetExhausted });
        var parent = held?.Payload.Parent is { } parentId ? read.Graph.Slots.GetValueOrDefault(parentId) : null;
        if (held is not { Output: SlotOutput.Paused paused }
            || AgentSlots.WorkOf(held, parent, null, kept.Seed, StartNodeOf(kept.Seed)) is not SlotWork.Govern govern
            || _catalog.Governance.Find(govern.Effect) is not { Spend: { } spend } registration)
        {
            return null;
        }
        var agent = _catalog.Find(kept.Seed.Definition);
        var line = BudgetRules.Draws(kept.Seed, kept.Segment, spend.Unit, agent.RunBudgets, _catalog.Governance.Budgets, [.. kept.Seed.Chain.Select(above => above.RunId)])
            .FirstOrDefault(line => BudgetRules.HoldId(line.Terms.BudgetKey) == paused.ControlId);
        var bound = registration.Parse(govern.Parameters, agent) is EffectParse.Parsed parsed ? spend.BoundOf(parsed.Effect).Bound : null;
        return line is null ? null : new BudgetHold(govern.Effect, line.Scope, spend.Unit, bound);
    }

    private async ValueTask<IReadOnlyList<AgentBudgetView>> BudgetsAsync(AgentSeed seed, Guid segment, CancellationToken cancellationToken)
    {
        var agent = _catalog.Find(seed.Definition);
        var governance = _catalog.Governance;
        var ancestors = seed.Chain.Select(above => above.RunId).ToList();
        var lines = governance.Units
            .Concat(agent.RunBudgets.Select(b => b.Unit))
            .Concat(governance.Budgets.Select(b => b.Unit))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .SelectMany(unit => BudgetRules.Draws(seed, segment, unit, agent.RunBudgets, governance.Budgets, ancestors))
            .ToList();
        var rows = (await ((IBudgetStore)_store).GetBudgetsAsync([.. lines.Select(l => l.Terms.BudgetKey)], cancellationToken).ConfigureAwait(false))
            .ToDictionary(row => row.BudgetKey, StringComparer.Ordinal);
        var budgets = new List<AgentBudgetView>(rows.Count);
        foreach (var line in lines)
        {
            if (rows.TryGetValue(line.Terms.BudgetKey, out var row))
            {
                budgets.Add(new AgentBudgetView
                {
                    Scope = line.Scope, Unit = row.Unit, Mode = row.Mode, Limit = row.Limit, Consumed = row.Consumed, Reserved = row.Reserved,
                });
            }
        }
        return budgets;
    }

    /// <summary>
    /// Reads one page of the slots of one segment of a run, in the order the run appended them: each slot's kind,
    /// node, status, timing, and what it committed. A store that reads a page of job histories in one call also fills
    /// when each slot was queued and started, with one more read per page. A slot is listed once something decides
    /// what it does: a slot whose parent has not ended, or a rerun whose execution has not ended, is not listed yet.
    /// The list ends before the first such slot, also when the run appended slots after it, so a later read that
    /// starts after the last slot it saw never skips one. A page that ends there has no <see cref="AgentSlotPage.Next"/>:
    /// read again after its last slot later to see what comes next.
    /// </summary>
    /// <param name="runId">The run.</param>
    /// <param name="query">The segment and the page, or null for the first page of the segment the run goes on in now.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The page, or null when no agent run has this id, or when the store keeps no such segment of the run.</returns>
    /// <exception cref="UnauthorizedAccessException">The <see cref="AgentControlGates.AuthorizeViewRuns"/> gate denied the request, or is not set.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="AgentSlotQuery.Limit"/> is less than 1.</exception>
    /// <exception cref="ArgumentException"><see cref="AgentSlotQuery.After"/> names no slot of the segment.</exception>
    /// <exception cref="InvalidOperationException">This host does not register the run's agent with <c>UseAgents</c>.</exception>
    /// <example>
    /// <code>
    /// var page = await monitor.ListSlotsAsync(runId);
    /// while (page is not null)
    /// {
    ///     foreach (var slot in page.Slots)
    ///     {
    ///         Console.WriteLine($"{slot.Kind} {slot.Node ?? slot.Effect} {slot.Status} {slot.Decision}");
    ///     }
    ///     page = page.Next is { } next ? await monitor.ListSlotsAsync(runId, new AgentSlotQuery { Segment = page.Segment, After = next }) : null;
    /// }
    /// </code>
    /// </example>
    public async ValueTask<AgentSlotPage?> ListSlotsAsync(Guid runId, AgentSlotQuery? query = null, CancellationToken cancellationToken = default)
    {
        query ??= new AgentSlotQuery();
        if (query.Limit < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(query), query.Limit, "The page limit is at least 1.");
        }
        await _catalog.Controls.AuthorizeAsync(new AgentOperatorRequest.ViewSlots(runId), cancellationToken).ConfigureAwait(false);
        var segments = await RunSegments.OfAsync(_store, runId, cancellationToken).ConfigureAwait(false);
        var segment = query.Segment ?? segments[^1];
        if (!segments.Contains(segment)
            || await RunSegments.ReadSegmentAsync(_store, segment, cancellationToken).ConfigureAwait(false) is not { } read
            || read.Seed.RunId != runId)
        {
            return null;
        }
        var views = SlotsOf(read);
        var from = 0;
        if (query.After is { } after)
        {
            from = 1 + views.Select(v => v.ExecutionId).ToList().IndexOf(after);
            if (from == 0 && read.Slots.Any(slot => slot.Job.JobId == after))
            {
                from = views.Count;
            }
            else if (from == 0)
            {
                throw new ArgumentException($"Segment {segment} of run {runId} lists no slot {after} to read after.", nameof(query));
            }
        }
        var slots = await WithTimingAsync([.. views.Skip(from).Take(Math.Min(query.Limit, _store.Bounds.MaxMonitorPageSize))], cancellationToken)
            .ConfigureAwait(false);
        return new AgentSlotPage
        {
            Segment = segment,
            Slots = slots,
            Next = from + slots.Count < views.Count ? slots[^1].ExecutionId : null,
        };
    }

    internal async ValueTask<AgentRunRead?> ReadRunAsync(Guid runId, CancellationToken cancellationToken)
    {
        await _catalog.Controls.AuthorizeAsync(new AgentOperatorRequest.ViewSlots(runId), cancellationToken).ConfigureAwait(false);
        if (await RunSegments.ReadAsync(_store, runId, cancellationToken).ConfigureAwait(false) is not { } graph || graph.Seed.RunId != runId)
        {
            return null;
        }
        if (_catalog.FindOrDefault(graph.Seed.Definition) is null)
        {
            return new AgentRunRead.Unregistered(runId, graph.Seed.Definition, ScopeAttributes.FromSeed(graph.Seed.Attributes));
        }
        var (run, state, stateSlot) = await AgentClient.ProjectWithoutStateAsync(_store, _clock, _catalog, runId, graph, cancellationToken)
            .ConfigureAwait(false);
        return new AgentRunRead.Projected(run, [.. graph.Kept.SelectMany(SlotsOf)], graph, state, stateSlot);
    }

    internal async ValueTask<JsonElement> ReadRunStateAsync(AgentRunRead.Projected read, CancellationToken cancellationToken)
    {
        await _catalog.Controls.AuthorizeAsync(new AgentOperatorRequest.ViewSlotStates(read.RunId, read.StateSlot), cancellationToken).ConfigureAwait(false);
        return await AgentClient.StateAsync(_store, read.Graph.Seed, read.Graph.Current, read.State, cancellationToken).ConfigureAwait(false);
    }

    internal async ValueTask<(Guid RunId, IReadOnlyList<KeyValuePair<string, string>> Attributes)?> SegmentOfAsync(
        Guid workflowId, CancellationToken cancellationToken)
    {
        if (_store is not IRunIndexStore index)
        {
            return null;
        }
        var rows = await index.GetRunAttributesAsync(workflowId, cancellationToken).ConfigureAwait(false);
        return rows.FirstOrDefault(row => row.Key == ReservedKeys.Run) is { } run && Guid.TryParse(run.Value, out var runId)
            ? (runId, [.. rows.Where(row => !row.Key.StartsWith('$')).Select(row => KeyValuePair.Create(row.Key, row.Value))])
            : null;
    }

    internal async ValueTask<IReadOnlyList<AgentSlotView>> WithTimingAsync(IReadOnlyList<AgentSlotView> slots, CancellationToken cancellationToken)
        => WithTiming(slots, await HistoriesAsync([.. slots.Select(slot => slot.ExecutionId)], cancellationToken).ConfigureAwait(false));

    internal static IReadOnlyList<AgentSlotView> WithTiming(
        IReadOnlyList<AgentSlotView> slots, IReadOnlyDictionary<Guid, IReadOnlyList<JobTransition>> histories)
        => histories.Count == 0 ? slots : [.. slots.Select(slot => AgentSlots.Timed(slot, histories.GetValueOrDefault(slot.ExecutionId)))];

    internal bool ReadsHistories => _store is IJobHistoryBatchStore;

    internal async ValueTask<IReadOnlyDictionary<Guid, IReadOnlyList<JobTransition>>> HistoriesAsync(
        IReadOnlyList<Guid> executionIds, CancellationToken cancellationToken)
    {
        if (_store is not IJobHistoryBatchStore batch || executionIds.Count == 0)
        {
            return new Dictionary<Guid, IReadOnlyList<JobTransition>>();
        }
        var all = new Dictionary<Guid, IReadOnlyList<JobTransition>>(executionIds.Count);
        foreach (var page in executionIds.Distinct().Chunk(_store.Bounds.MaxMonitorPageSize))
        {
            foreach (var (id, history) in await batch.GetJobHistoriesAsync(page, cancellationToken).ConfigureAwait(false))
            {
                all[id] = history;
            }
        }
        return all;
    }

    /// <summary>
    /// Reads the states one slot of a run received and committed, as JSON. A state holds whatever the agent's nodes
    /// keep in it, so this read has its own gate.
    /// </summary>
    /// <param name="runId">The run.</param>
    /// <param name="executionId">The slot, as <see cref="AgentSlotView.ExecutionId"/> shows it.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The states, or null when no slot of this run has the id.</returns>
    /// <exception cref="UnauthorizedAccessException">The <see cref="AgentControlGates.AuthorizeViewRunState"/> gate denied the request, or is not set.</exception>
    /// <exception cref="AgentStateIntegrityException">A stored state does not match its address: the store returned other bytes than the run wrote.</exception>
    /// <exception cref="InvalidOperationException">
    /// This host does not register the run's agent with <c>UseAgents</c>, or the store keeps no state at an address the slot names.
    /// </exception>
    /// <example>
    /// <code>
    /// if (await monitor.GetSlotStatesAsync(runId, slot.ExecutionId) is { Input: { } input, Output: { } output })
    /// {
    ///     Console.WriteLine($"{input} -> {output}");
    /// }
    /// </code>
    /// </example>
    public async ValueTask<AgentSlotStates?> GetSlotStatesAsync(Guid runId, Guid executionId, CancellationToken cancellationToken = default)
    {
        await _catalog.Controls.AuthorizeAsync(new AgentOperatorRequest.ViewSlotStates(runId, executionId), cancellationToken).ConfigureAwait(false);
        return await SlotStatesAsync(runId, executionId, new Dictionary<Guid, RunSlot>(), cancellationToken).ConfigureAwait(false);
    }

    internal async ValueTask<AgentSlotStates?> ReadSlotStatesAsync(AgentRunRead.Projected read, Guid executionId, CancellationToken cancellationToken)
    {
        await _catalog.Controls.AuthorizeAsync(new AgentOperatorRequest.ViewSlotStates(read.RunId, executionId), cancellationToken).ConfigureAwait(false);
        return await SlotStatesAsync(read.RunId, executionId, read.Graph.Slots, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<AgentSlotStates?> SlotStatesAsync(
        Guid runId, Guid executionId, IReadOnlyDictionary<Guid, RunSlot> slots, CancellationToken cancellationToken)
    {
        if ((slots.TryGetValue(executionId, out var known) ? known.Job : await _store.GetJobAsync(executionId, cancellationToken).ConfigureAwait(false))
                is not { WireName: AgentSlot.WireName, WorkflowId: { } segment } job
            || JsonSerializer.Deserialize(AgentSlot.RawSeed(job.Payload), AgentJson.Default.AgentSeed) is not { } seed
            || seed.RunId != runId)
        {
            return null;
        }
        var startNode = StartNodeOf(seed);
        var blobs = (IStateBlobStore)_store;
        var slot = known ?? await SlotAsync(job, cancellationToken).ConfigureAwait(false);
        var continued = slot.Continued ?? (slot.Payload.Continues is { } address
            ? await AgentSlotRunner.ReadOutputAtAsync(blobs, seed, segment, address, cancellationToken).ConfigureAwait(false)
            : null);
        var parent = slot.Payload.Parent is { } parentId
            ? slots.GetValueOrDefault(parentId) ?? (await _store.GetJobAsync(parentId, cancellationToken).ConfigureAwait(false) is { } parentJob
                ? await SlotAsync(parentJob, cancellationToken).ConfigureAwait(false)
                : null)
            : null;
        var rerunOf = slot.Payload.Reruns is [.., var of]
            ? (slots.GetValueOrDefault(of)?.Job ?? await _store.GetJobAsync(of, cancellationToken).ConfigureAwait(false))?.State
            : null;
        if (AgentSlots.WorkOf(slot with { Continued = continued }, parent, rerunOf, seed, startNode) is not { } work)
        {
            return new AgentSlotStates(null, null);
        }
        return new AgentSlotStates(
            await StateAsync(AgentSlots.InputOf(work, slot.Output)).ConfigureAwait(false),
            await StateAsync(AgentSlots.OutputOf(slot.Output)).ConfigureAwait(false));

        async ValueTask<JsonElement?> StateAsync(StateAddress? at)
        {
            if (at is not { } address)
            {
                return null;
            }
            using var document = JsonDocument.Parse(await AgentSlotRunner.ReadStateAsync(blobs, seed, segment, address, cancellationToken).ConfigureAwait(false));
            return document.RootElement.Clone();
        }
    }

    private string StartNodeOf(AgentSeed seed) => _catalog.Find(seed.Definition).Definition.StartNode;

    private IReadOnlyList<AgentSlotView> SlotsOf(SegmentSlots read) => AgentSlots.List(read.Segment, read.Slots, read.Seed, StartNodeOf(read.Seed));

    private async ValueTask<RunSlot> SlotAsync(JobRecord job, CancellationToken cancellationToken)
        => new(
            job,
            JsonSerializer.Deserialize(job.Payload.Span, AgentJson.Default.AgentSlot)!,
            await AgentSlotRunner.ReadOutputAsync(_store, job, cancellationToken).ConfigureAwait(false));
}

/// <summary>The governed step a budget holds a run at: effect <paramref name="Effect"/> asks the budget of <paramref name="Scope"/> in <paramref name="Unit"/> to reserve <paramref name="Bound"/>, null when its parameters no longer parse.</summary>
internal sealed record BudgetHold(string Effect, AgentBudgetScope Scope, string Unit, long? Bound);

internal abstract record AgentRunRead(Guid RunId, string Agent, ScopeAttributes Attributes)
{
    internal sealed record Projected(AgentRun Run, IReadOnlyList<AgentSlotView> Slots, RunGraph Graph, StateAddress State, Guid StateSlot)
        : AgentRunRead(Run.RunId, Run.Agent, Run.Attributes);

    internal sealed record Unregistered(Guid RunId, string Agent, ScopeAttributes Attributes) : AgentRunRead(RunId, Agent, Attributes);
}

/// <summary>An agent as this host registers it, as <see cref="AgentMonitor.GetDefinitionAsync"/> reads it.</summary>
public sealed record AgentDefinitionView
{
    /// <summary>The agent's stable name.</summary>
    public required string Name { get; init; }

    /// <summary>The definition version every new run records.</summary>
    public required int Version { get; init; }

    /// <summary>The node a new run starts at.</summary>
    public required string StartNode { get; init; }

    /// <summary>Every node's name, sorted ordinally.</summary>
    public required IReadOnlyList<string> Nodes { get; init; }

    /// <summary>The capabilities the agent declares, sorted: the most its runs may use.</summary>
    public required IReadOnlyList<string> Capabilities { get; init; }

    /// <summary>The most node executions a run may start, or null for no limit.</summary>
    public int? MaxNodeExecutions { get; init; }

    /// <summary>How long a run may go on from its start, or null for no limit.</summary>
    public TimeSpan? MaxDuration { get; init; }

    /// <summary>How many node executions a run makes in one segment before it rolls over into a new one.</summary>
    public required int NodesPerSegment { get; init; }
}

/// <summary>One budget a run draws on, as <see cref="AgentMonitor.GetRunBudgetsAsync"/> reads it.</summary>
public sealed record AgentBudgetView
{
    /// <summary>
    /// Where the budget applies: <see cref="AgentBudgetScope.Run"/> for the run's own or a run above it,
    /// <see cref="AgentBudgetScope.Definition"/>, <see cref="AgentBudgetScope.Attribute"/>, or
    /// <see cref="AgentBudgetScope.Global"/>. A budget the host sets for each value of a key shows as the attribute
    /// with the run's value.
    /// </summary>
    public required AgentBudgetScope Scope { get; init; }

    /// <summary>What it counts.</summary>
    public required string Unit { get; init; }

    /// <summary>Hard, which denies a spend past its limit, or Soft, which only counts.</summary>
    public required BudgetMode Mode { get; init; }

    /// <summary>The most it may spend, or null for a Soft budget that only counts.</summary>
    public long? Limit { get; init; }

    /// <summary>What settled spends charged it.</summary>
    public required long Consumed { get; init; }

    /// <summary>The bounds that effects in flight hold on it.</summary>
    public required long Reserved { get; init; }
}

/// <summary>Gets the <see cref="AgentMonitor"/> of a monitor.</summary>
public static class AgentMonitorExtensions
{
    /// <summary>
    /// The agent reads over this monitor's store, with the gates <c>UseAgents</c> set and the clock the host registers
    /// as its <see cref="TimeProvider"/>, or the system clock when it registers none.
    /// </summary>
    /// <param name="monitor">The monitor.</param>
    /// <param name="services">The service provider that <c>UseAgents</c> registered into.</param>
    /// <returns>The agent monitor.</returns>
    /// <exception cref="InvalidOperationException">
    /// <c>UseAgents</c> did not register into <paramref name="services"/>, or the monitor's store lacks a capability BackWave
    /// Agents needs: state blobs, the run index, the signal inbox, controls, the governance audit trail, budgets, or run
    /// continuation.
    /// </exception>
    /// <example>
    /// <code>
    /// var agents = app.Services.GetRequiredService&lt;BackWaveMonitor&gt;().Agents(app.Services);
    /// var page = await agents.ListSlotsAsync(runId);
    /// </code>
    /// </example>
    public static AgentMonitor Agents(this BackWaveMonitor monitor, IServiceProvider services)
        => new(monitor.Store, services.GetRequiredService<AgentCatalog>(), services.GetService<TimeProvider>() ?? TimeProvider.System);
}
