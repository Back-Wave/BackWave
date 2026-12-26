using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;
using BackWave.Core;
using BackWave.Dashboard;
using BackWave.Hosting;
using BackWave.Pro.Agents;
using BackWave.Storage;
using BackWave.Storage.InMemory;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace BackWave.Pro.Dashboard.Tests;

public sealed partial class AgentRunPageTests
{
    private static readonly ScopeAttributes Acme = ScopeAttributes.From([new("tenant", "acme")]);

    [Fact]
    public async Task ThePage_AnswersNotFound_WhileTheAgentsDashboardOptionsAreUnset()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions { DashboardAgents = false });
        var run = await host.StartAsync<PageFanAgent>(Acme);
        await host.DoneAsync(run);

        using var page = await host.Http.GetAsync(Page(run));
        Assert.Equal(HttpStatusCode.NotFound, page.StatusCode);
        using var post = await host.PostAsync($"{Page(run)}/quarantine", "", "", ("scope", "run"), ("reason", "why"));
        Assert.Equal(HttpStatusCode.Forbidden, post.StatusCode);
    }

    [Fact]
    public async Task ThePage_AnswersNotFound_ForARunOutsideTheCallersViewFilter()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions
        {
            View = AgentViewAccess.Only(ScopeAttributes.From([new("tenant", "globex")])),
        });
        var acme = await host.StartAsync<PageFanAgent>(Acme);
        var globex = await host.StartAsync<PageFanAgent>(ScopeAttributes.From([new("tenant", "globex")]));
        await host.DoneAsync(acme);
        await host.DoneAsync(globex);

        using var hidden = await host.Http.GetAsync(Page(acme));
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        using var shown = await host.Http.GetAsync(Page(globex));
        Assert.Equal(HttpStatusCode.OK, shown.StatusCode);
    }

    [Fact]
    public async Task ThePage_NamesTheGateAndShowsNoRunData_WhenAuthorizeViewRunsIsUnset()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions { Gates = gates => gates.AuthorizeViewRuns = null });
        var run = await host.StartAsync<PageFanAgent>(Acme, subject: "Tariff brief");
        await host.DoneAsync(run);

        var html = await host.TextAsync(Page(run));
        Assert.Contains("This page shows no run data.", html);
        Assert.Contains("<code>AuthorizeViewRuns</code> is not set on this host", html);
        Assert.DoesNotContain("Tariff brief", html);
        Assert.DoesNotContain("page-fan", html);
        Assert.DoesNotContain("tenant=acme", html);
        Assert.DoesNotContain("<form", html);
    }

    [Fact]
    public async Task AFanOutRun_ShowsItsGraph_ItsLanes_TheRetriedLane_AndItsState()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await host.StartAsync<PageFanAgent>(Acme, subject: "Tariff brief");
        await host.DoneAsync(run);

        var html = await host.TextAsync(Page(run));
        Assert.Contains("Tariff brief", html);
        Assert.Contains(">Completed<", html);
        foreach (var node in (string[])["Plan", "Look", "Merge"])
        {
            Assert.Contains($"href=\"{Page(run)}?node=node%3A{node}\"", html);
        }
        Assert.Contains("fan-out ×2", html);
        Assert.Contains(">left<", html);
        Assert.Contains("Look · Succeeded · 2 attempts", html);
        Assert.DoesNotContain("<form", html);

        var right = await host.SlotAsync(run, s => s.Branch == "right");
        var attempts = await host.TextAsync($"{Page(run)}?sel={right.ExecutionId}&itab=attempts");
        Assert.Contains(PageFanAgent.FirstFailure, attempts);
        Assert.Contains(">succeeded<", attempts);

        var state = await host.TextAsync($"{Page(run)}?tab=state");
        Assert.Contains("Latest committed state", state);
        Assert.Contains("right found tariffs", state);
    }

    [Fact]
    public async Task TheNotVisitedList_SitsBelowTheGraphFrame_NotOnTheDrawing()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await host.StartAsync<PageSkipAgent>(Acme);
        await host.DoneAsync(run);

        var html = await host.TextAsync(Page(run));
        var frame = OuterDiv(html, "<div class=\"ag-g-wrap bw-scroll-cue\">");
        Assert.Contains("ag-g-node", frame);
        Assert.DoesNotContain("not visited:", frame);
        var list = html.IndexOf("<p class=\"ag-g-hidden annotation\">not visited: <span>Escalate</span></p>", StringComparison.Ordinal);
        Assert.True(list >= html.IndexOf(frame, StringComparison.Ordinal) + frame.Length, "the not-visited list follows the graph frame");
    }

    private static string OuterDiv(string html, string openTag)
    {
        var start = html.IndexOf(openTag, StringComparison.Ordinal);
        Assert.True(start >= 0, $"no {openTag} on the page");
        var depth = 0;
        for (var at = start; ; at++)
        {
            if (string.CompareOrdinal(html, at, "<div", 0, 4) == 0)
            {
                depth++;
            }
            else if (string.CompareOrdinal(html, at, "</div>", 0, 6) == 0 && --depth == 0)
            {
                return html[start..(at + 6)];
            }
        }
    }

    [Fact]
    public async Task SensitivePanels_AreHidden_WithoutTheSensitiveDataPermission()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions { Sensitive = false, Approve = false });
        var fan = await host.StartAsync<PageFanAgent>(Acme);
        await host.DoneAsync(fan);
        var refund = await host.StartAsync<PageRefundAgent>(Acme);
        await host.UntilAsync(refund, r => r.Wait?.Reason == AgentWaitReason.Approval);

        var state = await host.TextAsync($"{Page(fan)}?tab=state");
        Assert.Contains("Hidden: state needs the dashboard's AuthorizeViewSensitiveData permission", state);
        Assert.DoesNotContain("right found tariffs", state);

        var merge = await host.SlotAsync(fan, s => s.Node == "Merge");
        foreach (var tab in (string[])["diff", "in", "out"])
        {
            var inspector = await host.TextAsync($"{Page(fan)}?sel={merge.ExecutionId}&itab={tab}");
            Assert.Contains("Hidden: state needs", inspector);
            Assert.DoesNotContain("right found tariffs", inspector);
        }

        var right = await host.SlotAsync(fan, s => s.Branch == "right");
        var attempts = await host.TextAsync($"{Page(fan)}?sel={right.ExecutionId}&itab=attempts");
        Assert.Contains(">failed<", attempts);
        Assert.DoesNotContain(PageFanAgent.FirstFailure, attempts);
        Assert.Contains("Failure details are hidden", attempts);

        var approval = await host.TextAsync(Page(refund));
        Assert.Contains("Hidden: parameters need the dashboard's sensitive-data permission", approval);
        Assert.DoesNotContain("ORD-480", approval);
    }

    [Fact]
    public async Task EffectParameters_Show_ToACallerWhoMayApprove_WithoutTheSensitiveDataPermission()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions { Sensitive = false });
        var refund = await host.StartAsync<PageRefundAgent>(Acme);
        await host.UntilAsync(refund, r => r.Wait?.Reason == AgentWaitReason.Approval);

        var html = await host.TextAsync(Page(refund));
        Assert.Contains("ORD-480", html);
        Assert.Contains("Waiting for a person to approve", html);
    }

    [Fact]
    public async Task TheApprovalCallout_AndTheInspector_AbbreviateTheActionHash_AndKeepItInFullForCopying()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var refund = await host.StartAsync<PageRefundAgent>(Acme);
        var hash = (await host.UntilAsync(refund, r => r.Wait?.Reason == AgentWaitReason.Approval)).Wait!.Approval!.ActionHash;
        Assert.Equal(64, hash.Length);

        var html = await host.TextAsync(Page(refund));
        Assert.Contains($"Action hash <code class=\"ag-code--end\" title=\"{hash}\" aria-hidden=\"true\">{hash[..6]}…{hash[^4..]}</code><span class=\"ag-sr\">{hash}</span>.", html);
        Assert.Contains(
            $"<dt>action hash</dt><dd class=\"mono\"><span class=\"bw-codeblock ag-idcopy\"><span title=\"{hash}\" aria-hidden=\"true\">{hash[..6]}…{hash[^4..]}</span><span class=\"ag-sr\">{hash}</span><pre hidden>{hash}</pre>",
            html);
        Assert.DoesNotContain($"<dd class=\"mono\">{hash}</dd>", html);
    }

    [Fact]
    public async Task ARunThatWaitsForASignal_SaysSoOnItsWaitingStep_NotQueued()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await host.StartAsync<PageWaitAgent>(Acme);
        await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Signal);

        var html = await host.TextAsync(Page(run));
        Assert.Matches("<span class=\"ag-st__dec\">waits for signal <b>go</b>, timeout in 2[34]h( \\d+m)?</span>", html);
        Assert.Contains("<p class=\"ag-decision\">waits for signal <b>go</b>", html);
        Assert.DoesNotContain("<span class=\"ag-st__dec\">queued</span>", html);
    }

    [Fact]
    public async Task AQuarantine_CountsTheRunItHolds_WhileTheRunStillWaitsForItsSignal()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await host.StartAsync<PageWaitAgent>(Acme);
        await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Signal);
        await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Quarantine, Scope = AgentControlScope.Attribute("tenant", "acme"), Actor = "dana", Reason = "looks forged",
        });
        await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Quarantined);

        var html = await host.TextAsync($"{Page(run)}?tab=controls");
        Assert.Contains("Held by a quarantine.", html);
        Assert.Matches(@"<th class=""num"" title=""Runs this control holds now[^""]*"">runs</th>", html);
        Assert.Matches(@"looks forged</div></td>\s*<td class=""mono nowrap""[^>]*>[^<]*</td>\s*<td class=""num""[^>]*>1</td>", html);
    }

    [Fact]
    public async Task ALockedButton_HasNoForm_WhenTheDashboardPermissionDenies()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions { Action = action => action != AgentAction.Quarantine });
        var run = await host.StartAsync<PageWaitAgent>(Acme);
        await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Signal);

        var html = await host.TextAsync(Page(run));
        Assert.DoesNotContain($"action=\"{Page(run)}/quarantine\"", html);
        Assert.Contains($"action=\"{Page(run)}/disable\"", html);
        Assert.Contains("aria-disabled=\"true\" title=\"The dashboard's AuthorizeAgentAction denies you the Quarantine action.\"", html);
        Assert.Contains("(locked: The dashboard's AuthorizeAgentAction denies you the Quarantine action.)", html);
    }

    [Fact]
    public async Task ALockedButton_HasNoForm_WhenTheAgentsGateDenies()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions
        {
            Gates = gates =>
            {
                gates.AuthorizeQuarantine = null;
                gates.AuthorizeDrain = (_, _) => ValueTask.FromResult(false);
            },
        });
        var run = await host.StartAsync<PageWaitAgent>(Acme);
        await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Signal);

        var html = await host.TextAsync(Page(run));
        Assert.DoesNotContain($"action=\"{Page(run)}/quarantine\"", html);
        Assert.DoesNotContain($"action=\"{Page(run)}/drain\"", html);
        Assert.Contains($"action=\"{Page(run)}/cancel\"", html);
        Assert.Contains("title=\"AuthorizeQuarantine is not set on this host, so it denies every request.\"", html);
        Assert.Contains("title=\"AuthorizeDrain denied this request.\"", html);
    }

    public static TheoryData<string> Routes() => ["cancel", "quarantine", "disable", "drain", "lift", "release", "rerun", "budget"];

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task EachAction_AnswersForbidden_WithoutItsPermission_AndBadRequest_WithoutAntiforgery_AndChangesNothing(string route)
    {
        var action = route switch
        {
            "cancel" => AgentAction.Cancel,
            "quarantine" => AgentAction.Quarantine,
            "disable" => AgentAction.Disable,
            "drain" => AgentAction.Drain,
            "lift" => AgentAction.Lift,
            "release" => AgentAction.Release,
            "rerun" => AgentAction.Rerun,
            _ => AgentAction.SetBudget,
        };
        await using var denied = await PageHost.StartAsync(new PageHostOptions { Action = allowed => allowed != action });
        var (path, fields) = await ValidPostAsync(denied, route);
        var before = await StoreAsync(denied, path);
        var (cookie, token) = await denied.AntiforgeryAsync(Page(RunOf(path)));

        using var forbidden = await denied.PostAsync(path, cookie, token, fields);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        await using var open = await PageHost.StartAsync(new PageHostOptions());
        var (openPath, openFields) = await ValidPostAsync(open, route);
        var openBefore = await StoreAsync(open, openPath);
        using var bad = await open.PostAsync(openPath, "", "", openFields);
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        await Task.Delay(200);
        Assert.Equal(before, await StoreAsync(denied, path));
        Assert.Equal(openBefore, await StoreAsync(open, openPath));
    }

    [Theory]
    [InlineData("approve")]
    [InlineData("reject")]
    public async Task AnApproval_AnswersForbidden_ToACallerWhoMayNotViewAgents_AndBadRequest_WithoutAntiforgery(string route)
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions { DashboardAgents = false });
        var run = await host.StartAsync<PageRefundAgent>(Acme);
        var hash = (await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Approval)).Wait!.Approval!.ActionHash;
        using var forbidden = await host.PostAsync($"{Page(run)}/{route}", "", "", ("actionHash", hash), ("reason", "why"));
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        await using var open = await PageHost.StartAsync(new PageHostOptions());
        var other = await open.StartAsync<PageRefundAgent>(Acme);
        var otherHash = (await open.UntilAsync(other, r => r.Wait?.Reason == AgentWaitReason.Approval)).Wait!.Approval!.ActionHash;
        using var bad = await open.PostAsync($"{Page(other)}/{route}", "", "", ("actionHash", otherHash), ("reason", "why"));
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        await Task.Delay(200);
        Assert.Empty(host.Approvers);
        Assert.Empty(open.Approvers);
        Assert.Equal(AgentWaitReason.Approval, (await host.Agents.GetRunAsync(run))!.Wait?.Reason);
        Assert.Equal(AgentWaitReason.Approval, (await open.Agents.GetRunAsync(other))!.Wait?.Reason);
    }

    [Fact]
    public async Task AWorkflowThatIsARunSegment_LinksToItsRunPage_OnlyForACallerWhoMayViewTheRun()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await host.StartAsync<PageFanAgent>(Acme);
        var segment = Assert.Single((await host.DoneAsync(run)).Segments);
        var link = $"<a href=\"{Page(run)}\">segment of agent run <span class=\"mono\">{run.ToString("N")[..8]}</span></a>";

        Assert.Contains(link, await host.TextAsync($"/backwave/workflows/{segment}"));

        await using var filtered = await PageHost.StartAsync(new PageHostOptions
        {
            View = AgentViewAccess.Only(ScopeAttributes.From([new("tenant", "globex")])),
        });
        var hidden = await filtered.StartAsync<PageFanAgent>(Acme);
        var hiddenSegment = Assert.Single((await filtered.DoneAsync(hidden)).Segments);
        Assert.DoesNotContain("segment of agent run", await filtered.TextAsync($"/backwave/workflows/{hiddenSegment}"));

        foreach (var options in new[]
        {
            new PageHostOptions { DashboardAgents = false },
            new PageHostOptions { WorkflowsOnly = true },
            new PageHostOptions { Gates = gates => gates.AuthorizeViewRuns = null },
        })
        {
            await using var unset = await PageHost.StartAsync(options);
            var unlinked = await unset.StartAsync<PageFanAgent>(Acme);
            var unlinkedSegment = Assert.Single((await unset.DoneAsync(unlinked)).Segments);
            Assert.DoesNotContain("segment of agent run", await unset.TextAsync($"/backwave/workflows/{unlinkedSegment}"));
        }
    }

    [Fact]
    public async Task ThePage_DrawsTheGraphFromTheSteps_WhenTheGateDeniesTheDefinition_AndShowsNoBudget_WhenItDeniesTheBudgets()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions
        {
            Gates = gates => gates.AuthorizeViewRuns = (request, _) => ValueTask.FromResult(request is AgentOperatorRequest.ViewSlots),
        });
        var fan = await host.StartAsync<PageFanAgent>(Acme);
        await host.DoneAsync(fan);
        var refund = await host.StartAsync<PageRefundAgent>(Acme);
        await host.UntilAsync(refund, r => r.Wait?.Reason == AgentWaitReason.Approval);

        var graph = await host.TextAsync(Page(fan));
        foreach (var node in (string[])["Plan", "Look", "Merge"])
        {
            Assert.Contains($"href=\"{Page(fan)}?node=node%3A{node}\"", graph);
        }
        var page = await host.TextAsync(Page(refund));
        Assert.Contains("Waiting for a person to approve", page);
        Assert.DoesNotContain(PageRefundAgent.Unit, page);
        Assert.Contains("Hidden: AuthorizeViewRuns denies you the budgets of this run, so the page shows no budget meter and cannot set a budget.", page);
        Assert.Contains("AuthorizeBudget · not asked: the budgets are hidden", await host.TextAsync($"{Page(refund)}?tab=controls"));
    }

    [Fact]
    public async Task TheHoldCallout_AndTheControlsTab_NameTheHoldingControl_WhenTheGateAllowsTheExplainReadButNotTheList()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions
        {
            Gates = gates => gates.AuthorizeView = (request, _) => ValueTask.FromResult(request is not AgentOperatorRequest.List),
        });
        var run = await host.StartAsync<PageWaitAgent>(Acme);
        await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Signal);
        var quarantine = await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Quarantine, Scope = AgentControlScope.Run(run), Actor = "dana", Reason = "the signal looks forged",
        });
        await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Quarantined);
        var release = $"action=\"{Page(run)}/controls/{quarantine.ControlId:D}/release\"";

        var page = await host.TextAsync(Page(run));
        Assert.Contains("“the signal looks forged”", page);
        Assert.Contains(release, page);
        Assert.DoesNotContain("denies you the explain read", page);
        var controls = await host.TextAsync($"{Page(run)}?tab=controls");
        Assert.Contains(release, controls);
        Assert.Matches(@"the signal looks forged</div></td>\s*<td class=""mono nowrap""[^>]*>-</td>\s*<td class=""num""[^>]*>-</td>", controls);
    }

    [Fact]
    public async Task TheHoldCallout_AndTheControlsTab_SayTheExplainReadIsDenied_WhenAuthorizeViewDeniesIt()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions { Gates = gates => gates.AuthorizeView = (_, _) => ValueTask.FromResult(false) });
        var run = await host.StartAsync<PageWaitAgent>(Acme);
        await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Signal);
        await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Quarantine, Scope = AgentControlScope.Run(run), Actor = "dana", Reason = "the signal looks forged",
        });
        await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Quarantined);

        var page = await host.TextAsync(Page(run));
        Assert.Contains("<code>AuthorizeView</code> denies you the explain read, so the page cannot name the control that holds this run.", page);
        Assert.DoesNotContain("the signal looks forged", page);
        var controls = await host.TextAsync($"{Page(run)}?tab=controls");
        Assert.Contains("<code>AuthorizeView</code> denies you the explain read, so the page cannot list the controls that match this run.", controls);
        Assert.DoesNotContain("the signal looks forged", controls);
    }

    [Theory]
    [InlineData(false, "Hidden: AuthorizeViewRunState is not set on this host, so it denies state reads.")]
    [InlineData(true, "Hidden: AuthorizeViewRunState denies state reads for this run.")]
    public async Task TheStateTab_AndTheInspectorsStates_ShowTheGateSentence_WhileAuthorizeViewRunStateIsUnsetOrDenies(bool set, string sentence)
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions
        {
            Gates = gates => gates.AuthorizeViewRunState = set ? (_, _) => ValueTask.FromResult(false) : null,
        });
        var fan = await host.StartAsync<PageFanAgent>(Acme);
        await host.DoneAsync(fan);

        var state = await host.TextAsync($"{Page(fan)}?tab=state");
        Assert.Contains(sentence, state);
        Assert.DoesNotContain("found tariffs", state);
        var merge = await host.SlotAsync(fan, s => s.Node == "Merge");
        foreach (var tab in (string[])["diff", "in", "out"])
        {
            var inspector = await host.TextAsync($"{Page(fan)}?sel={merge.ExecutionId}&itab={tab}");
            Assert.Contains(sentence, inspector);
            Assert.DoesNotContain("found tariffs", inspector);
        }
    }

    [Fact]
    public async Task ARunWhoseAgentThisHostDoesNotRegister_ShowsAPage_ToACallerWhoMaySeeIt_AndIsNotFound_ToOneWhoMayNot()
    {
        var store = new InMemoryJobStore();
        Guid run;
        await using (var registers = await PageHost.StartAsync(new PageHostOptions { Store = store }))
        {
            run = await registers.StartAsync<PageFanAgent>(Acme);
            await registers.DoneAsync(run);
        }
        await using var host = await PageHost.StartAsync(new PageHostOptions { Store = store, FanAgent = false });
        var waiting = await host.StartAsync<PageWaitAgent>(Acme);
        await host.UntilAsync(waiting, r => r.Wait?.Reason == AgentWaitReason.Signal);
        var (cookie, token) = await host.AntiforgeryAsync(Page(waiting));

        var unregistered = await host.TextAsync(Page(run));
        Assert.Contains($"Agent run {run.ToString("N")[..8]}</h1>", unregistered);
        Assert.Contains("This host does not register agent <code class=\"ag-code--end\">page-fan</code>, so it cannot show this run.", unregistered);
        Assert.DoesNotContain("<form", unregistered);
        using var posted = await host.PostAsync(
            $"{Page(run)}/cancel", cookie, token, ("scope", "run"), ("reason", "why"), ("controlId", Guid.NewGuid().ToString("D")));
        Assert.Equal((HttpStatusCode.SeeOther, Page(run)), (posted.StatusCode, posted.Headers.Location?.OriginalString));
        Assert.Empty(await host.Operator.ListControlsAsync());

        await using var filtered = await PageHost.StartAsync(new PageHostOptions
        {
            Store = store, FanAgent = false, View = AgentViewAccess.Only(ScopeAttributes.From([new("tenant", "globex")])),
        });
        foreach (var id in (Guid[])[run, Guid.NewGuid()])
        {
            using var missing = await filtered.Http.GetAsync(Page(id));
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }
    }

    [Fact]
    public async Task TheGatePills_AskWithTheRealTarget_AndSaySoWhenThePageHasNone()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions
        {
            Gates = gates =>
            {
                gates.AuthorizeRelease = (request, _) => ValueTask.FromResult(request is AgentOperatorRequest.Release { Control: not null });
                gates.AuthorizeRerun = (request, _) => ValueTask.FromResult(request is AgentOperatorRequest.Rerun { ExecutionId: var id } && id != Guid.Empty);
            },
        });
        var run = await host.StartAsync<PageWaitAgent>(Acme);
        await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Signal);

        var before = await host.TextAsync($"{Page(run)}?tab=controls");
        Assert.Matches(@"ag-gate-pill--na"">\s*AuthorizeRelease · not asked: no quarantine matches this run</span>", before);
        Assert.Matches(Allowed("AuthorizeRerun"), before);
        await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Quarantine, Scope = AgentControlScope.Run(run), Actor = "dana", Reason = "why",
        });
        await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Quarantined);
        Assert.Matches(Allowed("AuthorizeRelease"), await host.TextAsync($"{Page(run)}?tab=controls"));

        static string Allowed(string gate) => $@"(?s)ag-gate-pill--ok"">(?:(?!ag-gate-pill).)*?{gate}</span>";
    }

    [Fact]
    public async Task TheStateGatePill_AsksAboutTheSlotWhoseOutputSetTheState_AsTheStateTabDoes_NotTheLastExecution()
    {
        Guid? last = null;
        await using var host = await PageHost.StartAsync(new PageHostOptions
        {
            MaxAttempts = 1,
            Gates = gates => gates.AuthorizeViewRunState = (request, _) =>
                ValueTask.FromResult(request is not AgentOperatorRequest.ViewSlotStates { ExecutionId: var id } || id != last),
        });
        var run = await host.StartAsync<PageBranchFailAgent>(Acme);
        last = (await host.DoneAsync(run)).History[^1].ExecutionId;

        var state = await host.TextAsync($"{Page(run)}?tab=state");
        Assert.DoesNotContain("Hidden: AuthorizeViewRunState", state);
        Assert.Contains("tariffs", state);
        Assert.Matches(@"(?s)ag-gate-pill--ok"">(?:(?!ag-gate-pill).)*?AuthorizeViewRunState</span>", await host.TextAsync($"{Page(run)}?tab=controls"));
    }

    [Fact]
    public async Task AFailedRun_NamesTheNodeWhoseFailEndedIt_NotABranchTheJoinTolerated()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions { MaxAttempts = 1 });
        var run = await host.StartAsync<PageJoinFailAgent>(Acme);
        Assert.Equal(AgentRunStatus.Failed, (await host.DoneAsync(run)).Status);
        Assert.Equal(AgentSlotStatus.Failed, (await host.SlotAsync(run, s => s.Branch == "dead")).Status);

        var html = await host.TextAsync(Page(run));
        Assert.Contains("<b>Gather</b> decided to fail the run.", html);
        Assert.DoesNotContain("dead-lettered after", html);

        var gather = await host.SlotAsync(run, s => s.Decision is AgentSlotDecision.Fail && s.Branch is null);
        var inspected = await host.TextAsync($"{Page(run)}?sel={gather.ExecutionId:D}");
        Assert.Contains("No state change: this step committed no state.", inspected);
        Assert.DoesNotContain("has not committed", inspected);
    }

    [Fact]
    public async Task AFailedRun_NamesTheMainLineNodeThatDeadLettered_AndOffersItsRerun_NotABranchThatDecidedToFail()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions { MaxAttempts = 1 });
        var run = await host.StartAsync<PageBranchFailAgent>(Acme);
        Assert.Equal(AgentRunStatus.Failed, (await host.DoneAsync(run)).Status);
        var ship = await host.SlotAsync(run, s => s.Node == "Ship");

        var html = await host.TextAsync(Page(run));
        Assert.Contains("The slot of <b>Ship</b> failed after 1 attempt.", html);
        var inspected = await host.TextAsync($"{Page(run)}?sel={ship.ExecutionId:D}&itab=diff");
        Assert.Contains("No state change: this execution failed before it committed.", inspected);
        Assert.Contains($"action=\"{Page(run)}/executions/{ship.ExecutionId:D}/rerun\"", html);
        Assert.Contains(">Rerun Ship</button>", html);
        Assert.DoesNotContain("decided to fail the run", html);
    }

    [Fact]
    public async Task ARunThatALimitEnded_SaysSo_AndOffersNoRerunOfAnEarlierDeadLetterThatARerunRecovered()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions { MaxAttempts = 1 });
        var run = await host.StartAsync<PageLimitAgent>(Acme);
        Assert.Equal(AgentRunStatus.Failed, (await host.DoneAsync(run)).Status);
        var flaky = await host.SlotAsync(run, s => s is { Node: "Flaky", Status: AgentSlotStatus.Failed });
        await host.Operator.RerunAsync(flaky.ExecutionId, "dana", "the carrier is back");
        var ended = await host.UntilAsync(run, r => r.Status == AgentRunStatus.Failed && r.FailureReason!.StartsWith("LimitExceeded", StringComparison.Ordinal));

        var html = await host.TextAsync(Page(run));
        Assert.DoesNotContain(">Rerun Flaky</button>", html);
        Assert.DoesNotContain("The slot of <b>Flaky</b>", html);
        Assert.Contains($"Failed: {ended.FailureReason}", html);
        Assert.Contains("A limit ended the run before <b>Spin</b> ran.", html);
    }

    [Fact]
    public async Task AFilteredCaller_OpensTheChildRunItsRunWaitsFor_BecauseTheChildKeepsEveryScopeAttributeOfItsParent()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions { View = AgentViewAccess.Only(Acme) });
        var run = await host.StartAsync<PageParentAgent>(Acme);
        var child = (await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Child)).Wait!.ChildRunId!.Value;
        await host.UntilAsync(child, r => r.Wait?.Reason == AgentWaitReason.Signal);

        var page = await host.TextAsync(Page(run));
        Assert.Contains($"href=\"{Page(child)}\">Open child run</a>", page);
        Assert.Contains($"href=\"{Page(child)}\">open →</a>", page);
        Assert.Equal(
            ["region=eu", "tenant=acme"],
            (await host.Agents.GetRunAsync(child))!.Attributes.Select(a => $"{a.Key}={a.Value}").Order(StringComparer.Ordinal));
        Assert.Contains("waits for signal <b>go</b>", await host.TextAsync(Page(child)));
    }

    [Fact]
    public async Task ASegmentLink_ShowsAStepOfThatSegment_InTheInspector()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await host.StartAsync<PageRollAgent>(Acme);
        var segments = (await host.DoneAsync(run)).Segments;
        Assert.True(segments.Count > 1);
        var first = (await host.Monitor.ListSlotsAsync(run, new AgentSlotQuery { Segment = segments[0] }))!.Slots.Select(s => s.ExecutionId).ToHashSet();

        var html = await host.TextAsync($"{Page(run)}?segment={segments[0]:D}");
        Assert.Contains($"segment 1 of {segments.Count}", html);
        Assert.Contains("<span class=\"annotation\">segment</span><b>1</b>", html);
        Assert.Contains(Guid.Parse(InspectedExecution().Match(html).Groups[1].Value), first);
    }

    [Fact]
    public async Task ANodeFilterThatNamesNoGraphNode_IsDropped()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await host.StartAsync<PageFanAgent>(Acme);
        await host.DoneAsync(run);

        var unknown = await host.TextAsync($"{Page(run)}?node=node%3ANope");
        Assert.DoesNotContain("showing visits of", unknown);
        Assert.DoesNotContain("Nope", unknown);
        Assert.DoesNotMatch("class=\"[^\"]*ag-is-dim", unknown);
        var look = await host.TextAsync($"{Page(run)}?node=node%3ALook");
        Assert.Contains("showing visits of Look", look);
        Assert.Matches("class=\"[^\"]*ag-is-dim", look);
    }

    private static async Task<(string Path, (string, string)[] Fields)> ValidPostAsync(PageHost host, string route)
    {
        switch (route)
        {
            case "rerun":
                var slow = await host.StartAsync<PageSlowAgent>(Acme);
                var work = await host.UntilSlotAsync(slow, s => s is { Node: "Work", Status: AgentSlotStatus.Running });
                return ($"{Page(slow)}/executions/{work.ExecutionId:D}/rerun", [("reason", "it hangs")]);
            case "budget":
                var refund = await host.StartAsync<PageRefundAgent>(Acme);
                await host.UntilAsync(refund, r => r.Wait?.Reason == AgentWaitReason.Approval);
                var budget = Assert.Single((await host.Monitor.GetRunBudgetsAsync(refund))!);
                return ($"{Page(refund)}/budget", [
                    ("budget", $"{budget.Scope.Key}={budget.Scope.Value}/{budget.Unit}"), ("limit", "90000"), ("reason", "why"),
                    ("formId", Guid.NewGuid().ToString("D")),
                ]);
        }
        var run = await host.StartAsync<PageWaitAgent>(Acme);
        await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Signal);
        if (route is "lift" or "release")
        {
            var control = await host.Operator.ApplyControlAsync(new AgentControlRequest
            {
                Verb = route == "lift" ? ControlVerb.Disable : ControlVerb.Quarantine, Scope = AgentControlScope.Run(run), Actor = "dana", Reason = "why",
            });
            return ($"{Page(run)}/controls/{control.ControlId:D}/{route}", []);
        }
        return ($"{Page(run)}/{route}", [("scope", "run"), ("reason", "why"), ("controlId", Guid.NewGuid().ToString("D"))]);
    }

    private static async Task<string> StoreAsync(PageHost host, string path)
    {
        var run = RunOf(path);
        var members = path.EndsWith("/rerun", StringComparison.Ordinal) ? (await host.Store.GetWorkflowAsync(run))!.Members.Count : 0;
        var controls = string.Join(",", (await host.Operator.ListControlsAsync()).Select(c => c.ControlId));
        var budgets = string.Join(",", ((await host.Monitor.GetRunBudgetsAsync(run)) ?? []).Select(b => b.Limit));
        return $"{members} members; controls {controls}; budgets {budgets}";
    }

    private static Guid RunOf(string path) => Guid.Parse(path.Split('/')[4]);

    private static string Page(Guid runId) => $"/backwave/agents/runs/{runId:D}";

    [GeneratedRegex("<span class=\"mono ag-id\" title=\"([0-9a-f-]{36})\">exec ")]
    private static partial Regex InspectedExecution();
}

