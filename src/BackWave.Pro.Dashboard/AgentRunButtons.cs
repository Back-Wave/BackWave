using BackWave.Pro.Agents;
using BackWave.Storage;
using Microsoft.AspNetCore.Http;
using static BackWave.Pro.Dashboard.AgentRunText;

namespace BackWave.Pro.Dashboard;

internal sealed class AgentRunButtons
{
    private const string MintedFormIdsKey = "BackWave.Pro.Dashboard.AgentRun.FormIds";

    private readonly HttpContext _http;
    private readonly BackWaveAgentsDashboardOptions _agents;
    private readonly AgentOperator _operator;
    private readonly string _actor;
    private readonly string _actionPath;
    private readonly Dictionary<AgentAction, bool> _dashboard = [];
    private readonly List<ActionButton> _built = [];
    private bool? _approves;

    public AgentRunButtons(HttpContext http, BackWaveAgentsDashboardOptions agents, AgentOperator @operator, string actor, string actionPath)
    {
        _http = http;
        _agents = agents;
        _operator = @operator;
        _actor = actor;
        _actionPath = actionPath;
    }

    public bool AnyLive => _built.Any(b => b.Locked is null);

    public async ValueTask<bool> DashboardAllowsAsync(AgentAction action)
    {
        if (!_dashboard.TryGetValue(action, out var allows))
        {
            allows = _dashboard[action] = await _agents.AuthorizeAgentAction(_http, action).ConfigureAwait(false);
        }
        return allows;
    }

    public async ValueTask<ActionButton> ApplyAsync(
        string prefix, ControlVerb verb, string label, IReadOnlyList<ScopeOffer> scopes, Guid runId, CancellationToken cancellationToken)
    {
        var scope = scopes[0].Scope;
        var id = TargetDialogId(prefix, scope.Value ?? scope.Key);
        var controlId = MintedFormIdOf(id);
        var request = new AgentControlRequest
        {
            ControlId = controlId,
            Verb = verb,
            Scope = scope,
            RunId = scope.Kind == ControlScopeKind.Level && scope.Key == "execution" ? runId : null,
            Actor = _actor,
            Reason = "",
        };
        var action = ActionOf(verb);
        var locked = await LockAsync(action, new AgentOperatorRequest.Apply(request), cancellationToken).ConfigureAwait(false);
        var tone = verb == ControlVerb.Cancel ? "danger" : "";
        return Built(new ActionButton(id, label, tone, locked, new ActionDialog(verb.ToString(), $"{_actionPath}/{Route(verb)}", verb.ToString(), Blurb(verb))
        {
            Scopes = scopes,
            Hidden = [KeyValuePair.Create("controlId", controlId.ToString("D"))],
            AsksReason = true,
            ReasonRequired = true,
            Tone = verb == ControlVerb.Cancel ? "danger" : "primary",
            Preview = new(verb, _actor),
        }));
    }

    public ValueTask<ActionButton?> EndControlAsync(
        string prefix, Guid controlId, ControlVerb controlVerb, AgentControlScope scope, string? label, string tone, CancellationToken cancellationToken)
        => EndAsync(prefix, controlId, controlVerb, scope, listed: null, label, tone, cancellationToken);

    public ValueTask<ActionButton?> EndListedControlAsync(string prefix, AgentControl listed, CancellationToken cancellationToken)
        => EndAsync(prefix, listed.ControlId, listed.Verb, listed.Scope, listed, null, "", cancellationToken);

    private async ValueTask<ActionButton?> EndAsync(
        string prefix, Guid controlId, ControlVerb controlVerb, AgentControlScope scope, AgentControl? listed, string? label, string tone,
        CancellationToken cancellationToken)
    {
        if (controlVerb == ControlVerb.Revoke)
        {
            return null;
        }
        var release = controlVerb == ControlVerb.Quarantine;
        var (action, request, verb) = release
            ? (AgentAction.Release, (AgentOperatorRequest)new AgentOperatorRequest.Release(controlId, listed, _actor), "Release")
            : (AgentAction.Lift, new AgentOperatorRequest.Lift(controlId, listed, _actor), "Lift");
        var locked = await LockAsync(action, request, cancellationToken, asGiven: listed is not null).ConfigureAwait(false);
        var blurb = release
            ? $"A release ends quarantine {Short(controlId)} on {AgentRunWords.Scope(scope)}. Every run it froze goes on, and takes the signals that wait in its inbox in order."
            : $"A lift ends {controlVerb.ToString().ToLowerInvariant()} {Short(controlId)} on {AgentRunWords.Scope(scope)}. Every run it paused goes on.";
        var title = release ? "Release quarantine" : $"Lift {controlVerb.ToString().ToLowerInvariant()}";
        return Built(new ActionButton(TargetDialogId(prefix, controlId.ToString("D")), label ?? verb, tone, locked,
            new ActionDialog(title, $"{_actionPath}/controls/{controlId:D}/{verb.ToLowerInvariant()}", title, blurb)));
    }

