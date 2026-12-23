using System.Globalization;
using BackWave.Dashboard;
using BackWave.Pro.Agents;
using BackWave.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace BackWave.Pro.Dashboard;

internal static class AgentRunActions
{
    public static async Task<string> ApplyAsync(DashboardActionContext context, ControlVerb verb)
    {
        var (target, redirect) = await TargetAsync(context).ConfigureAwait(false);
        if (target is null)
        {
            return redirect;
        }
        var form = await context.Http.Request.ReadFormAsync(context.Http.RequestAborted).ConfigureAwait(false);
        var to = target.Back(form);
        if (Text(form, "reason") is not { } reason)
        {
            return to(AgentRunNotice.ReasonRequired);
        }
        if (ScopeOffers.Find(Text(form, "scope"), target.Run, target.Slots, target.Reach) is not { } scope)
        {
            return to(AgentRunNotice.ScopeNotOffered);
        }
        if (!Guid.TryParse(Text(form, "controlId"), out var controlId) || controlId == Guid.Empty)
        {
            return to(AgentRunNotice.FormStale);
        }
        var request = new AgentControlRequest
        {
            ControlId = controlId,
            Verb = verb,
            Scope = scope,
            RunId = scope.Kind == ControlScopeKind.Level && scope.Key == "execution" ? target.Run.RunId : null,
            Actor = context.Actor,
            Reason = reason,
        };
        return to(await AttemptAsync(async () =>
        {
            try
            {
                await target.Operator.ApplyControlAsync(request, context.Http.RequestAborted).ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                return AgentRunNotice.FormStale;
            }
            return AgentRunNotice.Applied;
        }).ConfigureAwait(false));
    }

    public static async Task<string> EndControlAsync(DashboardActionContext context, bool release)
    {
        var (target, redirect) = await TargetAsync(context).ConfigureAwait(false);
        if (target is null)
        {
            return redirect;
        }
        var form = await context.Http.Request.ReadFormAsync(context.Http.RequestAborted).ConfigureAwait(false);
        var to = target.Back(form);
        if (!Guid.TryParse(context.RouteValues["control"], out var controlId))
        {
            return to(AgentRunNotice.ControlNotMatching);
        }
        var ct = context.Http.RequestAborted;
        return to(await AttemptAsync(async () =>
        {
            var decision = await target.Operator.ExplainAsync(target.Run.RunId, ct).ConfigureAwait(false);
            return decision?.Matches.FirstOrDefault(m => m.ControlId == controlId) is { } match
                ? await EndAsync(target.Operator, controlId, match.Verb, match.Scope, release, target.Reach, AgentRunNotice.ControlNotMatching, context.Actor, ct)
                    .ConfigureAwait(false)
                : AgentRunNotice.ControlNotMatching;
        }).ConfigureAwait(false));
    }

    // A lift or a release from the runs list's Active controls card: the control is found in the active list, not
    // among the matches of one run, and the redirect goes back to the list's view.
    public static async Task<string> EndListedControlAsync(DashboardActionContext context, bool release)
    {
        var services = context.Http.RequestServices;
        var form = await context.Http.Request.ReadFormAsync(context.Http.RequestAborted).ConfigureAwait(false);
        var back = AgentRunsQuery.Parse(key => Text(form, key));
        if (await services.GetRequiredService<BackWaveAgentsDashboardOptions>().AuthorizeViewAgents(context.Http).ConfigureAwait(false) is not { } access
            || services.GetService<AgentOperator>() is not { } @operator)
        {
            return back.Href(context.BasePath);
        }
        var ct = context.Http.RequestAborted;
        return back.Href(context.BasePath, AgentRunNotices.Code(await AttemptAsync(async () =>
        {
            if (!Guid.TryParse(context.RouteValues["control"], out var controlId)
                || (await @operator.ListControlsAsync(ct).ConfigureAwait(false)).FirstOrDefault(c => c.ControlId == controlId) is not { } control)
            {
                return AgentRunNotice.ControlGone;
            }
            return await EndAsync(@operator, controlId, control.Verb, control.Scope, release, AgentRunReach.OfView(access), AgentRunNotice.Refused, context.Actor, ct)
                .ConfigureAwait(false);
        }).ConfigureAwait(false)));
    }