internal sealed record PageHostOptions
{
    public bool DashboardAgents { get; init; } = true;

    public AgentViewAccess View { get; init; } = AgentViewAccess.Everything;

    public Func<HttpContext, AgentViewAccess?>? ViewFor { get; init; }

    public Func<AgentAction, bool> Action { get; init; } = _ => true;

    public bool Approve { get; init; } = true;

    public bool Sensitive { get; init; } = true;

    public GovernanceAccess? Audit { get; init; } = GovernanceAccess.Everything with { ViewSensitiveData = true };

    public Action<AgentControlGates>? Gates { get; init; }

    public TimeSpan LiveRefresh { get; init; } = TimeSpan.FromSeconds(2);

    public IJobStore? Store { get; init; }

    public bool PreserveExecutionContext { get; init; }

    public bool FanAgent { get; init; } = true;

    public int? MaxAttempts { get; init; }

    public Action<GovernanceBuilder>? Governance { get; init; }

    public bool WorkflowsOnly { get; init; }

    public Action<AgentsBuilder>? Agents { get; init; }
}

internal sealed record PageForm(string Action, string Cookie, IReadOnlyDictionary<string, string> Hidden, IReadOnlyList<string> Options);

internal sealed partial class PageHost : IAsyncDisposable
{
    private const string Queue = "page";
    private readonly WebApplication _app;