    public async ValueTask<ActionButton> RerunAsync(string prefix, AgentSlotView slot, string label, string tone, string? refused, CancellationToken cancellationToken)
    {
        var locked = await LockAsync(AgentAction.Rerun, new AgentOperatorRequest.Rerun(slot.ExecutionId, _actor, ""), cancellationToken)
            .ConfigureAwait(false);
        locked = refused is null ? locked : locked is null ? refused : $"{refused} {locked}";
        return Built(new ActionButton(TargetDialogId(prefix, slot.ExecutionId.ToString("D")), label, tone, locked, new ActionDialog(
            $"Rerun {slot.Node}", $"{_actionPath}/executions/{slot.ExecutionId:D}/rerun", "Rerun",
            $"A rerun runs {slot.Node} again from the same checkpoint as execution {Short(slot.ExecutionId)}, as a new execution with a fresh attempt budget.")
        {
            AsksReason = true,
            ReasonRequired = true,
        }));
    }

    public async ValueTask<(ActionButton Approve, ActionButton Reject)> ApprovalAsync(string prefix, AgentPendingApproval approval)
    {
        var locked = ActionLocks.OfApproval(await ApprovesAsync(approval).ConfigureAwait(false));
        KeyValuePair<string, string>[] hidden = [KeyValuePair.Create("actionHash", approval.ActionHash)];
        var id = TargetDialogId(prefix, approval.ActionHash);
        var approve = new ActionButton($"{id}-approve", "Approve…", "accent", locked, new ActionDialog(
            $"Approve {approval.Effect}", $"{_actionPath}/approve", "Approve", "The app's approver check still decides whether it accepts you.")
        {
            Hidden = hidden,
            Answer = new("approve", approval.ActionHash, _actor),
        });
        var reject = new ActionButton($"{id}-reject", "Reject…", "danger", locked, new ActionDialog(
            $"Reject {approval.Effect}", $"{_actionPath}/reject", "Reject", "The run goes on without the effect.")
        {
            Hidden = hidden,
            Answer = new("reject", approval.ActionHash, _actor),
            AsksReason = true,
            ReasonRequired = true,
            Tone = "danger",
        });
        Built(approve);
        Built(reject);
        return (approve, reject);
    }

    public async ValueTask<bool> ApprovesAsync(AgentPendingApproval approval)
        => _approves ??= await _agents.AuthorizeApprove(_http, approval).ConfigureAwait(false);

    public async ValueTask<ActionButton?> BudgetAsync(string prefix, IReadOnlyList<BudgetOffer> offers, CancellationToken cancellationToken)
    {
        if (offers is not [var first, ..])
        {
            return null;
        }
        var request = new AgentBudgetRequest
        {
            Scope = first.Budget.Scope,
            Unit = first.Budget.Unit,
            Mode = first.Budget.Mode,
            Limit = first.Budget.Limit ?? 0,
            Actor = _actor,
        };
        var locked = await LockAsync(AgentAction.SetBudget, new AgentOperatorRequest.SetBudget(request), cancellationToken).ConfigureAwait(false);
        var id = TargetDialogId(prefix, first.Token);
        return Built(new ActionButton(id, "Raise budget…", "primary", locked, new ActionDialog(
            "Raise budget", $"{_actionPath}/budget", "Set limit",
            "A new limit lets the runs a budget held spend again, and they try the effect again. The budget keeps its mode.")
        {
            Budgets = offers,
            Hidden = [KeyValuePair.Create("formId", MintedFormIdOf(id).ToString("D"))],
            AsksReason = true,
        }));
    }

    private static string TargetDialogId(string prefix, string target)
        => $"{prefix}-{string.Concat(target.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-'))}";

    private Guid MintedFormIdOf(string id)
    {
        if (_http.Items[MintedFormIdsKey] is not Dictionary<string, Guid> ids)
        {
            _http.Items[MintedFormIdsKey] = ids = [];
        }
        if (!ids.TryGetValue(id, out var formId))
        {
            ids[id] = formId = Guid.NewGuid();
        }
        return formId;
    }

    private async ValueTask<string?> LockAsync(AgentAction action, AgentOperatorRequest request, CancellationToken cancellationToken, bool asGiven = false)
    {
        var dashboard = await DashboardAllowsAsync(action).ConfigureAwait(false);
        var (gate, set, allows) = asGiven
            ? await _operator.AskAsGivenAsync(request, cancellationToken).ConfigureAwait(false)
            : await _operator.AskAsync(request, cancellationToken).ConfigureAwait(false);
        return ActionLocks.Of(action.ToString(), dashboard, gate, set, allows);
    }

    private ActionButton Built(ActionButton button)
    {
        _built.Add(button);
        return button;
    }

    public static AgentAction ActionOf(ControlVerb verb) => verb switch
    {
        ControlVerb.Cancel => AgentAction.Cancel,
        ControlVerb.Quarantine => AgentAction.Quarantine,
        ControlVerb.Disable => AgentAction.Disable,
        ControlVerb.Drain => AgentAction.Drain,
        _ => AgentAction.Revoke,
    };

    public static string Route(ControlVerb verb) => verb.ToString().ToLowerInvariant();

    private static string Blurb(ControlVerb verb) => verb switch
    {
        ControlVerb.Cancel => "A cancel ends each run in its scope as Cancelled. Only a cancel reaches a running handler, at its next heartbeat.",
        ControlVerb.Disable => "A disable pauses each run in its scope at its next node start until it is lifted. Signals wait in the run's inbox.",
        ControlVerb.Quarantine => "A quarantine freezes each run in its scope at its next node start. Only a release ends it, under a different gate. It also keeps the governance records from the purge.",
        _ => "A drain ends each running or waiting run in its scope as Drained before its next node.",
    };
}
