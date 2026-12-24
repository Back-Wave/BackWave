using System.Text.Json;
using BackWave.Dashboard;
using BackWave.Monitor;
using BackWave.Pro.Agents;
using BackWave.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace BackWave.Pro.Dashboard;

internal static class AgentRunLoader
{
    private const int StepWindow = 200;

    private const int HeldCap = 200;

    private const int ChildPage = 50;

    private const string SegmentClosed = "This execution is in a segment the run rolled over from, so a rerun is refused.";

    private const string StateDenied = "Hidden: AuthorizeViewRunState denies state reads for this run.";

    private const string BudgetsDenied
        = "Hidden: AuthorizeViewRuns denies you the budgets of this run, so the page shows no budget meter and cannot set a budget.";

    private const int AuditPage = 100;

    private static readonly ControlVerb[] Verbs = [ControlVerb.Disable, ControlVerb.Quarantine, ControlVerb.Drain, ControlVerb.Cancel];

    public static async Task<Dictionary<string, object?>?> LoadAsync(DashboardPageContext context)
        => await ModelAsync(context).ConfigureAwait(false) is { } model
            ? new Dictionary<string, object?> { ["Model"] = model }
            : null;

    public static async Task<AgentRunPageModel?> ModelAsync(DashboardPageContext context)
    {
        if (!Guid.TryParse(context.RouteValues["id"], out var runId))
        {
            return null;
        }
        var http = context.Http;
        var services = http.RequestServices;
        var agents = services.GetRequiredService<BackWaveAgentsDashboardOptions>();
        if (await agents.AuthorizeViewAgents(http).ConfigureAwait(false) is not { } access
            || services.GetService<AgentMonitor>() is not { } monitor
            || services.GetService<AgentOperator>() is not { } @operator)
        {
            return null;
        }
        var ct = http.RequestAborted;
        var view = await @operator.AskAsync(new AgentOperatorRequest.ViewSlots(runId), ct).ConfigureAwait(false);
        if (!view.Allows)
        {
            return new AgentRunPageModel.Denied(context.BasePath, runId, view.Gate, !view.Set);
        }
        AgentRunRead? read;
        try
        {
            read = await monitor.ReadRunAsync(runId, ct).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException)
        {
            return new AgentRunPageModel.Denied(context.BasePath, runId, view.Gate, Unset: false);
        }
        if (read is null || !AgentRunVisibility.Allows(access, read.Attributes))
        {
            return null;
        }
        return read is AgentRunRead.Projected projected
            ? await new Load(context, agents, access, monitor, @operator, projected).BuildAsync().ConfigureAwait(false)
            : new AgentRunPageModel.Unregistered(context.BasePath, runId, read.Agent);
    }

    private sealed class Load
    {
        private readonly DashboardPageContext _context;
        private readonly BackWaveAgentsDashboardOptions _agents;
        private readonly AgentMonitor _monitor;
        private readonly AgentOperator _operator;
        private readonly AgentRunRead.Projected _read;
        private readonly AgentRun _run;
        private readonly IReadOnlyList<AgentSlotView> _slots;
        private readonly AgentRunReach _reach;
        private readonly AgentRunButtons _buttons;
        private readonly bool _sensitive;
        private readonly bool _ended;
        private readonly Guid _currentSegment;
        private readonly CancellationToken _ct;
        private AgentRunQuery _query;

        public Load(
            DashboardPageContext context, BackWaveAgentsDashboardOptions agents, AgentViewAccess access, AgentMonitor monitor, AgentOperator @operator,
            AgentRunRead.Projected read)
        {
            _context = context;
            _agents = agents;
            _monitor = monitor;
            _operator = @operator;
            _read = read;
            _run = read.Run;
            _slots = read.Slots;
            _reach = AgentRunReach.Of(access, _run.RunId, _slots);
            _ct = context.Http.RequestAborted;
            var request = context.Http.Request.Query;
            _query = AgentRunQuery.Parse(key => request[key] is [{ } value] ? value : null);
            _sensitive = context.Actions.CanViewSensitiveData && context.Options.SensitiveDataExposureEnabled;
            _ended = _run.Status is AgentRunStatus.Completed or AgentRunStatus.Failed or AgentRunStatus.Cancelled or AgentRunStatus.Drained;
            _currentSegment = _run.Segments is [.., var last] ? last : _run.RunId;
            _buttons = new AgentRunButtons(
                context.Http, agents, @operator, context.Options.ResolveActor(context.Http), AgentRunQuery.RunPath(context.BasePath, _run.RunId));
        }