    private PageHost(WebApplication app, IJobStore store, ConcurrentQueue<string> approvers)
    {
        _app = app;
        Store = store;
        Approvers = approvers;
        Http = app.GetTestClient();
        Http.DefaultRequestHeaders.Add("Accept", "text/html");
    }

    public HttpClient Http { get; }

    public IAgentClient Agents => _app.Services.GetRequiredService<IAgentClient>();

    public AgentOperator Operator => _app.Services.GetRequiredService<AgentOperator>();

    public AgentMonitor Monitor => _app.Services.GetRequiredService<AgentMonitor>();

    public IJobStore Store { get; }

    public ConcurrentQueue<string> Approvers { get; }

    public static async Task<PageHost> StartAsync(PageHostOptions options)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer(server => server.PreserveExecutionContext = options.PreserveExecutionContext);
        builder.Services.AddAntiforgery();
        var store = options.Store ?? new InMemoryJobStore();
        var approvers = new ConcurrentQueue<string>();
        builder.Services.AddBackWave(backwave => backwave
            .UseStore(store)
            .AddWorkerGroup(new WorkerGroupOptions
            {
                Name = "agents",
                Policy = new DispatchPolicy.Strict([Queue]),
                PollInterval = TimeSpan.FromMilliseconds(20),
                RetryPolicy = new RetryPolicy
                {
                    MaxAttempts = options.MaxAttempts ?? RetryPolicy.Default.MaxAttempts, Backoff = _ => TimeSpan.FromMilliseconds(20),
                },
            }));
        builder.Services.AddBackWavePro(license: null);
        builder.Services.UseAgents(agents =>
        {
            agents.Queue = Queue;
            var gates = agents.Controls;
            gates.AuthorizeCancel = gates.AuthorizeQuarantine = gates.AuthorizeDisable = gates.AuthorizeDrain =
                gates.AuthorizeRevoke = gates.AuthorizeRelease = gates.AuthorizeBudget = gates.AuthorizeRerun = gates.AuthorizeView =
                    gates.AuthorizeViewRuns = gates.AuthorizeViewRunState = (_, _) => ValueTask.FromResult(true);
            gates.AuthorizeViewGovernance = (_, _) => ValueTask.FromResult<GovernanceAccess?>(GovernanceAccess.Everything with { ViewSensitiveData = true });
            options.Gates?.Invoke(gates);
            if (options.FanAgent)
            {
                agents.Add<PageFanAgent>(o => o.Json(PageJson.Default));
            }
            agents
                .Add<PageWaitAgent>(o => o.Json(PageJson.Default))
                .Add<PageJoinFailAgent>(o => o.Json(PageJson.Default))
                .Add<PageFailAgent>(o => o.Json(PageJson.Default))
                .Add<PageSkipAgent>(o => o.Json(PageJson.Default))
                .Add<PageBranchFailAgent>(o => o.Json(PageJson.Default))
                .Add<PageParentAgent>(o => o.Json(PageJson.Default))
                .Add<PageTreeAgent>(o => o.Json(PageJson.Default))
                .Add<PageBroodAgent>(o => o.Json(PageJson.Default))
                .Add<PageRollAgent>(o => o.Json(PageJson.Default).Limits(l => l.NodesPerSegment = PageRollAgent.NodesPerSegment))
                .Add<PageLimitAgent>(o => o.Json(PageJson.Default).Limits(l => l.MaxNodeExecutions = PageLimitAgent.MaxNodeExecutions))
                .Add<PageSlowAgent>(o => o.Json(PageJson.Default))
                .Add<PageLaterAgent>(o => o.Json(PageJson.Default))
                .Add<PageStubbornAgent>(o => o.Json(PageJson.Default))
                .Add<PageLaneWaitAgent>(o => o.Json(PageJson.Default))
                .Add<PageRefundAgent>(o => o.Json(PageJson.Default).Budget(PageRefundAgent.Unit, BudgetMode.Hard, PageRefundAgent.Budget))
                .UseGovernance(governance =>
                {
                    governance
                        .Effect<PageRefund, PageReceipt, PageRefundHandler>()
                        .Policy<PageRefund>("page-refund", request => request.Approver is not null
                            ? PolicyDecision.Allow
                            : PolicyDecision.RequireApproval("a refund over 50.00 needs a person"))
                        .Spend<PageRefund, PageReceipt>(PageRefundAgent.Unit, refund => (long)(refund.Amount * 100))
                        .CheckApprover((request, _) =>
                        {
                            approvers.Enqueue(request.Approver);
                            return ValueTask.FromResult(true);
                        });
                    options.Governance?.Invoke(governance);
                });
            options.Agents?.Invoke(agents);
        });
        if (options.WorkflowsOnly)
        {
            builder.Services.AddBackWaveDashboardExtension<WorkflowDashboardExtension>();
        }
        else if (options.DashboardAgents)
        {
            builder.Services.AddBackWaveProDashboard(agents =>
            {
                agents.AuthorizeViewAgents = http => ValueTask.FromResult(options.ViewFor is { } viewFor ? viewFor(http) : options.View);
                agents.AuthorizeAgentAction = (_, action) => ValueTask.FromResult(options.Action(action));
                agents.AuthorizeApprove = (_, _) => ValueTask.FromResult(options.Approve);
                agents.AuthorizeViewAgentGovernance = _ => ValueTask.FromResult(options.Audit);
            });
        }
        else
        {
            builder.Services.AddBackWaveProDashboard();
        }