    private static async Task<AgentRunNotice> EndAsync(
        AgentOperator @operator, Guid controlId, ControlVerb verb, AgentControlScope scope, bool release, AgentRunReach reach, AgentRunNotice wrongVerb,
        string actor, CancellationToken ct)
    {
        if (release != (verb == ControlVerb.Quarantine))
        {
            return wrongVerb;
        }
        if (!reach.Covers(scope))
        {
            return AgentRunNotice.ControlOutsideView;
        }
        var ended = release
            ? await @operator.ReleaseQuarantineAsync(controlId, actor, ct).ConfigureAwait(false)
            : await @operator.LiftControlAsync(controlId, actor, ct).ConfigureAwait(false);
        return ended switch
        {
            ControlLiftResult.Lifted => release ? AgentRunNotice.Released : AgentRunNotice.Lifted,
            ControlLiftResult.AlreadyLifted => AgentRunNotice.AlreadyLifted,
            _ => AgentRunNotice.ControlGone,
        };
    }

    public static async Task<string> RerunAsync(DashboardActionContext context)
    {
        var (target, redirect) = await TargetAsync(context).ConfigureAwait(false);
        if (target is null)
        {
            return redirect;
        }
        var form = await context.Http.Request.ReadFormAsync(context.Http.RequestAborted).ConfigureAwait(false);
        if (!Guid.TryParse(context.RouteValues["execution"], out var executionId) || target.Slots.All(s => s.ExecutionId != executionId))
        {
            return target.Back(form)(AgentRunNotice.NotThisRun);
        }
        var to = target.Back(form, executionId);
        if (Text(form, "reason") is not { } reason)
        {
            return to(AgentRunNotice.ReasonRequired);
        }
        return to(await AttemptAsync(async () =>
        {
            var result = await target.Operator.RerunAsync(executionId, context.Actor, reason, context.Http.RequestAborted).ConfigureAwait(false);
            return result.Outcome == AgentRerunOutcome.Requested ? AgentRunNotice.RerunRequested : AgentRunNotice.RerunRefused;
        }).ConfigureAwait(false));
    }

    public static async Task<string> AnswerAsync(DashboardActionContext context, bool approve)
    {
        var (target, redirect) = await TargetAsync(context).ConfigureAwait(false);
        if (target is null)
        {
            return redirect;
        }
        var form = await context.Http.Request.ReadFormAsync(context.Http.RequestAborted).ConfigureAwait(false);
        var to = target.Back(form);
        if (target.Run.Wait is not { Reason: AgentWaitReason.Approval, Approval: { } pending } || Text(form, "actionHash") != pending.ActionHash)
        {
            return to(AgentRunNotice.ApprovalGone);
        }
        if (!await target.Agents.AuthorizeApprove(context.Http, pending).ConfigureAwait(false))
        {
            return to(AgentRunNotice.ApproveDenied);
        }
        var reason = Text(form, "reason");
        if (!approve && reason is null)
        {
            return to(AgentRunNotice.ReasonRequired);
        }
        var client = context.Http.RequestServices.GetRequiredService<IAgentClient>();
        var ct = context.Http.RequestAborted;
        return to(await AttemptAsync(async () =>
        {
            var answered = approve
                ? await client.ApproveAsync(target.Run.RunId, pending.ActionHash, context.Actor, ct).ConfigureAwait(false)
                : await client.RejectAsync(target.Run.RunId, pending.ActionHash, context.Actor, reason!, ct).ConfigureAwait(false);
            return answered switch
            {
                AgentApprovalResult.Posted or AgentApprovalResult.AlreadyPresent => approve ? AgentRunNotice.Approved : AgentRunNotice.Rejected,
                AgentApprovalResult.Ineligible => AgentRunNotice.ApproverIneligible,
                _ => AgentRunNotice.ApprovalNotPosted,
            };
        }).ConfigureAwait(false));
    }