        private HttpContext Http => _context.Http;

        private Guid RunId => _run.RunId;

        public async Task<AgentRunPageModel> BuildAsync()
        {
            var now = (Http.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
            var graph = await GraphAsync().ConfigureAwait(false);
            if (_query.Node is { } node && !graph.Nodes.Any(n => n.Key == node) && !(node is GraphKey.Node { Name: var name } && graph.NotVisited.Contains(name)))
            {
                _query = _query with { Node = null };
            }
            var budgets = await BudgetsAsync().ConfigureAwait(false);
            var governance = await _agents.AuthorizeViewAgentGovernance(Http).ConfigureAwait(false);
            if (_query.Tab == AgentRunTab.Audit && governance is null)
            {
                _query = _query with { Tab = AgentRunTab.Execution, After = 0 };
            }

            var explain = await _operator.AskAsync(new AgentOperatorRequest.Explain(RunId), _ct).ConfigureAwait(false);
            var held = _run.Wait?.Reason is AgentWaitReason.Quarantined or AgentWaitReason.Paused;
            var (decision, controls) = explain.Allows && (held || _query.Tab == AgentRunTab.Controls)
                ? await ExplainAsync().ConfigureAwait(false)
                : (null, null);
            var hold = AgentRunText.HoldMatch(_run, decision, controls, _slots);

            var header = new List<ActionButton>();
            if (!_ended)
            {
                var scopes = ScopeOffers.For(_run, execution: null, _reach);
                foreach (var verb in Verbs)
                {
                    header.Add(await _buttons.ApplyAsync(
                        $"ag-dlg-run-{AgentRunButtons.Route(verb)}", verb, verb == ControlVerb.Cancel ? "Cancel run" : verb.ToString(), scopes, RunId, _ct)
                        .ConfigureAwait(false));
                }
            }

            var budgetHold = budgets is null ? null : _monitor.BudgetHoldOf(_read);
            var meters = (budgets ?? []).Where(b => _reach.Covers(b.Scope)).Select(b => AgentRunText.BudgetMeter(b, RunId, budgetHold)).ToList();
            if (AgentRunText.NodeExecutionsMeter(_run) is { } nodes)
            {
                meters.Add(nodes);
            }

            var model = new AgentRunPageModel.Shown(_context.BasePath, RunId)
            {
                Now = now,
                Run = _run,
                Query = _query,
                Notice = AgentRunNotices.Parse(Http.Request.Query["notice"] is [{ } code] ? code : null),
                Current = graph.Current,
                HoldMatch = hold,
                Meters = meters,
                BudgetsHidden = budgets is null ? BudgetsDenied : OutsideView([.. budgets.Where(b => !_reach.Covers(b.Scope))]),
                Callouts = await CalloutsAsync(held, hold, decision, controls, explain.Gate, budgets, budgetHold).ConfigureAwait(false),
                HeaderButtons = header,
                Execution = _query.Tab == AgentRunTab.Execution ? await ExecutionAsync(graph, hold).ConfigureAwait(false) : null,
                Timeline = _query.Tab == AgentRunTab.Timeline ? await TimelineAsync(hold, now).ConfigureAwait(false) : null,
                Controls = _query.Tab == AgentRunTab.Controls ? await ControlsAsync(explain.Gate, decision, controls, budgets).ConfigureAwait(false) : null,
                AuditShown = governance is not null,
                Audit = _query.Tab == AgentRunTab.Audit ? await AuditAsync(governance!).ConfigureAwait(false) : null,
                Children = await ChildrenAsync().ConfigureAwait(false),
            };
            if (_query.Tab == AgentRunTab.State)
            {
                var (state, hidden) = await StateAsync().ConfigureAwait(false);
                model = model with { State = state, StateHidden = hidden };
            }
            return WithTokens(model);
        }

        private async Task<AgentGraphModel> GraphAsync()
        {
            AgentDefinitionView? definition;
            try
            {
                definition = await _monitor.GetDefinitionAsync(_run.Agent, _ct).ConfigureAwait(false);
            }
            catch (UnauthorizedAccessException)
            {
                definition = null;
            }
            var started = _run.Segments is [var first, ..] && first != _run.RunId ? null : _slots.FirstOrDefault(s => s.Kind == AgentSlotKind.Node && s.IsVisit())?.Node;
            var start = started ?? definition?.StartNode ?? "";
            return AgentGraph.Observe(start, definition?.Nodes ?? [], _slots, _run);
        }

        private async Task<ChildRunsView> ChildrenAsync()
        {
            var filter = new AgentRunFilter { ParentRunId = RunId, Attributes = _reach.View.Filter };
            try
            {
                var count = await _monitor.CountRunsAsync(filter, _ct).ConfigureAwait(false);
                return _query.Tab == AgentRunTab.Children
                    ? new ChildRunsView.Listed(
                        count,
                        await _monitor.ListRunsAsync(new AgentRunListQuery { Filter = filter, After = _query.ChildrenAfter, Limit = Math.Min(ChildPage, Http.RequestServices.GetRequiredService<BackWaveMonitor>().MaxMonitorPageSize) }, _ct).ConfigureAwait(false))
                    : new ChildRunsView.Counted(count);
            }
            catch (UnauthorizedAccessException)
            {
                var asked = await _operator.AskAsync(new AgentOperatorRequest.ListRuns(filter), _ct).ConfigureAwait(false);
                return new ChildRunsView.Denied(asked.Gate, !asked.Set);
            }
        }

        private async Task<IReadOnlyList<AgentBudgetView>?> BudgetsAsync()
        {
            try
            {
                return await _monitor.ReadRunBudgetsAsync(_read, _ct).ConfigureAwait(false);
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }
        }

        private async Task<(AgentControlDecision?, IReadOnlyList<AgentControl>?)> ExplainAsync()
        {
            AgentControlDecision? decision;
            try
            {
                decision = await _operator.ExplainAsync(_read, _ct).ConfigureAwait(false);
            }
            catch (UnauthorizedAccessException)
            {
                return (null, null);
            }
            if (decision is not { Matches.Count: > 0 })
            {
                return (decision, []);
            }
            try
            {
                return (decision, await _operator.ListControlsAsync(_ct).ConfigureAwait(false));
            }
            catch (UnauthorizedAccessException)
            {
                return (decision, null);
            }
        }

        private async Task<AuditView> AuditAsync(GovernanceAccess access)
        {
            var limit = Math.Min(AuditPage + 1, Http.RequestServices.GetRequiredService<BackWaveMonitor>().MaxMonitorPageSize);
            IReadOnlyList<GovernanceRecordRow> rows;
            GovernanceAccess gate;
            try
            {
                (rows, gate) = await _operator.ReadGovernanceRecordsAsync(
                    new AgentGovernanceQuery { RunId = RunId, After = _query.After, Limit = limit, Attributes = access.Filter }, _ct).ConfigureAwait(false);
            }
            catch (UnauthorizedAccessException)
            {
                return new AuditView { Unset = !_operator.ViewGovernanceSet, Denied = true };
            }
            var detail = access.ViewSensitiveData && _sensitive && gate.ViewSensitiveData;
            var slots = _slots.Select(s => s.ExecutionId).ToHashSet();
            return new AuditView
            {
                Rows = [.. rows.Take(AuditPage).Select(row => AgentAuditText.Row(row, slots, detail))],
                DetailHidden = detail ? null
                    : !access.ViewSensitiveData ? "Detail hidden: AuthorizeViewAgentGovernance does not grant you sensitive data."
                    : !_sensitive ? "Detail hidden: it needs the dashboard's AuthorizeViewSensitiveData permission, with sensitive data exposed on this host."
                    : $"Detail hidden: {AuditView.Gate} does not grant sensitive data.",
                Next = rows.Count >= limit ? rows[Math.Min(rows.Count, AuditPage) - 1].Sequence : null,
                TextLimit = Http.RequestServices.GetRequiredService<IJobStore>().Bounds.MaxGovernanceTextLength,
                Paged = _query.After > 0,
            };
        }

        private async Task<(JsonElement? State, string? Hidden)> StateAsync()
        {
            if (await StateHiddenAsync(_read.StateSlot).ConfigureAwait(false) is { } hidden)
            {
                return (null, hidden);
            }
            try
            {
                return (await _monitor.ReadRunStateAsync(_read, _ct).ConfigureAwait(false), null);
            }
            catch (UnauthorizedAccessException)
            {
                return (null, StateDenied);
            }
        }

        private async Task<RunCallouts> CalloutsAsync(
            bool held, AgentControlMatch? hold, AgentControlDecision? decision, IReadOnlyList<AgentControl>? controls, string explainGate,
            IReadOnlyList<AgentBudgetView>? budgets, BudgetHold? budgetHold)
        {
            HoldCallout? holdCallout = null;
            if (held)
            {
                var end = hold is null || !_reach.Covers(hold.Scope)
                    ? null
                    : await _buttons.EndControlAsync(
                        "ag-dlg-hold", hold.ControlId, hold.Verb, hold.Scope,
                        hold.Verb == ControlVerb.Quarantine ? "Release quarantine" : $"Lift {hold.Verb.ToString().ToLowerInvariant()}", "primary", _ct)
                        .ConfigureAwait(false);
                holdCallout = new HoldCallout(
                    _run.Wait!.Reason, hold, controls?.FirstOrDefault(c => c.ControlId == hold?.ControlId), decision, explainGate, end);
            }

            ApprovalCallout? approval = null;
            if (_run.Wait is { Reason: AgentWaitReason.Approval, Approval: { } pending } wait)
            {
                var asked = _slots.FirstOrDefault(s => s.Decision is AgentSlotDecision.AwaitApproval a && a.ActionHash == pending.ActionHash);
                var (approve, reject) = await _buttons.ApprovalAsync("ag-dlg-callout", pending).ConfigureAwait(false);
                approval = new ApprovalCallout(pending, asked?.EndedAt ?? asked?.QueuedAt, wait.Until, approve, reject);
            }

            FailedCallout? failed = null;
            if (_run.Status == AgentRunStatus.Failed)
            {
                var slot = FailedCallout.SlotOf(_slots);
                var rerun = slot is { Kind: AgentSlotKind.Node } && Rerunnable(slot)
                    ? await _buttons.RerunAsync("ag-dlg-failed-rerun", slot, $"Rerun {slot.Node}", "primary", Closed(slot), _ct).ConfigureAwait(false)
                    : null;
                failed = new FailedCallout(slot, rerun);
            }

            BudgetCallout? budget = null;
            if (_run.Wait?.Reason == AgentWaitReason.BudgetExhausted)
            {
                var raise = budgets is null ? null : await _buttons.BudgetAsync("ag-dlg-budget", BudgetOffer.For(budgets, _reach), _ct).ConfigureAwait(false);
                var holding = budgets?.FirstOrDefault(b => b.Scope == budgetHold?.Scope && b.Unit == budgetHold.Unit && _reach.Covers(b.Scope));
                budget = new BudgetCallout(AgentRunText.BudgetHoldTitle(budgetHold, holding, RunId), raise, raise is not null ? null
                    : budgets is null ? "AuthorizeViewRuns denies you the budgets of this run, so this page cannot raise one."
                    : budgets.Any(b => b.Limit is not null && !_reach.Covers(b.Scope))
                        ? "The budgets this run draws on also count runs outside your view, so this page cannot raise one."
                        : "No budget this run draws on has a limit this page can raise.");
            }
            return new RunCallouts(
                holdCallout,
                approval,
                _run.Wait is { Reason: AgentWaitReason.Child, ChildRunId: { } child } ? child : null,
                failed,
                budget,
                _run.Wait is { Reason: AgentWaitReason.Delay, Until: { } until } ? until : null);
        }

        private async Task<ExecutionView> ExecutionAsync(AgentGraphModel graph, AgentControlMatch? hold)
        {
            var all = _slots;
            var segments = all.Select(s => s.Segment).Distinct().ToList();
            Guid? asked = _query.Segment is { } segment && segments.Contains(segment) ? segment : null;
            IReadOnlyList<AgentSlotView> pool = asked is { } only ? [.. all.Where(s => s.Segment == only)] : all;
            var selected = (_query.Sel is { } sel ? all.FirstOrDefault(s => s.ExecutionId == sel) : null)
                ?? (_query.Node is { } node ? AgentGraph.LatestOf(node, pool) : null)
                ?? (AgentSteps.DefaultSelection(_run, pool) is { } fallback ? all.First(s => s.ExecutionId == fallback) : null);
            var shown = asked ?? selected?.Segment ?? (segments is [.., var last] ? last : _currentSegment);
            var limit = _query.AllSteps ? (int?)null : StepWindow;

            var draft = AgentSteps.Build([.. all.Where(s => s.Segment == shown)], _query.System, limit, _query.Node);
            var rendered = AgentSteps.SlotsOf(draft).ToHashSet();
            if (selected is not null)
            {
                rendered.Add(selected.ExecutionId);
            }
            var timed = (await _monitor.WithTimingAsync([.. all.Where(s => rendered.Contains(s.ExecutionId))], _ct).ConfigureAwait(false))
                .ToDictionary(s => s.ExecutionId);
            all = [.. all.Select(s => timed.GetValueOrDefault(s.ExecutionId) ?? s)];
            selected = selected is null ? null : timed[selected.ExecutionId];

            return new ExecutionView
            {
                Graph = AgentGraph.Layout(graph),
                Model = graph,
                SelectedKey = selected is null ? null : GraphKey.Of(selected),
                Steps = AgentSteps.Build([.. all.Where(s => s.Segment == shown)], _query.System, limit, _query.Node),
                Waiting = AgentSteps.WaitOf(_run, all),
                Segment = shown,
                Segments = segments,
                Inspector = selected is null ? null : await InspectorAsync(selected, all, hold).ConfigureAwait(false),
            };
        }

        private async Task<TimelineView> TimelineAsync(AgentControlMatch? hold, DateTimeOffset now)
        {
            var all = _slots;
            var selected = (_query.Sel is { } sel ? all.FirstOrDefault(s => s.ExecutionId == sel) : null)
                ?? (AgentSteps.DefaultSelection(_run, all) is { } fallback ? all.First(s => s.ExecutionId == fallback) : null);
            var limit = _query.AllSteps ? (int?)null : StepWindow;

            var rendered = AgentSteps.SlotsOf(AgentSteps.Build(all, _query.System, limit)).ToHashSet();
            if (selected is not null)
            {
                rendered.Add(selected.ExecutionId);
            }
            var histories = await _monitor.HistoriesAsync([.. rendered], _ct).ConfigureAwait(false);
            all = AgentMonitor.WithTiming(all, histories);
            var attempts = all
                .Where(s => s.Attempts > 1 && histories.ContainsKey(s.ExecutionId))
                .ToDictionary(s => s.ExecutionId, s => AgentRunText.Attempts(histories[s.ExecutionId]));
            selected = selected is null ? null : all.First(s => s.ExecutionId == selected.ExecutionId);

            var view = AgentTimeline.Build(_run, all, AgentSteps.Build(all, _query.System, limit), attempts, hold, now, _query.Compress, _query.System);
            return view with
            {
                HistoryNote = AgentTimeline.HistoryNote(
                    Http.RequestServices.GetRequiredService<BackWaveMonitor>().IsHistoryRecordingDisabled, _monitor.ReadsHistories),
                Waiting = AgentSteps.WaitOf(_run, all),
                Inspector = selected is null ? null : await InspectorAsync(selected, all, hold).ConfigureAwait(false),
            };
        }

        private async Task<InspectorView> InspectorAsync(AgentSlotView slot, IReadOnlyList<AgentSlotView> all, AgentControlMatch? hold)
        {
            var tab = _query.ITab ?? (slot.Status == AgentSlotStatus.Failed ? InspectorTab.Attempts : InspectorTab.Diff);
            var isWait = _run.Wait?.ExecutionId == slot.ExecutionId;
            var segmentIndex = _run.Segments.ToList().IndexOf(slot.Segment);

            var buttons = new List<ActionButton>();
            var hint = new List<string>();
            if (!_ended && (slot.IsOpen() || isWait))
            {
                var scopes = ScopeOffers.For(_run, slot.ExecutionId, _reach);
                foreach (var verb in (ControlVerb[])[ControlVerb.Cancel, ControlVerb.Disable, ControlVerb.Quarantine, ControlVerb.Drain])
                {
                    buttons.Add(await _buttons.ApplyAsync(
                        $"ag-dlg-exec-{AgentRunButtons.Route(verb)}", verb, verb.ToString(), scopes, RunId, _ct).ConfigureAwait(false));
                }
            }
            if (slot.Kind == AgentSlotKind.Node && slot.IsVisit() && Rerunnable(slot))
            {
                var closed = Closed(slot);
                buttons.Add(await _buttons.RerunAsync("ag-dlg-exec-rerun", slot, "Rerun from this checkpoint", "", closed, _ct).ConfigureAwait(false));
                hint.Add(closed is null
                    ? "A rerun runs the node again from the same checkpoint as a new execution."
                    : "Rerun is refused: this execution is in a segment the run rolled over from.");
            }
            if (buttons.Count > 0)
            {
                hint.Add("Each verb asks its own gate; an unset gate denies.");
            }

            var inspector = new InspectorView
            {
                Slot = slot,
                Visits = AgentSteps.Visits(slot, all),
                Tab = tab,
                SegmentNumber = segmentIndex >= 0 ? segmentIndex + 1 : 1,
                Hold = isWait ? hold : null,
                JoinOutcomes = AgentSteps.JoinOutcomes(slot, all),
                Effect = slot.Kind == AgentSlotKind.Governed ? await EffectAsync(slot, isWait, all).ConfigureAwait(false) : null,
                Buttons = buttons,
                HintScope = buttons.Count > 0 && !_ended && (slot.IsOpen() || isWait)
                    ? $"AgentControlScope.Execution({AgentRunText.Short(slot.ExecutionId)}…)"
                    : null,
                Hint = string.Join(" ", hint),
            };
            return tab == InspectorTab.Attempts
                ? await WithAttemptsAsync(inspector).ConfigureAwait(false)
                : inspector with { States = await StatesAsync(slot).ConfigureAwait(false) };
        }

        private async Task<InspectorView> WithAttemptsAsync(InspectorView inspector)
        {
            var monitor = Http.RequestServices.GetRequiredService<BackWaveMonitor>();
            if (monitor.IsHistoryRecordingDisabled)
            {
                return inspector with { Attempts = [], HistoryOff = true };
            }
            var history = await monitor.GetJobHistoryAsync(inspector.Slot.ExecutionId, _ct).ConfigureAwait(false);
            var rows = AgentRunText.Attempts(history);
            return inspector with
            {
                Attempts = _sensitive ? rows : [.. rows.Select(r => r with { FailureDetail = null })],
                FailureDetailHidden = !_sensitive && rows.Any(r => r.FailureDetail is not null),
            };
        }

        private async Task<StatesView> StatesAsync(AgentSlotView slot)
        {
            if (await StateHiddenAsync(slot.ExecutionId).ConfigureAwait(false) is { } hidden)
            {
                return new StatesView(null, null, hidden);
            }
            try
            {
                var states = await _monitor.ReadSlotStatesAsync(_read, slot.ExecutionId, _ct).ConfigureAwait(false);
                return new StatesView(states?.Input, states?.Output, null);
            }
            catch (UnauthorizedAccessException)
            {
                return new StatesView(null, null, StateDenied);
            }
            catch (InvalidOperationException)
            {
                return new StatesView(null, null, await SegmentKeptAsync(slot.Segment).ConfigureAwait(false)
                    ? "The store keeps no state at an address this slot names, so the page cannot show it."
                    : "The store no longer keeps this slot's states: its segment was purged.");
            }
        }

        private async Task<bool> SegmentKeptAsync(Guid segment)
        {
            try
            {
                return await _monitor.ListSlotsAsync(RunId, new AgentSlotQuery { Segment = segment, Limit = 1 }, _ct).ConfigureAwait(false) is not null;
            }
            catch (UnauthorizedAccessException)
            {
                return true;
            }
        }

        private async Task<string?> StateHiddenAsync(Guid executionId)
        {
            if (!_sensitive)
            {
                return "Hidden: state needs the dashboard's AuthorizeViewSensitiveData permission, with sensitive data exposed on this host.";
            }
            var (gate, set, allows) = await _operator.AskAsync(new AgentOperatorRequest.ViewSlotStates(RunId, executionId), _ct).ConfigureAwait(false);
            return allows ? null : set ? $"Hidden: {gate} denies state reads for this run." : $"Hidden: {gate} is not set on this host, so it denies state reads.";
        }

        private async Task<EffectView> EffectAsync(AgentSlotView slot, bool isWait, IReadOnlyList<AgentSlotView> all)
        {
            var pending = isWait && _run.Wait is { Reason: AgentWaitReason.Approval, Approval: { } approval } ? approval : null;
            var (decision, tone) = slot.Decision switch
            {
                AgentSlotDecision.AwaitApproval => ("RequireApproval", "amber"),
                AgentSlotDecision.Govern { Outcome: AgentEffectOutcome.Succeeded } => ("Succeeded", "green"),
                AgentSlotDecision.Govern { Outcome: AgentEffectOutcome.Denied } => ("Denied", "red"),
                AgentSlotDecision.Govern => ("Unknown", "amber"),
                AgentSlotDecision.Refuse => ("Refused", "red"),
                _ when pending is not null => ("RequireApproval", "amber"),
                _ => ("Pending", "wave"),
            };
            var index = all.Select((s, i) => (s, i)).First(p => p.s.ExecutionId == slot.ExecutionId).i;
            var asked = slot.Decision as AgentSlotDecision.AwaitApproval
                ?? all.Take(index).Reverse().Select(s => s.Decision).OfType<AgentSlotDecision.AwaitApproval>().FirstOrDefault(a => a.Effect == slot.Effect);
            JsonParameters parameters = pending is null
                ? new(null, null)
                : _sensitive || await _buttons.ApprovesAsync(pending).ConfigureAwait(false)
                    ? new(pending.Parameters, null)
                    : new(null, "Hidden: parameters need the dashboard's sensitive-data permission, or its approve permission for this action.");
            var (approve, reject) = pending is null ? (null, null) : await _buttons.ApprovalAsync("ag-dlg-insp", pending).ConfigureAwait(false);
            return new EffectView(
                slot.Effect ?? "", decision, tone, asked?.ActionHash ?? pending?.ActionHash, asked?.Required ?? pending?.RequiredCapabilities ?? [],
                parameters.Value, parameters.Hidden, approve, reject);
        }

        private async Task<ControlsView> ControlsAsync(
            string explainGate, AgentControlDecision? decision, IReadOnlyList<AgentControl>? controls, IReadOnlyList<AgentBudgetView>? budgets)
        {
            var rows = new List<ControlRow>();
            var cap = Math.Min(HeldCap, Http.RequestServices.GetRequiredService<BackWaveMonitor>().MaxMonitorPageSize);
            var own = _run.Segments.Append(RunId).ToHashSet();
            foreach (var match in (decision?.Matches ?? []).DistinctBy(m => m.ControlId))
            {
                var inReach = _reach.Covers(match.Scope);
                string? held = null;
                if (controls is not null && match.Verb is ControlVerb.Quarantine or ControlVerb.Disable)
                {
                    var segments = await _operator.HoldSegmentsAsync(match.ControlId, cap, _ct).ConfigureAwait(false);
                    held = inReach
                        ? AgentRunText.HeldRuns(segments, segments.Count >= cap, _run, match)
                        : AgentRunText.HeldRuns([.. segments.Where(own.Contains)], false, _run, match);
                }
                var button = inReach
                    ? await _buttons.EndControlAsync("ag-dlg-control", match.ControlId, match.Verb, match.Scope, null, "", _ct).ConfigureAwait(false)
                    : null;
                rows.Add(new ControlRow(match, controls?.FirstOrDefault(c => c.ControlId == match.ControlId), held, button));
            }
            return new ControlsView(explainGate, decision, rows, await GatesAsync(decision, budgets).ConfigureAwait(false));
        }

        private async Task<IReadOnlyList<GatePill>> GatesAsync(AgentControlDecision? decision, IReadOnlyList<AgentBudgetView>? budgets)
        {
            var actor = _context.Options.ResolveActor(Http);
            AgentOperatorRequest Apply(ControlVerb verb) => new AgentOperatorRequest.Apply(
                new AgentControlRequest { Verb = verb, Scope = AgentControlScope.Run(RunId), Actor = actor, Reason = "" });
            var quarantines = decision?.Matches.Where(m => m.Verb == ControlVerb.Quarantine).ToList() ?? [];
            var quarantine = quarantines.FirstOrDefault(m => _reach.Covers(m.Scope));
            Guid? rerun = _query.Sel is { } sel && _reach.Executions.Contains(sel) ? sel : _run.History is [.., var last] ? last.ExecutionId : null;
            var budget = budgets is null ? null : BudgetOffer.For(budgets, _reach).FirstOrDefault()?.Budget;
            (AgentAction? Action, AgentOperatorRequest Request, string? NoTarget)[] asks =
            [
                (AgentAction.Cancel, Apply(ControlVerb.Cancel), null),
                (AgentAction.Disable, Apply(ControlVerb.Disable), null),
                (AgentAction.Drain, Apply(ControlVerb.Drain), null),
                (AgentAction.Quarantine, Apply(ControlVerb.Quarantine), null),
                (AgentAction.Release, new AgentOperatorRequest.Release(quarantine?.ControlId ?? Guid.Empty, null, actor),
                    quarantine is not null ? null
                    : quarantines.Count > 0 ? "not asked: each quarantine that matches this run also reaches runs outside your view"
                    : "not asked: no quarantine matches this run"),
                (AgentAction.Rerun, new AgentOperatorRequest.Rerun(rerun ?? Guid.Empty, actor, ""),
                    rerun is null ? "not asked: the run has no execution yet" : null),
                (AgentAction.SetBudget, new AgentOperatorRequest.SetBudget(new AgentBudgetRequest
                {
                    Scope = budget?.Scope ?? AgentBudgetScope.Run(RunId),
                    Unit = budget?.Unit ?? "",
                    Mode = budget?.Mode ?? BudgetMode.Hard,
                    Limit = budget?.Limit ?? 0,
                    Actor = actor,
                }), budgets is null ? "not asked: the budgets are hidden" : budget is null ? "not asked: no budget line you may set" : null),
                (AgentAction.Revoke, Apply(ControlVerb.Revoke), null),
                (null, new AgentOperatorRequest.Explain(RunId), null),
                (null, new AgentOperatorRequest.ViewSlots(RunId), null),
                (null, new AgentOperatorRequest.ViewSlotStates(RunId, _read.StateSlot), null),
            ];
            var gates = Http.RequestServices.GetRequiredService<AgentCatalog>().Controls;
            var pills = new List<GatePill>();
            foreach (var (action, request, noTarget) in asks)
            {
                if (noTarget is not null)
                {
                    var (unasked, name) = gates.For(request);
                    pills.Add(unasked is null ? new GatePill(name, false, "not set") : new GatePill(name, false, noTarget, Asked: false));
                    continue;
                }
                var (gate, set, allows) = await _operator.AskAsync(request, _ct).ConfigureAwait(false);
                var dashboard = action is not { } a || await _buttons.DashboardAllowsAsync(a).ConfigureAwait(false);
                pills.Add(new GatePill(gate, set && allows && dashboard, !set ? "not set" : !allows ? "denied" : !dashboard ? "dashboard denies" : null));
            }
            if (_run.Wait is { Reason: AgentWaitReason.Approval, Approval: { } pending })
            {
                var approves = await _buttons.ApprovesAsync(pending).ConfigureAwait(false);
                pills.Add(new GatePill("Approve (dashboard)", approves, approves ? null : "denied"));
            }
            return pills;
        }

        private AgentRunPageModel.Shown WithTokens(AgentRunPageModel.Shown model)
        {
            if (!_buttons.AnyLive)
            {
                return model;
            }
            return AgentFormTokens.Of(_context) is var (field, token)
                ? model with { AntiforgeryField = field, AntiforgeryToken = token }
                : model with { FormsLocked = "Reload the page to act on this run." };
        }

        private string? OutsideView(IReadOnlyList<AgentBudgetView> hidden) => hidden.Count == 0
            ? null
            : $"Amounts hidden: {string.Join(", ", hidden.Select(b => $"{AgentRunText.BudgetLabel(b.Scope, RunId)} ({b.Unit})"))} "
              + $"also {(hidden.Count == 1 ? "counts" : "count")} runs outside your view.";

        private static bool Rerunnable(AgentSlotView slot)
            => slot.Status is AgentSlotStatus.Running or AgentSlotStatus.Retrying or AgentSlotStatus.Failed;

        private string? Closed(AgentSlotView slot) => slot.Segment == _currentSegment ? null : SegmentClosed;

        private readonly record struct JsonParameters(JsonElement? Value, string? Hidden);
    }
}

internal static class AgentFormTokens
{
    // One page load mints its antiforgery tokens once. A live update reuses them, because a stream that has started
    // can no longer set the antiforgery cookie.
    private const string TokensKey = "BackWave.Pro.Dashboard.AgentRun.Antiforgery";

    public static (string Field, string Token)? Of(DashboardPageContext context)
    {
        var http = context.Http;
        if (http.Items[TokensKey] is (string field, string token))
        {
            return (field, token);
        }
        try
        {
            var actions = context.ActionsWithAntiforgery();
            http.Items[TokensKey] = (actions.AntiforgeryFieldName, actions.AntiforgeryToken);
            return (actions.AntiforgeryFieldName, actions.AntiforgeryToken);
        }
        catch (InvalidOperationException) when (http.Response.HasStarted)
        {
            return null;
        }
    }
}
