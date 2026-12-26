using System.Net;
using System.Text.RegularExpressions;
using BackWave.Pro.Agents;
using BackWave.Storage;
using BackWave.Storage.InMemory;

namespace BackWave.Pro.Dashboard.Tests;

public sealed partial class AgentRunsPageTests
{
    private const string Runs = "/backwave/agents/runs";

    private static readonly ScopeAttributes Acme = Tenant("acme");

    [Fact]
    public async Task TheRunsList_AnswersNotFound_AndTheSidebarHasNoEntry_WhileAuthorizeViewAgentsIsUnset()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions { DashboardAgents = false });
        var run = await host.StartAsync<PageFailAgent>(Acme);
        await host.DoneAsync(run);

        using var list = await host.Http.GetAsync(Runs);
        Assert.Equal(HttpStatusCode.NotFound, list.StatusCode);
        var overview = await host.TextAsync("/backwave/");
        Assert.DoesNotContain($"href=\"{Runs}\"", overview);
    }

    [Fact]
    public async Task TheRunsList_NamesTheGate_AndShowsNoRunsAndNoCounts_WhenAuthorizeViewRunsIsUnset()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions { Gates = gates => gates.AuthorizeViewRuns = null });
        var run = await host.StartAsync<PageFailAgent>(Acme, subject: "Tariff brief");
        await host.DoneAsync(run);

        var html = await host.TextAsync(Runs);
        Assert.Contains("This page shows no runs.", html);
        Assert.Contains("<code>AuthorizeViewRuns</code> is not set on this host", html);
        Assert.DoesNotContain("Tariff brief", html);
        Assert.DoesNotContain(run.ToString("D"), html);
        Assert.DoesNotContain("class=\"bw-tab__count\"", html);
        Assert.DoesNotContain("class=\"ag-stat__num", html);
        Assert.Contains($"href=\"{Runs}\"", html);
    }

    [Fact]
    public async Task NeedsAttention_ListsExactlyTheApprovalPausedQuarantinedBudgetAndFailedRuns_AndTheCountsAgree()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions { Agents = AddSpend, Governance = AddCharge });
        var runs = await host.StartEveryKindAsync();

        var html = await host.TextAsync(Runs);
        Assert.Equal(
            Ids(runs.Approval, runs.Budget, runs.Failed, runs.Paused, runs.Quarantined),
            Ids([.. RowIds(html)]));
        Assert.Matches(Tab("Needs attention", "5"), html);
        Assert.Matches(Tab("All", "8"), html);
        Assert.Matches(Tab("Running", "1"), html);
        Assert.Matches(Tab("Waiting", "5"), html);
        Assert.Matches(Tab("Completed", "1"), html);
        Assert.Matches(Tab("Failed", "1"), html);
        Assert.Matches(Tab("Cancelled", "0"), html);
        Assert.Matches(Tab("Drained", "0"), html);
        Assert.Contains("needs a person</span><span class=\"ag-stat__num\">1</span>", html);
        Assert.Contains("held</span><span class=\"ag-stat__num\">3</span><span class=\"ag-stat__sub\">1 quarantined · 1 paused · 1 budget exhausted</span>", html);
        Assert.Contains("running · waiting</span><span class=\"ag-stat__num\">1 · 5</span>", html);
        Assert.Equal("1", Regex.Match(html, "tenant=globex</td>.*?data-label=\"runs\">([^<]*)<", RegexOptions.Singleline).Groups[1].Value);
        Assert.Contains("failed</span><span class=\"ag-stat__num ag-is-red\">1</span>", html);
        Assert.Contains(PageFailAgent.Reason, html);
        Assert.Contains("Needs approval", html);
        Assert.Contains("Budget exhausted", html);
        Assert.DoesNotContain("Near budget", html);
        Assert.Contains("This list reads run summaries, which trail the runs by a few seconds.", html);

        var all = await host.TextAsync($"{Runs}?tab=all");
        Assert.Equal(8, RowIds(all).Count);
        var spend = Row(all, runs.NearBudget);
        Assert.Contains("Near budget", spend);
        Assert.Contains("usd-cents 46,000 / 50,000", spend);
        Assert.Contains(">92%<", spend);
        Assert.Contains($"aria-label=\"{await NodesAsync(host, runs.NearBudget)}, running\"", spend);
        Assert.Contains($"aria-label=\"{await NodesAsync(host, runs.Failed)}, failed\"", Row(all, runs.Failed));
        Assert.Contains($"aria-label=\"{await NodesAsync(host, runs.Quarantined)}, quarantined\"", Row(all, runs.Quarantined));
        Assert.Contains($"href=\"{Runs}/{runs.Failed:D}\"", Row(all, runs.Failed));
        Assert.Contains("<span class=\"ag-why ag-why--amber\">Paused</span>", Row(all, runs.Paused));
        Assert.Equal("amber", LastCellTone(Row(all, runs.Paused)));
        Assert.Equal("red", LastCellTone(Row(all, runs.Quarantined)));
        Assert.Contains("<th class=\"num\">started</th>", all);
        Assert.Matches("data-label=\"started\"><span data-bw-text>(just now|[0-9]+[smh] ago)</span><div class=\"ag-why__sub\">took [^<]+</div></td>", Row(all, runs.Failed));
        Assert.Matches("data-label=\"started\"><span data-bw-text>(just now|[0-9]+[smh] ago)</span></td>", Row(all, runs.Paused));
        var held = Row(all, runs.Budget);
        Assert.Contains("<span class=\"ag-why ag-why--red\">Budget exhausted</span>", held);
        var callout = CalloutTitle().Match(await host.TextAsync($"{Runs}/{runs.Budget:D}")).Groups[1].Value;
        Assert.Equal("Budget exhausted: the run's usd-cents budget has 10,000 left; page.refund needs up to 48,000", callout);
        Assert.Contains($"<span class=\"ag-mini-meter\" title=\"{callout}\">", held);
        Assert.Contains("<span class=\"ag-meter__fill ag-meter__fill--red\" style=\"width:0%\"></span>", held);
        Assert.Contains("<div class=\"ag-why__sub\" data-bw-text>this run · page.refund needs up to 48,000</div>", held);

        Assert.Equal(Ids(runs.Failed), Ids([.. RowIds(await host.TextAsync($"{Runs}?tab=failed"))]));
        Assert.Equal(Ids(runs.Completed), Ids([.. RowIds(await host.TextAsync($"{Runs}?tab=completed"))]));
        Assert.Equal(Ids(runs.NearBudget), Ids([.. RowIds(await host.TextAsync($"{Runs}?tab=running"))]));
        Assert.Equal(
            Ids(runs.Approval, runs.Budget, runs.Paused, runs.Quarantined, runs.Signal),
            Ids([.. RowIds(await host.TextAsync($"{Runs}?tab=waiting"))]));
        Assert.Empty(RowIds(await host.TextAsync($"{Runs}?tab=drained")));
    }

    [Fact]
    public async Task TheAgentAndAttributeFilters_NarrowTheRowsAndTheCounts_AndBadInputNeverFails()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var acmeFail = await host.StartAsync<PageFailAgent>(Acme);
        var globexFail = await host.StartAsync<PageFailAgent>(Tenant("globex"));
        var acmeDone = await host.StartAsync<PageSkipAgent>(Acme);
        foreach (var run in (Guid[])[acmeFail, globexFail, acmeDone])
        {
            await host.DoneAsync(run);
        }
        await host.SettledAsync(acmeFail, globexFail, acmeDone);

        var agent = await host.TextAsync($"{Runs}?tab=all&agent=page-fail");
        Assert.Equal(Ids(acmeFail, globexFail), Ids([.. RowIds(agent)]));
        Assert.Matches(Tab("All", "2"), agent);

        var tenant = await host.TextAsync($"{Runs}?tab=all&attr=tenant%3Dacme");
        Assert.Equal(Ids(acmeFail, acmeDone), Ids([.. RowIds(tenant)]));
        Assert.Matches(Tab("Failed", "1"), tenant);

        var both = await host.TextAsync($"{Runs}?tab=all&agent=page-fail&attr=tenant%3Dacme");
        Assert.Equal(Ids(acmeFail), Ids([.. RowIds(both)]));

        var bad = await host.TextAsync($"{Runs}?tab=all&attr=Tenant");
        Assert.Contains("ag-runs-bad", bad);
        Assert.Empty(RowIds(bad));

        foreach (var query in (string[])["tab=nope", "at=x&after=y", "at=99999999999999999999&after=00000000-0000-0000-0000-000000000000", "agent=%00"])
        {
            using var response = await host.Http.GetAsync($"{Runs}?{query}");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        Assert.Matches(Tab("Needs attention", "2", active: true), await host.TextAsync($"{Runs}?tab=nope"));
    }

    [Fact]
    public async Task ATenantScopedViewer_SeesOnlyItsTenant_InTheRowsTheCountsAndTheControls()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions { View = AgentViewAccess.Only(Acme) });
        var acme = await host.StartAsync<PageFailAgent>(Acme);
        var globex = await host.StartAsync<PageFailAgent>(Tenant("globex"));
        var waiting = await host.StartAsync<PageWaitAgent>(Acme);
        await host.DoneAsync(acme);
        await host.DoneAsync(globex);
        var mine = await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Disable, Scope = AgentControlScope.Attribute("tenant", "acme"), Actor = "dana", Reason = "acme hotfix",
        });
        var theirs = await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Quarantine, Scope = AgentControlScope.Attribute("tenant", "globex"), Actor = "erin", Reason = "globex review",
        });
        await host.UntilAsync(waiting, r => r.Wait?.Reason == AgentWaitReason.Paused);
        await host.SettledAsync(acme, globex, waiting);

        var html = await host.TextAsync($"{Runs}?tab=all");
        Assert.Equal(Ids(acme, waiting), Ids([.. RowIds(html)]));
        Assert.Matches(Tab("All", "2"), html);
        Assert.Matches(Tab("Failed", "1"), html);
        Assert.Contains("failed</span><span class=\"ag-stat__num ag-is-red\">1</span>", html);
        Assert.Contains(">acme hotfix<", html);
        Assert.Contains($"/backwave/agents/controls/{mine.ControlId:D}/lift", html);
        Assert.DoesNotContain("globex review", html);
        Assert.DoesNotContain(theirs.ControlId.ToString("D"), html);
        Assert.Contains(HiddenHint, html);

        var other = await host.TextAsync($"{Runs}?tab=all&attr=tenant%3Dglobex");
        Assert.Empty(RowIds(other));
        Assert.Contains("tenant=globex is outside your view", other);
        Assert.Matches(Tab("All", "0"), other);
    }

    [Fact]
    public async Task ARender_ReadsEveryTabCountAndStatCard_FromOneGroupedCount_AndThePageFromOneList()
    {
        var listRuns = 0;
        await using var host = await PageHost.StartAsync(new PageHostOptions
        {
            Agents = AddSpend,
            Governance = AddCharge,
            Gates = gates => gates.AuthorizeViewRuns = (request, _) =>
            {
                if (request is AgentOperatorRequest.ListRuns)
                {
                    Interlocked.Increment(ref listRuns);
                }
                return ValueTask.FromResult(true);
            },
        });
        await host.StartEveryKindAsync();
        var heldCounts = (await host.Operator.ListControlsAsync())
            .Count(c => AgentRunsRows.HeldBy(c) is not null);

        Interlocked.Exchange(ref listRuns, 0);
        var html = await host.TextAsync($"{Runs}?tab=failed");

        Assert.Matches(Tab("Failed", "1"), html);
        Assert.Contains("failed</span><span class=\"ag-stat__num ag-is-red\">1</span>", html);
        Assert.Equal(1 + 1 + 1 + heldCounts, listRuns);
    }

    [Fact]
    public async Task PastTheGroupedCountsReadCap_TheCardsAndTheAttentionTab_ReadExact_FromOneMoreGroupedCount()
    {
        var store = new InMemoryJobStore();
        var started = DateTimeOffset.UtcNow.AddHours(-1);
        (int Status, AgentWaitReason? Wait, int Runs)[] kinds =
        [
            ((int)AgentRunStatus.Failed, null, 6),
            ((int)AgentRunStatus.Waiting, AgentWaitReason.Approval, 4),
            ((int)AgentRunStatus.Waiting, AgentWaitReason.Quarantined, 3),
            ((int)AgentRunStatus.Waiting, AgentWaitReason.Paused, 2),
            ((int)AgentRunStatus.Waiting, AgentWaitReason.BudgetExhausted, 1),
            ((int)AgentRunStatus.Waiting, AgentWaitReason.Signal, 5),
            ((int)AgentRunStatus.Completed, null, AgentMonitor.MaxRunsCountedByStatus + 1 - 21),
        ];
        var summaries = kinds.SelectMany(kind => Enumerable.Range(0, kind.Runs).Select(i => (Id: Guid.NewGuid(), Kind: kind, I: i))).Select(run => new RunSummaryValues
        {
            RunId = run.Id,
            Segment = run.Id,
            Agent = "seeded",
            Version = 1,
            Status = run.Kind.Status,
            WaitReason = (int?)run.Kind.Wait,
            Attention = AgentRunSummaries.NeedsAttention((AgentRunStatus)run.Kind.Status, run.Kind.Wait),
            StartedAt = started.AddTicks(run.I),
        }).ToList();
        foreach (var batch in summaries.Chunk(store.Bounds.MaxMonitorPageSize))
        {
            foreach (var summary in batch)
            {
                Assert.Equal(WorkflowEnqueueResult.Ok, await store.StartRunAsync(
                    new WorkflowDefinition
                    {
                        WorkflowId = summary.RunId, Members = [new NewJob(Guid.NewGuid(), "seeded", "{}"u8.ToArray(), "seeded", started.AddDays(1))],
                    },
                    started, new byte[StateBlobAddress.Length], "{}"u8.ToArray(), [new(RunAttribute.RunKey, summary.RunId.ToString("D"))],
                    summary: summary));
            }
            Assert.All(await store.WriteRunSummariesAsync([.. batch.Select(summary => new RunSummaryWrite(summary, 1, DueAt: null, WalkFrom: null))], started), Assert.True);
        }
        var listRuns = 0;
        await using var host = await PageHost.StartAsync(new PageHostOptions
        {
            Store = store,
            Gates = gates => gates.AuthorizeViewRuns = (request, _) =>
            {
                if (request is AgentOperatorRequest.ListRuns)
                {
                    Interlocked.Increment(ref listRuns);
                }
                return ValueTask.FromResult(true);
            },
        });

        Interlocked.Exchange(ref listRuns, 0);
        var html = await host.TextAsync(Runs);

        Assert.Matches(Tab("Needs attention", "16", active: true), html);
        Assert.Matches(Tab("All", Regex.Escape("10,000+")), html);
        Assert.Matches(Tab("Failed", "6"), html);
        Assert.Contains("needs a person</span><span class=\"ag-stat__num\">4</span>", html);
        Assert.Contains("held</span><span class=\"ag-stat__num\">6</span><span class=\"ag-stat__sub\">3 quarantined · 2 paused · 1 budget exhausted</span>", html);
        Assert.Contains("failed</span><span class=\"ag-stat__num ag-is-red\">6</span>", html);
        Assert.Equal(16, RowIds(html).Count);
        Assert.Equal(1 + 1 + 1 + 1, listRuns);
    }

    [Fact]
    public async Task UnderAMinute_ALiveTickThatOnlyMovesTheClock_SendsTheTimes_NotTheList()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions { LiveRefresh = TimeSpan.FromMilliseconds(1100) });
        var paused = await host.StartAsync<PageWaitAgent>(Acme);
        await host.UntilAsync(paused, r => r.Wait?.Reason == AgentWaitReason.Signal);
        await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Disable, Scope = AgentControlScope.Attribute("tenant", "acme"), Actor = "dana", Reason = "acme hotfix",
        });
        await host.UntilAsync(paused, r => r.Wait?.Reason == AgentWaitReason.Paused);
        await host.SettledAsync(paused);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var response = await host.Http.GetAsync($"{Runs}?live=1&tab=all", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));

        var events = new List<(string Name, string Data)>();
        while (events.Count < 4)
        {
            events.Add(await AgentRunPageActionTests.NextEventAsync(reader, timeout.Token));
        }

        Assert.Equal("update", events[0].Name);
        Assert.Contains("acme hotfix", events[0].Data);
        Assert.All(events.Skip(1), e => Assert.Equal("text", e.Name));
        Assert.All(events.Skip(1), e => Assert.True(e.Data.Length < 2_000, $"{e.Data.Length} bytes"));
        Assert.Contains(events.Skip(1), e => Regex.IsMatch(e.Data, @"^for \d+ s$", RegexOptions.Multiline));
    }

    [Fact]
    public async Task ATenantScopedViewer_SeesTheHiddenHintWithNoNumber_OnlyWhenAControlIsHidden_AndItsRunsControlShowsOnTheRunPage()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions { View = AgentViewAccess.Only(Acme) });
        var waiting = await host.StartAsync<PageWaitAgent>(Acme);
        await host.UntilAsync(waiting, r => r.Wait?.Reason == AgentWaitReason.Signal);
        await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Disable, Scope = AgentControlScope.Attribute("tenant", "acme"), Actor = "dana", Reason = "acme hotfix",
        });

        var none = await host.TextAsync(Runs);
        Assert.Contains(">acme hotfix<", none);
        Assert.DoesNotContain(HiddenHint, none);

        var own = await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Drain, Scope = AgentControlScope.Run(waiting), Actor = "dana", Reason = "own run drain",
        });
        await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Quarantine, Scope = AgentControlScope.Attribute("tenant", "globex"), Actor = "erin", Reason = "globex review",
        });

        var html = await host.TextAsync(Runs);
        var card = ControlsCardOf(html);
        Assert.Contains(HiddenHint, card);
        Assert.DoesNotMatch("[0-9]+ more control", card);
        Assert.DoesNotContain("own run drain", card);
        Assert.DoesNotContain("globex review", card);
        Assert.Contains("own run drain", await host.TextAsync($"{Runs}/{waiting:D}?tab=controls"));
        Assert.Contains(own.ControlId.ToString("D"), await host.TextAsync($"{Runs}/{waiting:D}?tab=controls"));
    }

    [Fact]
    public async Task TheControlsCard_ListsTheWideControlsAndTheNewestTenOnSingleRuns_AndItsGateWorkStaysBounded_AsRunControlsPileUp()
    {
        var lifts = 0;
        var viewRuns = 0;
        await using var host = await PageHost.StartAsync(new PageHostOptions
        {
            Gates = gates =>
            {
                gates.AuthorizeCancel = (request, _) =>
                {
                    if (request is AgentOperatorRequest.Lift)
                    {
                        Interlocked.Increment(ref lifts);
                    }
                    return ValueTask.FromResult(true);
                };
                gates.AuthorizeViewRuns = (_, _) =>
                {
                    Interlocked.Increment(ref viewRuns);
                    return ValueTask.FromResult(true);
                };
            },
        });
        var ended = new List<Guid>();
        for (var i = 0; i < 5; i++)
        {
            var run = await host.StartAsync<PageSkipAgent>(Acme);
            await host.DoneAsync(run);
            ended.Add(run);
        }
        var tenant = await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Disable, Scope = AgentControlScope.Attribute("tenant", "acme"), Actor = "dana", Reason = "acme hotfix",
        });
        var everyone = await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Quarantine, Scope = AgentControlScope.Global, Actor = "erin", Reason = "global review",
        });
        var single = new List<Guid>();
        async Task PileUpAsync(int count)
        {
            for (var i = 0; i < count; i++)
            {
                single.Add((await host.Operator.ApplyControlAsync(new AgentControlRequest
                {
                    Verb = ControlVerb.Cancel, Scope = AgentControlScope.Run(ended[single.Count % ended.Count]), Actor = "ops", Reason = "stale cancel",
                })).ControlId);
            }
        }

        await PileUpAsync(300);
        (lifts, viewRuns) = (0, 0);
        var html = await host.TextAsync(Runs);
        var (firstLifts, firstViewRuns) = (lifts, viewRuns);
        var card = ControlsCardOf(html);
        Assert.Equal(12, ControlRow().Matches(card).Count);
        Assert.Equal("302", Regex.Match(card, ">([0-9,]+) active<").Groups[1].Value);
        Assert.Contains(">acme hotfix<", card);
        Assert.Contains(">global review<", card);
        Assert.True(card.IndexOf("global review", StringComparison.Ordinal) < card.IndexOf("stale cancel", StringComparison.Ordinal),
            "the wide controls come before the controls on single runs");
        Assert.Contains($"/controls/{tenant.ControlId:D}/lift", card);
        Assert.Contains($"/controls/{everyone.ControlId:D}/release", card);
        foreach (var newest in single.TakeLast(10))
        {
            Assert.Contains($"/controls/{newest:D}/lift", card);
        }
        Assert.DoesNotContain($"/controls/{single[^11]:D}/lift", card);
        Assert.Contains("290 more controls on single runs or executions.", card);
        Assert.Equal(10, firstLifts);

        await PileUpAsync(100);
        (lifts, viewRuns) = (0, 0);
        var more = ControlsCardOf(await host.TextAsync(Runs));
        Assert.Contains("390 more controls on single runs or executions.", more);
        Assert.Equal(12, ControlRow().Matches(more).Count);
        Assert.Equal((firstLifts, firstViewRuns), (lifts, viewRuns));
    }

    [Fact]
    public async Task AControlsRunCount_ShowsADashThatNamesTheGate_AndThePageStillLoads_WhenAuthorizeViewRunsDeniesItsFilter()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions
        {
            Gates = gates => gates.AuthorizeViewRuns = (request, _) =>
                ValueTask.FromResult(request is not AgentOperatorRequest.ListRuns list || list.Filter.Attributes.ContainsKey("tenant")),
        });
        await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Disable, Scope = AgentControlScope.Global, Actor = "dana", Reason = "global hotfix",
        });
        await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Quarantine, Scope = AgentControlScope.Attribute("tenant", "globex"), Actor = "erin", Reason = "globex review",
        });

        var card = ControlsCardOf(await host.TextAsync($"{Runs}?attr=tenant%3Dacme"));
        Assert.Contains("<td class=\"num\" data-label=\"runs\" title=\"AuthorizeViewRuns denies you this count.\">-</td>", card);
        Assert.Contains("<td class=\"num\" data-label=\"runs\">0</td>", card);
    }

    [Fact]
    public async Task ATenantScopedViewer_PostingARelease_OfAControlOutsideItsView_GetsTheOutsideViewNotice_AndTheControlStaysActive()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions { View = AgentViewAccess.Only(Acme) });
        await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Disable, Scope = AgentControlScope.Attribute("tenant", "acme"), Actor = "dana", Reason = "acme hotfix",
        });
        var theirs = await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Quarantine, Scope = AgentControlScope.Attribute("tenant", "globex"), Actor = "erin", Reason = "globex review",
        });

        var (cookie, token) = await host.AntiforgeryAsync(Runs);
        using var posted = await host.PostAsync($"/backwave/agents/controls/{theirs.ControlId:D}/release", cookie, token);
        Assert.Equal(HttpStatusCode.SeeOther, posted.StatusCode);
        Assert.Equal($"{Runs}?notice=control-outside-view", posted.Headers.Location!.OriginalString);
        Assert.Contains(theirs.ControlId, (await host.Operator.ListControlsAsync()).Select(c => c.ControlId));
    }

    [Fact]
    public async Task PageTwo_ListsNoRunOfPageOne_AndTheNewestLinkGoesBack()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var started = new List<Guid>();
        for (var i = 0; i < 50; i++)
        {
            started.Add(await host.StartAsync<PageSkipAgent>(Acme));
        }

        var full = await host.TextAsync($"{Runs}?tab=all");
        Assert.Equal(50, RowIds(full).Count);
        Assert.DoesNotMatch(OlderLink(), full);

        for (var i = 0; i < 5; i++)
        {
            started.Add(await host.StartAsync<PageSkipAgent>(Acme));
        }

        var first = await host.TextAsync($"{Runs}?tab=all");
        var one = RowIds(first);
        Assert.Equal(50, one.Count);
        var older = OlderLink().Match(first);
        Assert.True(older.Success, "page 1 links to older runs");
        var second = await host.TextAsync(WebUtility.HtmlDecode(older.Groups[1].Value));
        var two = RowIds(second);
        Assert.Equal(5, two.Count);
        Assert.Empty(one.Intersect(two));
        Assert.Equal(Ids([.. started]), Ids([.. one, .. two]));
        Assert.Contains($"href=\"{Runs}?tab=all\">Newest", second);
        Assert.DoesNotMatch(OlderLink(), second);
    }

    [Fact]
    public async Task LiftAndRelease_AreLockedWithTheReason_AndHaveNoForm_WhenTheDashboardDeniesThem()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions { Action = a => a is not (AgentAction.Lift or AgentAction.Release) });
        var quarantine = await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Quarantine, Scope = AgentControlScope.Attribute("tenant", "globex"), Actor = "erin", Reason = "globex review",
        });
        var disable = await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Disable, Scope = AgentControlScope.Attribute("tenant", "initech"), Actor = "dana", Reason = "initech hotfix",
        });

        var html = await host.TextAsync(Runs);
        Assert.Contains("The dashboard's AuthorizeAgentAction denies you the Release action.", html);
        Assert.Contains("The dashboard's AuthorizeAgentAction denies you the Lift action.", html);
        Assert.DoesNotContain("<form method=\"post\"", html);
        Assert.DoesNotContain($"/controls/{quarantine.ControlId:D}/release", html);
        Assert.DoesNotContain($"/controls/{disable.ControlId:D}/lift", html);
    }

    [Fact]
    public async Task TheControlRoutes_Answer403WithoutThePermission_AndLiftAndRelease_RedirectBackToTheList()
    {
        await using (var denied = await PageHost.StartAsync(new PageHostOptions { Action = _ => false }))
        {
            var control = await denied.Operator.ApplyControlAsync(new AgentControlRequest
            {
                Verb = ControlVerb.Disable, Scope = AgentControlScope.Attribute("tenant", "acme"), Actor = "dana", Reason = "hold",
            });
            using var lift = await denied.PostAsync($"/backwave/agents/controls/{control.ControlId:D}/lift", "", "");
            Assert.Equal(HttpStatusCode.Forbidden, lift.StatusCode);
            using var release = await denied.PostAsync($"/backwave/agents/controls/{control.ControlId:D}/release", "", "");
            Assert.Equal(HttpStatusCode.Forbidden, release.StatusCode);
        }

        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var disable = await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Disable, Scope = AgentControlScope.Attribute("tenant", "acme"), Actor = "dana", Reason = "hold",
        });
        var quarantine = await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Quarantine, Scope = AgentControlScope.Attribute("tenant", "globex"), Actor = "erin", Reason = "review",
        });

        var view = $"{Runs}?tab=failed&agent=page-fail";
        var liftForm = await host.FormAsync(view, $"/backwave/agents/controls/{disable.ControlId:D}/lift");
        using var lifted = await host.PostFormAsync(liftForm);
        Assert.Equal(HttpStatusCode.SeeOther, lifted.StatusCode);
        Assert.Equal($"{Runs}?tab=failed&agent=page-fail&notice=lifted", lifted.Headers.Location!.OriginalString);

        var releaseForm = await host.FormAsync(Runs, $"/backwave/agents/controls/{quarantine.ControlId:D}/release");
        using var released = await host.PostFormAsync(releaseForm);
        Assert.Equal(HttpStatusCode.SeeOther, released.StatusCode);
        Assert.Equal($"{Runs}?notice=released", released.Headers.Location!.OriginalString);

        Assert.Empty(await host.Operator.ListControlsAsync());
        Assert.Contains("The quarantine is released.", await host.TextAsync($"{Runs}?notice=released"));
    }

    [Fact]
    public async Task AReleaseOfADisableFromTheList_SaysTheFormIsStale_AndLeavesTheControlActive()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions());
        var disable = await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Disable, Scope = AgentControlScope.Attribute("tenant", "acme"), Actor = "dana", Reason = "hold",
        });

        var liftForm = await host.FormAsync(Runs, $"/backwave/agents/controls/{disable.ControlId:D}/lift");
        using var posted = await host.PostFormAsync(liftForm with { Action = $"/backwave/agents/controls/{disable.ControlId:D}/release" });

        Assert.Equal(HttpStatusCode.SeeOther, posted.StatusCode);
        Assert.Equal($"{Runs}?notice=form", posted.Headers.Location!.OriginalString);
        Assert.Equal([disable.ControlId], (await host.Operator.ListControlsAsync()).Select(c => c.ControlId));
    }

    [Fact]
    public async Task TheSidebarEntry_ShowsOnlyToACallerTheViewPermissionAllows_AndIsActiveOnTheListAndARunPage()
    {
        await using var host = await PageHost.StartAsync(new PageHostOptions
        {
            ViewFor = http => http.Request.Headers["X-Role"] == "ops" ? AgentViewAccess.Everything : null,
        });
        var run = await host.StartAsync<PageFailAgent>(Acme);
        await host.DoneAsync(run);

        Assert.DoesNotContain($"href=\"{Runs}\"", await host.TextAsync("/backwave/"));
        host.Http.DefaultRequestHeaders.Add("X-Role", "ops");
        var overview = await host.TextAsync("/backwave/");
        Assert.Contains($"href=\"{Runs}\"", overview);
        Assert.True(
            overview.IndexOf("href=\"/backwave/workflows\"", StringComparison.Ordinal) < overview.IndexOf($"href=\"{Runs}\"", StringComparison.Ordinal),
            "the Agent runs entry follows Workflows");

        const string active = $"<a class=\"bw-sidenav__item bw-sidenav__item--active\" href=\"{Runs}\" aria-current=\"page\">";
        Assert.Contains(active, await host.TextAsync(Runs));
        var page = await host.TextAsync($"{Runs}/{run:D}");
        Assert.Contains(active, page);
        Assert.Contains($"<a href=\"{Runs}\">Agent runs</a>", page);
    }

    private static void AddSpend(AgentsBuilder agents)
        => agents.Add<PageSpendAgent>(o => o.Json(PageJson.Default).Budget(PageRefundAgent.Unit, BudgetMode.Hard, PageSpendAgent.Budget));

    private static void AddCharge(GovernanceBuilder governance) => governance
        .Effect<PageCharge, PageReceipt, PageChargeHandler>()
        .Policy<PageCharge>("page-charge", _ => PolicyDecision.Allow)
        .Spend<PageCharge, PageReceipt>(PageRefundAgent.Unit, charge => charge.Cents);

    private static async Task<string> NodesAsync(PageHost host, Guid run)
        => (await host.Agents.GetRunAsync(run))!.Totals.NodeExecutions is var n && n == 1 ? "1 node execution" : $"{n} node executions";

    private static ScopeAttributes Tenant(string tenant) => ScopeAttributes.From([new("tenant", tenant)]);

    private static string Tab(string label, string count, bool active = false)
        => $"<a class=\"bw-tab{(active ? " bw-tab--active" : "")}[^\"]*\"[^>]*>{Regex.Escape(label)}<span class=\"bw-tab__count\">{count}</span>";

    private static IReadOnlyList<Guid> RowIds(string html)
        => [.. RowLink().Matches(html).Select(m => Guid.Parse(m.Groups[1].Value))];

    private static string Row(string html, Guid run)
    {
        var start = html.IndexOf($"<tr data-run=\"{run:D}\"", StringComparison.Ordinal);
        Assert.True(start >= 0, $"no row for run {run}");
        return html[start..html.IndexOf("</tr>", start, StringComparison.Ordinal)];
    }

    private const string HiddenHint = "Only controls whose scope is your whole view show here. A control on one of your runs shows on that run's page.";

    private static string ControlsCardOf(string html)
    {
        var start = html.IndexOf("<div class=\"bw-card ag-runs-controls\">", StringComparison.Ordinal);
        Assert.True(start >= 0, "the page has no Active controls card");
        return html[start..];
    }

    private static string LastCellTone(string row)
        => GlyphCell().Matches(row).Last().Groups[1].Value;

    private static string Ids(params Guid[] runs) => string.Join(",", runs.Select(r => r.ToString("D")).Order(StringComparer.Ordinal));

    [GeneratedRegex("<tr data-run=\"([0-9a-f-]{36})\"")]
    private static partial Regex RowLink();

    [GeneratedRegex("<i class=\"ag-glyph__c ag-glyph__c--([a-z]+)\"></i>")]
    private static partial Regex GlyphCell();

    [GeneratedRegex("<p class=\"ag-callout__title\">([^<]+)</p>")]
    private static partial Regex CalloutTitle();

    [GeneratedRegex("<td data-label=\"verb\">")]
    private static partial Regex ControlRow();

    [GeneratedRegex("<a class=\"bw-btn bw-btn--sm\" href=\"([^\"]+)\">Older")]
    private static partial Regex OlderLink();
}