    public static async Task<string> SetBudgetAsync(DashboardActionContext context)
    {
        var (target, redirect) = await TargetAsync(context).ConfigureAwait(false);
        if (target is null)
        {
            return redirect;
        }
        var form = await context.Http.Request.ReadFormAsync(context.Http.RequestAborted).ConfigureAwait(false);
        var to = target.Back(form);
        if (!Guid.TryParse(Text(form, "formId"), out var formId) || formId == Guid.Empty)
        {
            return to(AgentRunNotice.FormStale);
        }
        var ct = context.Http.RequestAborted;
        return to(await AttemptAsync(async () =>
        {
            var budgets = await target.Monitor.GetRunBudgetsAsync(target.Run.RunId, ct).ConfigureAwait(false) ?? [];
            if (BudgetOffer.For(budgets, target.Reach).FirstOrDefault(o => o.Token == Text(form, "budget")) is not { } offer
                || !long.TryParse(Text(form, "limit"), NumberStyles.None, CultureInfo.InvariantCulture, out var limit))
            {
                return AgentRunNotice.BudgetNotOffered;
            }
            var reason = Text(form, "reason");
            var set = await target.Operator.SetBudgetAsync(
                new AgentBudgetRequest
                {
                    ChangeId = BudgetChangeId(formId, offer.Token, limit, reason),
                    Scope = offer.Budget.Scope,
                    Unit = offer.Budget.Unit,
                    Mode = offer.Budget.Mode,
                    Limit = limit,
                    Actor = context.Actor,
                    Reason = reason,
                },
                ct).ConfigureAwait(false);
            return set is AgentBudgetSetResult.Created or AgentBudgetSetResult.Changed or AgentBudgetSetResult.Unchanged
                ? AgentRunNotice.BudgetSet
                : AgentRunNotice.BudgetNotSet;
        }).ConfigureAwait(false));
    }

    private static Guid BudgetChangeId(Guid formId, string budget, long limit, string? reason)
        => LineageIds.Derive(formId, $"{budget}\n{limit}\n{reason}");

    private static async Task<AgentRunNotice> AttemptAsync(Func<Task<AgentRunNotice>> act)
    {
        try
        {
            return await act().ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException)
        {
            return AgentRunNotice.GateDenied;
        }
        catch (ArgumentException)
        {
            return AgentRunNotice.Refused;
        }
        catch (InvalidOperationException)
        {
            return AgentRunNotice.Refused;
        }
    }

    private static async Task<(Target? Target, string Redirect)> TargetAsync(DashboardActionContext context)
    {
        if (!Guid.TryParse(context.RouteValues["id"], out var runId))
        {
            return (null, $"{context.BasePath}/");
        }
        var services = context.Http.RequestServices;
        var agents = services.GetRequiredService<BackWaveAgentsDashboardOptions>();
        var page = AgentRunQuery.RunPath(context.BasePath, runId);
        if (await agents.AuthorizeViewAgents(context.Http).ConfigureAwait(false) is not { } access
            || services.GetService<AgentMonitor>() is not { } monitor
            || services.GetService<AgentOperator>() is not { } @operator)
        {
            return (null, page);
        }
        AgentRunRead? read;
        try
        {
            read = await monitor.ReadRunAsync(runId, context.Http.RequestAborted).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException)
        {
            return (null, $"{page}?notice={AgentRunNotices.Code(AgentRunNotice.GateDenied)}");
        }
        return read is AgentRunRead.Projected projected && AgentRunVisibility.Allows(access, read.Attributes)
            ? (new Target(context.BasePath, projected.Run, projected.Slots, AgentRunReach.Of(access, runId, projected.Slots), agents, monitor, @operator), page)
            : (null, page);
    }

    private static string? Text(IFormCollection form, string key)
        => form[key] is [{ } value] && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;

    private sealed record Target(
        string BasePath, AgentRun Run, IReadOnlyList<AgentSlotView> Slots, AgentRunReach Reach, BackWaveAgentsDashboardOptions Agents,
        AgentMonitor Monitor, AgentOperator Operator)
    {
        public Func<AgentRunNotice, string> Back(IFormCollection form, Guid? selected = null) => notice =>
        {
            var query = AgentRunQuery.Parse(key => Text(form, key));
            return (selected is { } id ? query with { Sel = id } : query).Href(BasePath, Run.RunId, AgentRunNotices.Code(notice));
        };
    }
}
