using System.Net;
using System.Text.RegularExpressions;
using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Pro.Dashboard.Tests;

public sealed class AgentRunPageActionTests
{
    private static readonly ScopeAttributes Acme = ScopeAttributes.From([new("tenant", "acme")]);

    [Theory]
    [InlineData("cancel", ControlVerb.Cancel)]
    [InlineData("quarantine", ControlVerb.Quarantine)]
    [InlineData("disable", ControlVerb.Disable)]
    [InlineData("drain", ControlVerb.Drain)]
    public async Task AControlForm_AppliesItsControl_ToTheChosenScope(string route, ControlVerb verb)
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await WaitingAsync(host);
        var form = await host.FormAsync(Page(run), $"{Page(run)}/{route}");

        using var posted = await host.PostFormAsync(form, ("scope", "attribute:tenant"), ("reason", "refunds look wrong"));

        AssertRedirect(posted, $"{Page(run)}?notice=applied");
        var control = Assert.Single(await host.Operator.ListControlsAsync());
        Assert.Equal(
            (verb, AgentControlScope.Attribute("tenant", "acme"), "refunds look wrong", "dashboard", form.Hidden["controlId"]),
            (control.Verb, control.Scope, control.Reason, control.Actor, control.ControlId.ToString("D")));
        var page = await host.TextAsync($"{Page(run)}?notice=applied");
        Assert.Matches("The control is applied. This run (is held now|ended as Cancelled|ended as Drained|sees it at its next node start)\\.", page);
        Assert.DoesNotContain("Its runs", page);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("quarantine")]
    [InlineData("disable")]
    [InlineData("drain")]
    public async Task AControlForm_ChangesNothing_WhenItsAgentsGateDenies(string route)
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions
        {
            Gates = gates =>
            {
                Func<AgentOperatorRequest, CancellationToken, ValueTask<bool>> deny = (_, _) => ValueTask.FromResult(false);
                _ = route switch
                {
                    "cancel" => gates.AuthorizeCancel = deny,
                    "quarantine" => gates.AuthorizeQuarantine = deny,
                    "disable" => gates.AuthorizeDisable = deny,
                    _ => gates.AuthorizeDrain = deny,
                };
            },
        });
        var run = await WaitingAsync(host);
        var (cookie, token) = await host.AntiforgeryAsync(Page(run));

        using var posted = await host.PostAsync(
            $"{Page(run)}/{route}", cookie, token, ("scope", "run"), ("reason", "why"), ("controlId", Guid.NewGuid().ToString("D")));

        AssertRedirect(posted, $"{Page(run)}?notice=denied");
        Assert.Empty(await host.Operator.ListControlsAsync());
        Assert.Contains("An Agents gate denied this action. Nothing changed.", await host.TextAsync($"{Page(run)}?notice=denied"));
    }

    [Fact]
    public async Task AControlForm_RefusesAScopeThePageDoesNotOffer_AMissingReason_AndAMissingControlId()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await WaitingAsync(host);
        var form = await host.FormAsync(Page(run), $"{Page(run)}/cancel");

        using var scope = await host.PostFormAsync(form, ("scope", "attribute:region"), ("reason", "why"));
        AssertRedirect(scope, $"{Page(run)}?notice=scope");
        using var reason = await host.PostFormAsync(form, ("scope", "run"), ("reason", "  "), ("tab", "controls"));
        AssertRedirect(reason, $"{Page(run)}?notice=reason&tab=controls");
        using var stale = await host.PostAsync(form.Action, form.Cookie, form.Hidden["__RequestVerificationToken"], ("scope", "run"), ("reason", "why"));
        AssertRedirect(stale, $"{Page(run)}?notice=form");
        Assert.Empty(await host.Operator.ListControlsAsync());
    }

    [Fact]
    public async Task ASecondSubmitOfTheSameControlForm_AppliesNoSecondControl()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await WaitingAsync(host);
        var form = await host.FormAsync(Page(run), $"{Page(run)}/disable");

        using var first = await host.PostFormAsync(form, ("scope", "run"), ("reason", "pause it"));
        using var second = await host.PostFormAsync(form, ("scope", "run"), ("reason", "pause it"));

        AssertRedirect(first, $"{Page(run)}?notice=applied");
        AssertRedirect(second, $"{Page(run)}?notice=applied");
        Assert.Equal(form.Hidden["controlId"], Assert.Single(await host.Operator.ListControlsAsync()).ControlId.ToString("D"));
    }

    [Fact]
    public async Task AControlForm_ThatNamesTheIdOfAnotherControl_SaysTheFormIsOutOfDate_AndLeavesThatControlAsItWas()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await WaitingAsync(host);
        var other = await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Disable, Scope = AgentControlScope.Definition("page-fan"), Actor = "dana", Reason = "pause the fan-outs",
        });
        var form = await host.FormAsync(Page(run), $"{Page(run)}/disable");

        using var posted = await host.PostFormAsync(form, ("controlId", other.ControlId.ToString("D")), ("scope", "run"), ("reason", "take it over"));

        AssertRedirect(posted, $"{Page(run)}?notice=form");
        var stored = Assert.Single(await host.Operator.ListControlsAsync());
        Assert.Equal(
            (other.ControlId, ControlVerb.Disable, AgentControlScope.Definition("page-fan"), "dana", "pause the fan-outs"),
            (stored.ControlId, stored.Verb, stored.Scope, stored.Actor, stored.Reason));
    }

    [Fact]
    public async Task AControlFormSentAgainWithAnotherReason_SaysTheFormIsOutOfDate_AndKeepsTheFirstControl()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await WaitingAsync(host);
        var form = await host.FormAsync(Page(run), $"{Page(run)}/disable");

        using var first = await host.PostFormAsync(form, ("scope", "run"), ("reason", "pause it"));
        using var again = await host.PostFormAsync(form, ("scope", "run"), ("reason", "pause it, it looks wrong"));

        AssertRedirect(first, $"{Page(run)}?notice=applied");
        AssertRedirect(again, $"{Page(run)}?notice=form");
        Assert.Equal("pause it", Assert.Single(await host.Operator.ListControlsAsync()).Reason);
        Assert.Contains("The form is out of date. Reload the page and try again. Nothing changed.", await host.TextAsync($"{Page(run)}?notice=form"));
    }

    [Fact]
    public async Task ASecondSubmitOfTheSameBudgetForm_RecordsOneChange_AndTheSameFormWithAnotherLimitRecordsItsOwn()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions
        {
            Governance = governance => governance.Budget(AgentBudgetScope.Global, PageRefundAgent.Unit, BudgetMode.Hard, 10_000),
        });
        await host.Operator.SetBudgetAsync(new AgentBudgetRequest
        {
            Scope = AgentBudgetScope.Global, Unit = PageRefundAgent.Unit, Mode = BudgetMode.Hard, Limit = 10_000, Actor = "dana",
        });
        var run = await host.StartAsync<PageRefundAgent>(Acme);
        var hash = (await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Approval)).Wait!.Approval!.ActionHash;
        await host.Agents.ApproveAsync(run, hash, "bob");
        await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.BudgetExhausted);
        var form = await host.FormAsync(Page(run), $"{Page(run)}/budget");
        var line = form.Options.Single(o => o.StartsWith("$run=", StringComparison.Ordinal));

        foreach (var limit in (string[])["90000", "90000", "95000"])
        {
            using var posted = await host.PostFormAsync(form, ("budget", line), ("limit", limit), ("reason", "a bigger order"));
            AssertRedirect(posted, $"{Page(run)}?notice=budget");
        }

        var records = await ((IGovernanceAuditStore)host.Store).ListGovernanceRecordsAsync(
            new GovernanceRecordQuery { RunId = run, Kind = GovernanceRecordKind.BudgetEvent });
        Assert.Equal(2, records.Count(r => r.Record.ReasonCode == "budget-set"));
        using var stale = await host.PostFormAsync(form, ("formId", ""), ("budget", line), ("limit", "99000"), ("reason", "more"));
        AssertRedirect(stale, $"{Page(run)}?notice=form");
    }

    [Fact]
    public async Task AQuarantinedSignalWait_ShowsItsHold_AndTheReleaseFormReleasesIt()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await WaitingAsync(host);
        var quarantine = await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Quarantine,
            Scope = AgentControlScope.Run(run),
            Actor = "dana",
            Reason = "the signal looks forged",
        });
        await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Quarantined);

        var page = await host.TextAsync(Page(run));
        Assert.Contains("the signal looks forged", page);
        Assert.Contains($"action=\"{Page(run)}/controls/{quarantine.ControlId:D}/release\"", page);
        var (cookie, token) = await host.AntiforgeryAsync(Page(run));

        using var posted = await host.PostAsync($"{Page(run)}/controls/{quarantine.ControlId:D}/release", cookie, token);

        AssertRedirect(posted, $"{Page(run)}?notice=released");
        Assert.Empty(await host.Operator.ListControlsAsync());
        Assert.Equal(AgentWaitReason.Signal, (await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Signal)).Wait!.Reason);
    }

    [Fact]
    public async Task TheReleaseForm_ChangesNothing_WhenAuthorizeReleaseDenies()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions { Gates = gates => gates.AuthorizeRelease = (_, _) => ValueTask.FromResult(false) });
        var run = await WaitingAsync(host);
        var quarantine = await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Quarantine, Scope = AgentControlScope.Run(run), Actor = "dana", Reason = "why",
        });
        var (cookie, token) = await host.AntiforgeryAsync(Page(run));

        using var posted = await host.PostAsync($"{Page(run)}/controls/{quarantine.ControlId:D}/release", cookie, token);

        AssertRedirect(posted, $"{Page(run)}?notice=denied");
        Assert.Equal(quarantine.ControlId, Assert.Single(await host.Operator.ListControlsAsync()).ControlId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheLiftForm_LiftsADisable_UnlessAuthorizeDisableDenies(bool allowed)
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions
        {
            Gates = gates => gates.AuthorizeDisable = (request, _) => ValueTask.FromResult(allowed || request is AgentOperatorRequest.Apply),
        });
        var run = await WaitingAsync(host);
        var disable = await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Disable, Scope = AgentControlScope.Run(run), Actor = "dana", Reason = "why",
        });
        var (cookie, token) = await host.AntiforgeryAsync($"{Page(run)}?tab=controls");

        using var posted = await host.PostAsync($"{Page(run)}/controls/{disable.ControlId:D}/lift", cookie, token, ("tab", "controls"));

        AssertRedirect(posted, $"{Page(run)}?notice={(allowed ? "lifted" : "denied")}&tab=controls");
        Assert.Equal(allowed ? [] : [disable.ControlId], (await host.Operator.ListControlsAsync()).Select(c => c.ControlId));
    }

    [Fact]
    public async Task AnActionPostedFromALaterAuditPage_ReturnsToThatPage()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await WaitingAsync(host);
        var disable = await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Disable, Scope = AgentControlScope.Run(run), Actor = "dana", Reason = "why",
        });
        var (cookie, token) = await host.AntiforgeryAsync($"{Page(run)}?tab=audit&after=2");

        using var posted = await host.PostAsync(
            $"{Page(run)}/controls/{disable.ControlId:D}/lift", cookie, token, ("tab", "audit"), ("after", "2"));

        AssertRedirect(posted, $"{Page(run)}?notice=lifted&tab=audit&after=2");
    }

    [Theory]
    [InlineData("execution", "&sel={sel}&node=start&itab=in&system=1&steps=all")]
    [InlineData("timeline", "&tab=timeline&sel={sel}&itab=in&system=1&steps=all&compress=0")]
    [InlineData("state", "&tab=state&sel={sel}")]
    [InlineData("audit", "&tab=audit&sel={sel}&after=2")]
    [InlineData("controls", "&tab=controls&sel={sel}")]
    public async Task AnActionPostedFromEachTab_ReturnsToThatTab_KeepingTheSelectionAndEveryViewParameterThatTabReads(string tab, string back)
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await WaitingAsync(host);
        var sel = (await host.Monitor.ListSlotsAsync(run))!.Slots[0].ExecutionId.ToString("D");
        var form = await host.FormAsync(
            $"{Page(run)}?tab={tab}&sel={sel}&node=start&itab=in&system=1&steps=all&after=2&compress=0", $"{Page(run)}/quarantine");

        using var posted = await host.PostFormAsync(form, ("scope", "run"), ("reason", "looks wrong"));

        AssertRedirect(posted, $"{Page(run)}?notice=applied{back.Replace("{sel}", sel, StringComparison.Ordinal)}");
    }

    [Fact]
    public async Task TheLiftForm_RefusesAControlThatDoesNotMatchThisRun()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await WaitingAsync(host);
        var other = await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Disable, Scope = AgentControlScope.Definition("page-fan"), Actor = "dana", Reason = "why",
        });
        var (cookie, token) = await host.AntiforgeryAsync(Page(run));

        using var posted = await host.PostAsync($"{Page(run)}/controls/{other.ControlId:D}/lift", cookie, token);

        AssertRedirect(posted, $"{Page(run)}?notice=control-not-matching");
        Assert.Equal(other.ControlId, Assert.Single(await host.Operator.ListControlsAsync()).ControlId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheRerunForm_RerunsARunningNode_UnlessAuthorizeRerunDenies(bool allowed)
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions
        {
            Gates = gates => gates.AuthorizeRerun = (_, _) => ValueTask.FromResult(allowed),
        });
        var run = await host.StartAsync<PageSlowAgent>(Acme);
        var work = await host.UntilSlotAsync(run, s => s is { Node: "Work", Status: AgentSlotStatus.Running });
        var (cookie, token) = await host.AntiforgeryAsync(Page(run));

        using var posted = await host.PostAsync($"{Page(run)}/executions/{work.ExecutionId:D}/rerun", cookie, token, ("reason", "it hangs"));

        AssertRedirect(posted, $"{Page(run)}?notice={(allowed ? "rerun" : "denied")}&sel={work.ExecutionId:D}");
        if (allowed)
        {
            await host.UntilSlotAsync(run, s => s.RerunOf == work.ExecutionId);
        }
        else
        {
            await Task.Delay(200);
            Assert.DoesNotContain((await host.Monitor.ListSlotsAsync(run))!.Slots, s => s.RerunOf is not null);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheBudgetForm_SetsTheRunsLimit_UnlessAuthorizeBudgetDenies(bool allowed)
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions
        {
            Gates = gates => gates.AuthorizeBudget = (_, _) => ValueTask.FromResult(allowed),
        });
        var run = await host.StartAsync<PageRefundAgent>(Acme);
        await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Approval);
        var budget = Assert.Single((await host.Monitor.GetRunBudgetsAsync(run))!);
        var (cookie, token) = await host.AntiforgeryAsync(Page(run));

        using var posted = await host.PostAsync(
            $"{Page(run)}/budget", cookie, token,
            ("budget", $"{budget.Scope.Key}={budget.Scope.Value}/{budget.Unit}"), ("limit", "90000"), ("reason", "a bigger order"),
            ("formId", Guid.NewGuid().ToString("D")));

        AssertRedirect(posted, $"{Page(run)}?notice={(allowed ? "budget" : "denied")}");
        Assert.Equal(allowed ? 90_000 : PageRefundAgent.Budget, Assert.Single((await host.Monitor.GetRunBudgetsAsync(run))!).Limit);
    }

    [Theory]
    [InlineData("approve", "approved", "refunded")]
    [InlineData("reject", "rejected", "not refunded")]
    public async Task TheApprovalForms_AnswerThePendingApproval_AsTheDashboardsActor(string route, string notice, string outcome)
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await host.StartAsync<PageRefundAgent>(Acme);
        var waiting = await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Approval);
        var hash = waiting.Wait!.Approval!.ActionHash;
        var (cookie, token) = await host.AntiforgeryAsync(Page(run));

        using var stale = await host.PostAsync($"{Page(run)}/{route}", cookie, token, ("actionHash", "not-the-hash"), ("reason", "ok"));
        AssertRedirect(stale, $"{Page(run)}?notice=approval-gone");
        using var posted = await host.PostAsync($"{Page(run)}/{route}", cookie, token, ("actionHash", hash), ("reason", "ok"));

        AssertRedirect(posted, $"{Page(run)}?notice={notice}");
        var done = await host.DoneAsync(run);
        Assert.Equal((AgentRunStatus.Completed, outcome), (done.Status, done.State.GetProperty("note").GetString()));
        Assert.Equal(["dashboard"], host.Approvers.Distinct());
    }

    [Fact]
    public async Task TheApprovalForms_ChangeNothing_WhenAuthorizeApproveDenies()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions { Approve = false });
        var run = await host.StartAsync<PageRefundAgent>(Acme);
        var waiting = await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Approval);
        var page = await host.TextAsync(Page(run));
        Assert.DoesNotContain($"action=\"{Page(run)}/approve\"", page);
        Assert.Contains("The dashboard's AuthorizeApprove does not allow you to answer this approval.", page);
        var (cookie, token) = await host.AntiforgeryAsync(Page(run));

        using var posted = await host.PostAsync($"{Page(run)}/approve", cookie, token, ("actionHash", waiting.Wait!.Approval!.ActionHash));

        AssertRedirect(posted, $"{Page(run)}?notice=approve-denied");
        await Task.Delay(200);
        Assert.Equal(AgentWaitReason.Approval, (await host.Agents.GetRunAsync(run))!.Wait?.Reason);
    }

    [Fact]
    public async Task AFormPost_ForARunOutsideTheViewFilter_RedirectsToThePage_AndChangesNothing()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions
        {
            View = AgentViewAccess.Only(ScopeAttributes.From([new("tenant", "globex")])),
        });
        var hidden = await WaitingAsync(host);
        var shown = await host.StartAsync<PageWaitAgent>(ScopeAttributes.From([new("tenant", "globex")]));
        await host.UntilAsync(shown, r => r.Wait?.Reason == AgentWaitReason.Signal);
        var (cookie, token) = await host.AntiforgeryAsync(Page(shown));

        using var posted = await host.PostAsync(
            $"{Page(hidden)}/cancel", cookie, token, ("scope", "run"), ("reason", "why"), ("controlId", Guid.NewGuid().ToString("D")));

        AssertRedirect(posted, Page(hidden));
        Assert.Empty(await host.Operator.ListControlsAsync());
        using var page = await host.Http.GetAsync(Page(hidden));
        Assert.Equal(HttpStatusCode.NotFound, page.StatusCode);
    }

    [Fact]
    public async Task AFilteredCaller_IsOfferedOnlyScopesInsideItsFilter_AndACraftedPostOfAnyOtherChangesNothing()
    {
        var acmeEu = ScopeAttributes.From([new("tenant", "acme"), new("region", "eu")]);
        await using var open = await PageHost.StartAsync(new PageHostOptions());
        var shown = await WaitingAsync(open, acmeEu);
        Assert.Equal(
            ["run", "attribute:region", "attribute:tenant", "agent"],
            (await open.FormAsync(Page(shown), $"{Page(shown)}/cancel")).Options);

        await using var host = await PageHost.StartAsync(new PageHostOptions { View = AgentViewAccess.Only(Acme) });
        var run = await WaitingAsync(host, acmeEu);
        var globex = await WaitingAsync(host, ScopeAttributes.From([new("tenant", "globex")]));
        var form = await host.FormAsync(Page(run), $"{Page(run)}/cancel");
        Assert.Equal(["run", "attribute:tenant"], form.Options);

        foreach (var scope in (string[])["agent", "attribute:region"])
        {
            using var posted = await host.PostFormAsync(form, ("scope", scope), ("reason", "why"));
            AssertRedirect(posted, $"{Page(run)}?notice=scope");
        }
        Assert.Empty(await host.Operator.ListControlsAsync());
        await Task.Delay(200);
        Assert.Equal(AgentWaitReason.Signal, (await host.Agents.GetRunAsync(globex))!.Wait?.Reason);

        using var inside = await host.PostFormAsync(form, ("scope", "attribute:tenant"), ("reason", "why"));
        AssertRedirect(inside, $"{Page(run)}?notice=applied");
        Assert.Equal(AgentControlScope.Attribute("tenant", "acme"), Assert.Single(await host.Operator.ListControlsAsync()).Scope);
    }

    [Fact]
    public async Task AFilteredCaller_SeesNoFormToEndAControlThatReachesRunsOutsideItsFilter_AndACraftedPostChangesNothing()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions { View = AgentViewAccess.Only(Acme) });
        var run = await WaitingAsync(host);
        var wide = await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Quarantine, Scope = AgentControlScope.Definition("page-wait"), Actor = "dana", Reason = "every wait",
        });
        var own = await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Disable, Scope = AgentControlScope.Run(run), Actor = "dana", Reason = "this run",
        });
        await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Quarantined);
        var release = $"action=\"{Page(run)}/controls/{wide.ControlId:D}/release\"";

        foreach (var path in (string[])[Page(run), $"{Page(run)}?tab=controls"])
        {
            Assert.DoesNotContain(release, await host.TextAsync(path));
        }
        Assert.Contains($"action=\"{Page(run)}/controls/{own.ControlId:D}/lift\"", await host.TextAsync($"{Page(run)}?tab=controls"));
        var (cookie, token) = await host.AntiforgeryAsync(Page(run));
        using var posted = await host.PostAsync($"{Page(run)}/controls/{wide.ControlId:D}/release", cookie, token);

        AssertRedirect(posted, $"{Page(run)}?notice=control-outside-view");
        Assert.Equal([wide.ControlId, own.ControlId], (await host.Operator.ListControlsAsync()).Select(c => c.ControlId));

        await using var open = await PageHost.StartAsync(new PageHostOptions());
        var shown = await WaitingAsync(open);
        var everyWait = await open.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Quarantine, Scope = AgentControlScope.Definition("page-wait"), Actor = "dana", Reason = "every wait",
        });
        await open.UntilAsync(shown, r => r.Wait?.Reason == AgentWaitReason.Quarantined);
        Assert.Contains($"action=\"{Page(shown)}/controls/{everyWait.ControlId:D}/release\"", await open.TextAsync(Page(shown)));
    }

    [Fact]
    public async Task AFilteredCaller_CountsOnlyThisRun_AsHeldByAControlOutsideItsFilter()
    {
        foreach (var (view, count) in new[] { (AgentViewAccess.Everything, 2), (AgentViewAccess.Only(Acme), 1) })
        {
            await using var host = await PageHost.StartAsync(new PageHostOptions { View = view });
            var run = await WaitingAsync(host);
            var globex = await WaitingAsync(host, ScopeAttributes.From([new("tenant", "globex")]));
            var quarantine = await host.Operator.ApplyControlAsync(new AgentControlRequest
            {
                Verb = ControlVerb.Quarantine, Scope = AgentControlScope.Definition("page-wait"), Actor = "dana", Reason = "every wait",
            });
            foreach (var id in (Guid[])[run, globex])
            {
                await host.Agents.SignalAsync(id, new Go("ops"), $"go-{id:N}");
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while ((await host.Operator.HoldSegmentsAsync(quarantine.ControlId, 10, timeout.Token)).Count < 2)
            {
                await Task.Delay(20, timeout.Token);
            }

            Assert.Matches(
                $@"every wait</div></td>\s*<td class=""mono nowrap""[^>]*>[^<]*</td>\s*<td class=""num""[^>]*>{count}</td>",
                await host.TextAsync($"{Page(run)}?tab=controls"));
        }
    }

    [Fact]
    public async Task AFilteredCaller_IsOfferedOnlyTheRunsOwnAndItsFiltersBudgetLines_AndACraftedPostOfAnotherChangesNothing()
    {
        Action<GovernanceBuilder> budgets = governance => governance
            .Budget(AgentBudgetScope.Global, PageRefundAgent.Unit, BudgetMode.Hard, 10_000)
            .Budget(AgentBudgetScope.Attribute("tenant", "acme"), PageRefundAgent.Unit, BudgetMode.Hard, 1_000_000);
        var global = $"$all=*/{PageRefundAgent.Unit}";
        foreach (var (view, offered) in new[]
        {
            (AgentViewAccess.Everything, (string[])["$run", "$all", "tenant"]),
            (AgentViewAccess.Only(Acme), ["$run", "tenant"]),
        })
        {
            await using var host = await PageHost.StartAsync(new PageHostOptions { View = view, Governance = budgets });
            foreach (var (scope, limit) in new[] { (AgentBudgetScope.Global, 10_000L), (AgentBudgetScope.Attribute("tenant", "acme"), 1_000_000L) })
            {
                await host.Operator.SetBudgetAsync(new AgentBudgetRequest
                {
                    Scope = scope, Unit = PageRefundAgent.Unit, Mode = BudgetMode.Hard, Limit = limit, Actor = "dana",
                });
            }
            var run = await host.StartAsync<PageRefundAgent>(Acme);
            var hash = (await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Approval)).Wait!.Approval!.ActionHash;
            await host.Agents.ApproveAsync(run, hash, "bob");
            await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.BudgetExhausted);

            var form = await host.FormAsync(Page(run), $"{Page(run)}/budget");
            Assert.Equal(offered.Order(StringComparer.Ordinal), form.Options.Select(o => o.Split('=')[0]).Order(StringComparer.Ordinal));
            if (offered.Length == 2)
            {
                using var posted = await host.PostFormAsync(form, ("budget", global), ("limit", "90000"), ("reason", "more"));
                AssertRedirect(posted, $"{Page(run)}?notice=budget-not-offered");
                Assert.Equal(10_000, (await host.Monitor.GetRunBudgetsAsync(run))!.Single(b => b.Scope == AgentBudgetScope.Global).Limit);
            }
        }
    }

    [Fact]
    public async Task AFilteredCaller_SeesNoAmountOfABudgetThatAlsoCountsRunsOutsideItsView()
    {
        foreach (var (view, global) in new[] { (AgentViewAccess.Everything, true), (AgentViewAccess.Only(Acme), false) })
        {
            await using var host = await BudgetHeldAsync(view);
            var run = await host.StartAsync<PageRefundAgent>(Acme);
            await HeldByTheBudgetAsync(host, run);

            var page = await host.TextAsync(Page(run));
            Assert.Contains("<span class=\"annotation\">this run</span>", page);
            Assert.Contains("<span class=\"annotation\">tenant=acme</span>", page);
            Assert.Equal(global, page.Contains("<span class=\"annotation\">global</span>", StringComparison.Ordinal));
            Assert.Equal(!global, page.Contains($"Amounts hidden: global ({PageRefundAgent.Unit}) also counts runs outside your view.", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task TheBudgetCallout_Shows_AndSaysWhyNoRaiseIsOffered_WhenTheBudgetsAreHidden()
    {
        await using var host = await BudgetHeldAsync(
            AgentViewAccess.Everything, gates => gates.AuthorizeViewRuns = (request, _) => ValueTask.FromResult(request is AgentOperatorRequest.ViewSlots));
        var run = await host.StartAsync<PageRefundAgent>(Acme);
        await HeldByTheBudgetAsync(host, run);

        var page = await host.TextAsync(Page(run));
        Assert.Contains("Budget exhausted: a budget this run draws on is too low for its next effect.", page);
        Assert.Contains("AuthorizeViewRuns denies you the budgets of this run, so this page cannot raise one.", page);
        Assert.DoesNotContain($"action=\"{Page(run)}/budget\"", page);
    }

    [Fact]
    public async Task AFailedNode_ShowsTheFailure_AndOffersNoControl()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await host.StartAsync<PageFailAgent>(Acme);
        var failed = await host.DoneAsync(run);
        Assert.Equal(AgentRunStatus.Failed, failed.Status);

        var page = await host.TextAsync(Page(run));
        Assert.Contains(PageFailAgent.Reason, page);
        Assert.Contains("Failed the run", page);
        Assert.DoesNotContain("<form", page);
    }

    [Fact]
    public async Task TheLivePage_RendersEachTick_WithItsForms_AndSwapsInANewControl()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions { LiveRefresh = TimeSpan.FromMilliseconds(50) });
        var run = await WaitingAsync(host);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var response = await host.Http.GetAsync($"{Page(run)}?live=1&tab=controls", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));

        var first = await NextFrameAsync(reader, timeout.Token);
        Assert.Contains($"action=\"{Page(run)}/cancel\"", first);
        Assert.Contains("name=\"__RequestVerificationToken\"", first);
        Assert.DoesNotContain("<!DOCTYPE html>", first);

        var disable = await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Disable, Scope = AgentControlScope.Run(run), Actor = "dana", Reason = "pause it",
        });
        var lift = $"action=\"{Page(run)}/controls/{disable.ControlId:D}/lift\"";
        var frame = first;
        while (!frame.Contains(lift, StringComparison.Ordinal))
        {
            frame = await NextFrameAsync(reader, timeout.Token);
        }
        Assert.Contains("pause it", frame);
        Assert.Contains("name=\"__RequestVerificationToken\"", frame);
    }

    [Theory]
    [InlineData("")]
    [InlineData("&tab=state")]
    [InlineData("&tab=audit")]
    [InlineData("&tab=controls")]
    [InlineData("&tab=children")]
    public async Task UnderAMinute_ALiveTickThatOnlyMovesTheClock_SendsTheTimes_NotTheRegion(string tab)
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions { LiveRefresh = TimeSpan.FromMilliseconds(1100) });
        var run = await WaitingAsync(host);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var response = await host.Http.GetAsync($"{Page(run)}?live=1{tab}", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));

        var events = new List<(string Name, string Data)>();
        while (events.Count < 4)
        {
            events.Add(await NextEventAsync(reader, timeout.Token));
        }

        Assert.Equal("update", events[0].Name);
        Assert.All(events.Skip(1), e => Assert.Equal("text", e.Name));
        Assert.All(events.Skip(1), e => Assert.True(e.Data.Length < 2_000, $"{e.Data.Length} bytes"));
        Assert.Contains(events.Skip(1), e => Regex.IsMatch(e.Data, @"^\d+ s$", RegexOptions.Multiline));
    }

    [Fact]
    public async Task TheStepsHeading_CountsOneNodeExecutionInTheSingular()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await host.StartAsync<PageRefundAgent>(Acme);
        var waiting = await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Approval);

        var page = await host.TextAsync(Page(run));

        Assert.Equal(1, waiting.Totals.NodeExecutions);
        Assert.Contains("append-only chain · 1 node execution</span>", page);
    }

    internal static async Task<(string Name, string Data)> NextEventAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        string? name = null;
        var data = new List<string>();
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (line.StartsWith("event: ", StringComparison.Ordinal))
            {
                name = line["event: ".Length..];
            }
            else if (name is not null && line.StartsWith("data: ", StringComparison.Ordinal))
            {
                data.Add(line["data: ".Length..]);
            }
            else if (name is not null && line.Length == 0)
            {
                return (name, string.Join('\n', data));
            }
        }
        throw new InvalidOperationException("The live stream ended.");
    }

    private static async Task<string> NextFrameAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        var data = new List<string>();
        var update = false;
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (line == "event: update")
            {
                update = true;
            }
            else if (update && line.StartsWith("data: ", StringComparison.Ordinal))
            {
                data.Add(line["data: ".Length..]);
            }
            else if (update && line.Length == 0)
            {
                return WebUtility.HtmlDecode(string.Join('\n', data));
            }
        }
        throw new InvalidOperationException("The live stream ended.");
    }

    [Fact]
    public async Task TheBudgetCallout_NamesWhatTheHoldingBudgetHasLeftAndWhatTheEffectNeeds_AndThatBudgetsMeterSaysTheSame()
    {
        await using var host = await BudgetHeldAsync(AgentViewAccess.Everything);
        var run = await host.StartAsync<PageRefundAgent>(Acme);
        await HeldByTheBudgetAsync(host, run);

        var page = await host.TextAsync(Page(run));
        Assert.Contains("<p class=\"ag-callout__title\">Budget exhausted: the global usd-cents budget has 10,000 left; page.refund needs up to 48,000</p>", page);
        Assert.Matches("<span class=\"annotation\">global</span>\\s*<span class=\"mono ag-meter__num ag-is-red\">0 / 10,000</span>", page);
        Assert.Contains("<div class=\"ag-meter__foot\"><span class=\"mono\">usd-cents</span> · Hard · 0% used · page.refund needs up to 48,000</div>", page);
        Assert.Matches("<span class=\"annotation\">this run</span>\\s*<span class=\"mono ag-meter__num \">0 / 50,000</span>", page);
        Assert.Single(Regex.Matches(page, "needs up to 48,000</div>"));
    }

    [Fact]
    public async Task TheRunsListRowOfABudgetHeldRun_DrawsTheMeterAndCalloutOfItsRunPage_OrSaysWhyNot_ForEachView()
    {
        foreach (var (view, gates, title, meter) in new (AgentViewAccess, Action<AgentControlGates>?, string?, bool)[]
        {
            (AgentViewAccess.Everything, null, null, true),
            (AgentViewAccess.Only(Acme), null, $"The budget global ({PageRefundAgent.Unit}) holds this run. It also counts runs outside your view, so its amounts are hidden.", false),
            (AgentViewAccess.Everything, g => g.AuthorizeViewRuns = (request, _) => ValueTask.FromResult(request is not AgentOperatorRequest.ViewBudgets),
                "AuthorizeViewRuns denies you this run's budgets.", false),
        })
        {
            await using var host = await BudgetHeldAsync(view, gates);
            var run = await host.StartAsync<PageRefundAgent>(Acme);
            await HeldByTheBudgetAsync(host, run);
            var row = await HeldRowAsync(host, run);

            var callout = Regex.Match(await host.TextAsync(Page(run)), "<p class=\"ag-callout__title\">([^<]+)</p>").Groups[1].Value;
            Assert.Equal(meter, row.Contains("ag-mini-meter", StringComparison.Ordinal));
            Assert.Contains(meter ? $"title=\"{callout}\"" : $"title=\"{title}\">-</span>", row);
            Assert.Equal(meter, row.Contains("<div class=\"ag-why__sub\" data-bw-text>global · page.refund needs up to 48,000</div>", StringComparison.Ordinal));
        }
    }

    private static async Task<string> HeldRowAsync(PageHost host, Guid run)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            var row = Regex.Match(await host.TextAsync("/backwave/agents/runs?tab=attention"), $"<tr data-run=\"{run:D}\">.*?</tr>", RegexOptions.Singleline).Value;
            if (row.Contains(">Budget exhausted</span>", StringComparison.Ordinal))
            {
                return row;
            }
            await Task.Delay(100, timeout.Token);
        }
    }

    [Fact]
    public async Task AControlDialog_PreviewsTheRequestItApplies_InsideItsForm_WithoutAFieldOfItsOwn()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await WaitingAsync(host);
        var id = $"ag-dlg-run-quarantine-{run:D}";

        var dialog = Regex.Match(await host.TextAsync(Page(run)), $"<div id=\"{id}\" popover.*?</form>", RegexOptions.Singleline).Value;
        var shortId = run.ToString("N")[..8];
        Assert.Contains($"<option value=\"run\" data-req=\"AgentControlScope.Run({shortId}…)\">", dialog);
        Assert.Contains("<option value=\"attribute:tenant\" data-req=\"AgentControlScope.Attribute(\"tenant\", \"acme\")\">", dialog);
        Assert.Contains(
            $"<pre class=\"ag-code ag-small\"><output for=\"{id}-scope {id}-reason\" aria-live=\"off\">new AgentControlRequest {{ Verb = ControlVerb.Quarantine, "
            + $"Scope = <span data-ag-req=\"scope\">AgentControlScope.Run({shortId}…)</span>, Actor = \"dashboard\", Reason = <span data-ag-req=\"reason\">…</span> }}</output></pre>",
            dialog);
        Assert.DoesNotMatch("<output[^>]*name=", dialog);
    }

    [Fact]
    public async Task TheApprovalDialogs_NameTheActionByItsShortHashInline_AndKeepTheActorWhole()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var run = await host.StartAsync<PageRefundAgent>(Acme);
        var hash = (await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Approval)).Wait!.Approval!.ActionHash;

        var page = await host.TextAsync(Page(run));
        foreach (var verb in (string[])["approve", "reject"])
        {
            Assert.Contains(
                $"You {verb} action <code title=\"{hash}\" aria-hidden=\"true\">{hash[..6]}…{hash[^4..]}</code><span class=\"ag-sr\">{hash}</span> as <span class=\"mono ag-nobr\">dashboard</span>. ",
                page);
        }
        Assert.DoesNotContain($"action {hash}", page);
    }

    [Fact]
    public async Task ACodeChipThatEndsAClause_SitsAgainstItsPunctuation()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var refund = await host.StartAsync<PageRefundAgent>(Acme);
        await host.UntilAsync(refund, r => r.Wait?.Reason == AgentWaitReason.Approval);
        var held = await WaitingAsync(host);
        await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Quarantine, Scope = AgentControlScope.Run(held), Actor = "dana", Reason = "looks forged",
        });

        var chips = new List<Match>();
        foreach (var page in (string[])[Page(refund), Page(held)])
        {
            chips.AddRange(Regex.Matches(await host.TextAsync(page), "<code(?<attributes>[^>]*)>[^<]*</code>(<span class=\"ag-sr\">[^<]*</span>)?[.,;:)]"));
        }
        Assert.True(chips.Count >= 4, $"{chips.Count} chips end a clause");
        Assert.All(chips, chip => Assert.Contains("ag-code--end", chip.Groups["attributes"].Value));
    }

    private static async Task<PageHost> BudgetHeldAsync(AgentViewAccess view, Action<AgentControlGates>? gates = null)
    {
        var host = await PageHost.StartAsync(new PageHostOptions
        {
            View = view,
            Gates = gates,
            Governance = governance => governance
                .Budget(AgentBudgetScope.Global, PageRefundAgent.Unit, BudgetMode.Hard, 10_000)
                .Budget(AgentBudgetScope.Attribute("tenant", "acme"), PageRefundAgent.Unit, BudgetMode.Hard, 1_000_000),
        });
        foreach (var (scope, limit) in new[] { (AgentBudgetScope.Global, 10_000L), (AgentBudgetScope.Attribute("tenant", "acme"), 1_000_000L) })
        {
            await host.Operator.SetBudgetAsync(new AgentBudgetRequest { Scope = scope, Unit = PageRefundAgent.Unit, Mode = BudgetMode.Hard, Limit = limit, Actor = "dana" });
        }
        return host;
    }

    private static async Task HeldByTheBudgetAsync(PageHost host, Guid run)
    {
        var hash = (await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Approval)).Wait!.Approval!.ActionHash;
        await host.Agents.ApproveAsync(run, hash, "bob");
        await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.BudgetExhausted);
    }

    private static async Task<Guid> WaitingAsync(PageHost host, ScopeAttributes? attributes = null)
    {
        var run = await host.StartAsync<PageWaitAgent>(attributes ?? Acme);
        await host.UntilAsync(run, r => r.Wait?.Reason == AgentWaitReason.Signal);
        return run;
    }

    private static void AssertRedirect(HttpResponseMessage response, string location)
        => Assert.Equal($"{HttpStatusCode.SeeOther} {location}", $"{response.StatusCode} {response.Headers.Location?.OriginalString}");

    private static string Page(Guid runId) => $"/backwave/agents/runs/{runId:D}";
}