internal sealed record EveryKind(Guid Approval, Guid Budget, Guid Failed, Guid Paused, Guid Quarantined, Guid Completed, Guid Signal, Guid NearBudget);

internal sealed partial class PageHost
{
    public async Task<EveryKind> StartEveryKindAsync()
    {
        var approval = await StartAsync<PageRefundAgent>(ScopeAttributes.From([new("tenant", "acme")]));
        var budget = await StartAsync<PageRefundAgent>(ScopeAttributes.From([new("tenant", "acme")]));
        var failed = await StartAsync<PageFailAgent>(ScopeAttributes.From([new("tenant", "acme")]));
        var paused = await StartAsync<PageWaitAgent>(ScopeAttributes.From([new("tenant", "initech")]));
        var quarantined = await StartAsync<PageWaitAgent>(ScopeAttributes.From([new("tenant", "globex")]));
        var completed = await StartAsync<PageSkipAgent>(ScopeAttributes.From([new("tenant", "acme")]));
        var signal = await StartAsync<PageWaitAgent>(ScopeAttributes.From([new("tenant", "acme")]));
        var spend = await StartAsync<PageSpendAgent>(ScopeAttributes.From([new("tenant", "acme")]));

        await UntilAsync(approval, r => r.Wait?.Reason == AgentWaitReason.Approval);
        var hash = (await UntilAsync(budget, r => r.Wait?.Reason == AgentWaitReason.Approval)).Wait!.Approval!.ActionHash;
        await Operator.SetBudgetAsync(new AgentBudgetRequest
        {
            Scope = AgentBudgetScope.Run(budget), Unit = PageRefundAgent.Unit, Mode = BudgetMode.Hard, Limit = 10_000, Actor = "dana",
        });
        await Agents.ApproveAsync(budget, hash, "bob");
        await UntilAsync(budget, r => r.Wait?.Reason == AgentWaitReason.BudgetExhausted);
        await DoneAsync(failed);
        await DoneAsync(completed);
        await UntilAsync(paused, r => r.Wait?.Reason == AgentWaitReason.Signal);
        await Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Disable, Scope = AgentControlScope.Run(paused), Actor = "dana", Reason = "hotfix",
        });
        await UntilAsync(paused, r => r.Wait?.Reason == AgentWaitReason.Paused);
        await UntilAsync(quarantined, r => r.Wait?.Reason == AgentWaitReason.Signal);
        await Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = ControlVerb.Quarantine, Scope = AgentControlScope.Attribute("tenant", "globex"), Actor = "erin", Reason = "review",
        });
        await UntilAsync(quarantined, r => r.Wait?.Reason == AgentWaitReason.Quarantined);
        await UntilAsync(signal, r => r.Wait?.Reason == AgentWaitReason.Signal);
        await UntilAsync(spend, r => r.Status == AgentRunStatus.Running && r.Totals.Spend.GetValueOrDefault(PageRefundAgent.Unit) == PageSpendAgent.Spent);

        var every = new EveryKind(approval, budget, failed, paused, quarantined, completed, signal, spend);
        await SettledAsync(approval, budget, failed, paused, quarantined, completed, signal, spend);
        return every;
    }

    public async Task SettledAsync(params Guid[] runs)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            var listed = new Dictionary<Guid, AgentRunSummary>();
            AgentRunCursor? after = null;
            do
            {
                var page = await Monitor.ListRunsAsync(new AgentRunListQuery { After = after, Limit = 50 }, timeout.Token);
                foreach (var summary in page.Runs)
                {
                    listed[summary.RunId] = summary;
                }
                after = page.Next;
            }
            while (after is not null);
            var settled = true;
            foreach (var id in runs)
            {
                var run = await Agents.GetRunAsync(id, timeout.Token);
                settled &= listed.TryGetValue(id, out var summary) && summary.Status == run!.Status && summary.Wait?.Reason == run.Wait?.Reason
                    && summary.NodeExecutions == run.Totals.NodeExecutions;
            }
            if (settled)
            {
                return;
            }
            await Task.Delay(100, timeout.Token);
        }
    }
}