        var app = builder.Build();
        app.UseBackWaveDashboard("/backwave", new BackWaveDashboardOptions
        {
            AuthorizeView = _ => ValueTask.FromResult(true),
            AuthorizeViewSensitiveData = _ => ValueTask.FromResult(options.Sensitive),
            LiveRefreshInterval = options.LiveRefresh,
        });
        await app.StartAsync();
        return new PageHost(app, store, approvers);
    }

    public ValueTask<Guid> StartAsync<TAgent>(ScopeAttributes attributes, string? subject = null)
        where TAgent : IAgent<PageState>
        => Agents.StartAsync<TAgent, PageState>(
            new PageState("tariffs", null, [], null),
            new AgentStartOptions { Attributes = attributes, Subject = subject, Principal = "carol" });

    public async Task<AgentRun> UntilAsync(Guid runId, Func<AgentRun, bool> reached)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            if (await Agents.GetRunAsync(runId, timeout.Token) is { } run && reached(run))
            {
                return run;
            }
            await Task.Delay(20, timeout.Token);
        }
    }

    public async Task<AgentRun> DoneAsync(Guid runId)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        return await Agents.WaitAsync(runId, TimeSpan.FromMilliseconds(20), timeout.Token);
    }

    public async Task<AgentSlotView> SlotAsync(Guid runId, Func<AgentSlotView, bool> match)
        => (await Monitor.ListSlotsAsync(runId))!.Slots.Single(match);

    public async Task<AgentSlotView> UntilSlotAsync(Guid runId, Func<AgentSlotView, bool> match)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            if ((await Monitor.ListSlotsAsync(runId, cancellationToken: timeout.Token))?.Slots.FirstOrDefault(match) is { } slot)
            {
                return slot;
            }
            await Task.Delay(20, timeout.Token);
        }
    }

    public async Task<string> TextAsync(string path)
    {
        using var response = await Http.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
    }

    public async Task<(string Cookie, string Token)> AntiforgeryAsync(string path)
    {
        using var get = await Http.GetAsync(path);
        get.Headers.TryGetValues("Set-Cookie", out var setCookies);
        var cookie = (setCookies ?? []).FirstOrDefault(c => c.Contains(".AspNetCore.Antiforgery"))?.Split(';')[0] ?? "";
        var html = await get.Content.ReadAsStringAsync();
        var token = TokenPattern().Match(html).Groups[1].Value;
        Assert.NotEmpty(token);
        return (cookie, token);
    }

    public async Task<PageForm> FormAsync(string path, string action)
    {
        using var get = await Http.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        get.Headers.TryGetValues("Set-Cookie", out var setCookies);
        var cookie = (setCookies ?? []).FirstOrDefault(c => c.Contains(".AspNetCore.Antiforgery"))?.Split(';')[0] ?? "";
        var html = await get.Content.ReadAsStringAsync();
        var start = html.IndexOf($"<form method=\"post\" action=\"{action}\">", StringComparison.Ordinal);
        Assert.True(start >= 0, $"The page has no form that posts to {action}.");
        var form = html[start..html.IndexOf("</form>", start, StringComparison.Ordinal)];
        return new PageForm(
            action,
            cookie,
            HiddenPattern().Matches(form).ToDictionary(m => m.Groups[1].Value, m => WebUtility.HtmlDecode(m.Groups[2].Value)),
            [.. OptionPattern().Matches(form).Select(m => WebUtility.HtmlDecode(m.Groups[1].Value))]);
    }

    public Task<HttpResponseMessage> PostFormAsync(PageForm form, params (string Name, string Value)[] fields)
        => PostAsync(form.Action, form.Cookie, "", [.. form.Hidden.Where(h => fields.All(f => f.Name != h.Key)).Select(h => (h.Key, h.Value)), .. fields]);

    public Task<HttpResponseMessage> PostAsync(string path, string cookie, string token, params (string Name, string Value)[] fields)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path);
        if (cookie.Length > 0)
        {
            request.Headers.Add("Cookie", cookie);
        }
        var form = fields.Select(f => KeyValuePair.Create(f.Name, f.Value)).ToList();
        if (token.Length > 0)
        {
            form.Add(KeyValuePair.Create("__RequestVerificationToken", token));
        }
        request.Content = new FormUrlEncodedContent(form);
        return Http.SendAsync(request);
    }

    public async ValueTask DisposeAsync()
    {
        Http.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    [GeneratedRegex("name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"")]
    private static partial Regex TokenPattern();

    [GeneratedRegex("<input type=\"hidden\" name=\"([^\"]+)\" value=\"([^\"]*)\"")]
    private static partial Regex HiddenPattern();

    [GeneratedRegex("<option value=\"([^\"]*)\"")]
    private static partial Regex OptionPattern();
}
