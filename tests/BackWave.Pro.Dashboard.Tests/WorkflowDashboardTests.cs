using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using BackWave.Dashboard;
using BackWave.Monitor;
using BackWave.Operations;
using BackWave.Storage;
using BackWave.Storage.InMemory;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace BackWave.Pro.Dashboard.Tests;

/// <summary>
/// HTTP-level tests for the BackWave Pro Workflows dashboard surface, contributed into the free
/// dashboard through the extension seam: the list, the graph/detail view, the inline member panel, and
/// the gated cancel. The host registers the Pro dashboard (<c>AddBackWaveProDashboard</c>) over the
/// unchanged free dashboard, so these exercise exactly what a consumer who installs the Pro dashboard
/// package gets. A Workflow's status is always a PROJECTION of its members (failure dominates), never
/// stored.
/// </summary>
public sealed class WorkflowDashboardTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);

    /// <summary>A host with the free dashboard mounted at /backwave and the Pro dashboard surfaces
    /// registered over it (unlicensed — the realistic free-use default), so the Workflows surface is
    /// present exactly because the Pro dashboard package is installed.</summary>
    private static async Task<(WebApplication App, InMemoryJobStore Store, HttpClient Http)> StartAsync(
        BackWaveDashboardOptions? options = null)
    {
        var store = new InMemoryJobStore();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(new BackWaveMonitor(store, registry: null));
        builder.Services.AddSingleton(new BackWaveOperator(store));
        builder.Services.AddAntiforgery(); // Operator Actions are antiforgery-protected POSTs
        builder.Services.AddBackWavePro(license: null);   // Pro present (unlicensed); features run in full
        builder.Services.AddBackWaveProDashboard();        // contributes the Workflows surface via the seam

        var app = builder.Build();
        app.UseBackWaveDashboard("/backwave", options);
        await app.StartAsync();
        return (app, store, app.GetTestClient());
    }

    /// <summary>A member NewJob with the given id, ready for a WorkflowDefinition.</summary>
    private static NewJob Member(Guid id, string wireName, IReadOnlyList<Guid>? parents = null, string queue = "default")
        => new NewJob(id, wireName, "{}"u8.ToArray(), queue, T0) { Parents = parents ?? [] };

    /// <summary>Enqueues a two-member linear Workflow (charge → receipt) and returns the ids.</summary>
    private static async Task<(Guid WorkflowId, Guid Charge, Guid Receipt)> EnqueueLinearWorkflowAsync(
        InMemoryJobStore store, string? name = "order-flow", DateTimeOffset? createdAt = null)
    {
        var workflowId = Guid.NewGuid();
        var charge = Guid.NewGuid();
        var receipt = Guid.NewGuid();
        var definition = new WorkflowDefinition
        {
            WorkflowId = workflowId,
            Name = name,
            Members = [Member(charge, "charge"), Member(receipt, "receipt", parents: [charge])],
        };
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(definition, createdAt ?? T0));
        return (workflowId, charge, receipt);
    }

    [Fact]
    public async Task Workflows_ListRendersWithDerivedStatusBadges_OrderedByCreatedAt()
    {
        var (app, store, http) = await StartAsync();
        await using (app)
        {
            // Newest first: a Running flow created at T0, then a fully-Succeeded one created later.
            // The paged list orders by CreatedAt descending, so the later-created Workflow leads.
            var running = await EnqueueLinearWorkflowAsync(store, "running-flow", createdAt: T0);
            var (doneId, doneCharge, doneReceipt) = await EnqueueLinearWorkflowAsync(store, "done-flow", createdAt: T0.AddMinutes(1));
            await DriveToTerminalAsync(store, doneCharge, new JobOutcome.Success());
            await DriveToTerminalAsync(store, doneReceipt, new JobOutcome.Success());

            var html = await http.GetStringAsync("/backwave/workflows");

            Assert.Contains("data-screen-label=\"Workflows\"", html);
            Assert.Contains("running-flow", html);
            Assert.Contains("done-flow", html);
            // The derived status badges: the first is still Running, the second every-member-Succeeded.
            Assert.Contains("Running", html);
            Assert.Contains("Succeeded", html);
            // CreatedAt ordering (newest first): the later done flow appears before the T0 running flow.
            AssertWorkflowsAppearInOrder(html, doneId, running.WorkflowId);
            // Two workflows fit on one page, so there is no next-page link.
            Assert.DoesNotContain("Next page", html);
        }
    }

    [Fact]
    public async Task Workflows_PagesThroughTheFullSet_ViaTheCursor_NewestFirst()
    {
        var (app, store, http) = await StartAsync();
        await using (app)
        {
            // One more than the dashboard's page size (50), so the first page overflows by exactly one row.
            const int pageSize = 50;
            var ids = new List<Guid>();
            for (var i = 0; i <= pageSize; i++)
            {
                ids.Add((await EnqueueLinearWorkflowAsync(store, $"flow-{i:D3}", createdAt: T0.AddMinutes(i))).WorkflowId);
            }

            var firstPage = await http.GetStringAsync("/backwave/workflows");
            // The page holds the newest 50 workflows, in order; the oldest is left for page two.
            AssertWorkflowsAppearInOrder(firstPage, [.. Enumerable.Reverse(ids).Take(pageSize)]);
            Assert.DoesNotContain($"/workflows/{ids[0]}", firstPage);
            var next = Regex.Match(firstPage, "href=\"(/backwave/workflows\\?after=[^\"]+)\"");
            Assert.True(next.Success, "The overflowing first page should offer a next-page link.");
            var nextHref = WebUtility.HtmlDecode(next.Groups[1].Value);
            Assert.Equal($"/backwave/workflows?after={ids[1]}&at={T0.AddMinutes(1).UtcTicks}", nextHref);

            var secondPage = await http.GetStringAsync(nextHref);
            Assert.Contains($"/workflows/{ids[0]}", secondPage);
            Assert.DoesNotContain($"/workflows/{ids[1]}", secondPage);
            Assert.DoesNotContain("Next page", secondPage);

            // The live refresh streams the same page for the same URL, cursor included: the client
            // opens the SSE stream on its own location, so a paged view stays on its page.
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var response = await http.GetAsync(nextHref + "&live=1", HttpCompletionOption.ResponseHeadersRead, cts.Token);
            Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
            await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
            using var reader = new StreamReader(stream);
            var received = "";
            while (!received.Contains("</table>", StringComparison.Ordinal))
            {
                var line = await reader.ReadLineAsync(cts.Token);
                if (line is null) break;
                received += line + "\n";
            }
            Assert.Contains($"/workflows/{ids[0]}", received);
            Assert.DoesNotContain($"/workflows/{ids[1]}", received);
        }
    }

    [Theory]
    [InlineData("after=not-a-guid&at=1")]
    [InlineData("after=0f0f0f0f-0f0f-0f0f-0f0f-0f0f0f0f0f0f&at=not-ticks")]
    [InlineData("after=0f0f0f0f-0f0f-0f0f-0f0f-0f0f0f0f0f0f&at=9223372036854775807")]
    public async Task Workflows_MalformedCursor_ShowsTheFirstPage(string queryString)
    {
        // A hand-edited or stale link must not turn into a server fault: a cursor that does not parse
        // (including ticks outside the DateTimeOffset range) falls back to the first page.
        var (app, store, http) = await StartAsync();
        await using (app)
        {
            var workflow = await EnqueueLinearWorkflowAsync(store, "flow-a", createdAt: T0);

            using var response = await http.GetAsync($"/backwave/workflows?{queryString}");

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains($"/workflows/{workflow.WorkflowId}", await response.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task WorkflowDetail_RendersTheDag_WithPerMemberState_AndEdges()
    {
        var (app, store, http) = await StartAsync();
        await using (app)
        {
            var (workflowId, charge, receipt) = await EnqueueLinearWorkflowAsync(store);
            // The parent succeeds; the child is then released to Scheduled (no longer Awaiting Parent).
            await DriveToTerminalAsync(store, charge, new JobOutcome.Success());

            var html = await http.GetStringAsync($"/backwave/workflows/{workflowId}");

            Assert.Contains("data-screen-label=\"Workflow\"", html);
            Assert.Contains("Member graph", html);
            Assert.Contains("2 members", html);
            // Per-member state badges and drill-through links to each Job detail page.
            Assert.Contains($"/backwave/jobs/{charge}", html);
            Assert.Contains($"/backwave/jobs/{receipt}", html);
            Assert.Contains("Succeeded", html); // the charged parent
            // The structural edge is surfaced as the child's "depends on" parent — the parent appears
            // BEFORE the child (dependency order), so the charge node leads the receipt node.
            AssertAppearInOrder(html, charge, receipt);
        }
    }

    [Fact]
    public async Task WorkflowDetail_RendersTheGraphCanvas_WithNodesEdgesAndMinimap()
    {
        var (app, store, http) = await StartAsync();
        await using (app)
        {
            var (workflowId, charge, receipt) = await EnqueueLinearWorkflowAsync(store);

            var html = await http.GetStringAsync($"/backwave/workflows/{workflowId}");

            // The pan/zoom canvas, its node boxes, an SVG edge for the structural dependency, the
            // minimap, and the graph script that drives them all.
            Assert.Contains("data-graph", html);
            Assert.Contains("bw-gnode", html);
            Assert.Contains("class=\"bw-graph__edge", html);
            Assert.Contains("data-graph-minimap", html);
            Assert.Contains("data-graph-pane", html);
            // Each node still drills through to its standalone Job detail page (the "open" link).
            Assert.Contains($"/backwave/jobs/{charge}", html);
            Assert.Contains($"/backwave/jobs/{receipt}", html);
            // No member selected ⇒ no inline Job detail panel below the graph.
            Assert.DoesNotContain("Transition Log", html);
        }
    }

    [Fact]
    public async Task WorkflowDetail_ZoomControls_SitInTheCardHeader_OutsideTheDrawing()
    {
        var (app, store, http) = await StartAsync();
        await using (app)
        {
            var (workflowId, _, _) = await EnqueueLinearWorkflowAsync(store);

            var html = await http.GetStringAsync($"/backwave/workflows/{workflowId}");

            var header = html.IndexOf("<span class=\"bw-card__title\">Member graph</span>", StringComparison.Ordinal);
            var drawing = html.IndexOf("<div class=\"bw-graph\" data-graph>", StringComparison.Ordinal);
            Assert.True(header >= 0 && drawing > header, "The member graph card renders its header, then the drawing.");
            var headerToDrawing = html[header..drawing];
            Assert.Matches("<div class=\"bw-graph__controls\" data-graph-controls hidden\\b", headerToDrawing);
            foreach (var kind in (string[])["in", "out", "fit"])
            {
                Assert.Contains($"data-graph-zoom=\"{kind}\"", headerToDrawing);
                Assert.Single(Regex.Matches(html, $"data-graph-zoom=\"{kind}\""));
            }
        }
    }

    [Fact]
    public async Task WorkflowDetail_Minimap_ShowsOnlyInAFrameWiderThan800px_AndOnlyWhileTheViewerKeepsItOn()
    {
        var (app, store, http) = await StartAsync();
        await using (app)
        {
            var (workflowId, _, _) = await EnqueueLinearWorkflowAsync(store);

            var html = await http.GetStringAsync($"/backwave/workflows/{workflowId}");

            var rules = CssRules(html);
            Assert.Contains(rules, r => r.AtRules.Count == 0 && r.Selector == ".bw-graph__minimap"
                && Regex.IsMatch(r.Declarations, @"display\s*:\s*none"));
            var shows = rules.Where(r => Displays(r, ".bw-graph__minimap")).ToList();
            Assert.NotEmpty(shows);
            foreach (var rule in shows)
            {
                Assert.True(MinContentWidth(rule) > 800, $"`{rule.Selector}` shows the minimap in a frame of 800 px or less.");
                Assert.Contains(":not(.is-minimap-off)", rule.Selector);
            }
        }
    }

    [Fact]
    public async Task WorkflowDetail_MinimapToggle_SitsWithTheZoomControls_InTheSameFramesAsTheMinimap()
    {
        var (app, store, http) = await StartAsync();
        await using (app)
        {
            var (workflowId, _, _) = await EnqueueLinearWorkflowAsync(store);

            var html = await http.GetStringAsync($"/backwave/workflows/{workflowId}");

            var controls = Regex.Match(html, "<div class=\"bw-graph__controls\"[^>]*>(.*?)</div>", RegexOptions.Singleline);
            Assert.True(controls.Success, "The member graph card renders its zoom controls.");
            var toggle = Regex.Match(controls.Groups[1].Value, "<button\\b[^>]*\\bdata-graph-minimap-toggle\\b[^>]*>");
            Assert.True(toggle.Success, "The zoom controls hold the minimap toggle.");
            foreach (var attribute in (string[])["type=\"button\"", "class=\"bw-graph__minimap-toggle\"", "aria-pressed=\"true\"", "aria-label=\"Minimap\""])
            {
                Assert.Contains(attribute, toggle.Value);
            }
            var rules = CssRules(html);
            Assert.Contains(rules, r => r.AtRules.Count == 0 && r.Selector == ".bw-graph__controls .bw-graph__minimap-toggle"
                && Regex.IsMatch(r.Declarations, @"display\s*:\s*none"));
            var shows = rules.Where(r => Displays(r, ".bw-graph__minimap-toggle")).ToList();
            Assert.NotEmpty(shows);
            Assert.All(shows, rule => Assert.True(MinContentWidth(rule) > 800, $"`{rule.Selector}` shows the toggle in a frame of 800 px or less."));
        }
    }

    [Fact]
    public async Task WorkflowDetail_MinimapToggle_ChangesOnHoverWhilePressed_AndReadsUnpressedWhileItIsDisabled()
    {
        var (app, store, http) = await StartAsync();
        await using (app)
        {
            var (workflowId, _, _) = await EnqueueLinearWorkflowAsync(store);

            var rules = CssRules(await http.GetStringAsync($"/backwave/workflows/{workflowId}"));

            var pressed = rules.Where(r => r.Selector.Contains(".bw-graph__minimap-toggle[aria-pressed=\"true\"]", StringComparison.Ordinal)).ToList();
            Assert.NotEmpty(pressed);
            Assert.All(pressed, r => Assert.Contains(":enabled", r.Selector));
            Assert.Contains(pressed, r => r.Selector.EndsWith(":hover", StringComparison.Ordinal) && Regex.IsMatch(r.Declarations, @"background\s*:"));
            Assert.Contains(rules, r => r.Selector == ".bw-graph__controls .bw-graph__minimap-toggle:disabled" && Regex.IsMatch(r.Declarations, @"cursor\s*:\s*default"));
        }
    }

    private sealed record CssRule(IReadOnlyList<string> AtRules, string Selector, string Declarations);

    private static List<CssRule> CssRules(string html)
    {
        var css = string.Concat(Regex.Matches(html, "<style>(.*?)</style>", RegexOptions.Singleline).Select(m => m.Groups[1].Value));
        css = Regex.Replace(css, @"/\*.*?\*/", "", RegexOptions.Singleline);
        var rules = new List<CssRule>();
        var atRules = new Stack<string>();
        var start = 0;
        for (var i = 0; i < css.Length; i++)
        {
            if (css[i] == '{')
            {
                var prelude = css[start..i].Trim();
                if (prelude.StartsWith('@'))
                {
                    atRules.Push(prelude);
                    start = i + 1;
                    continue;
                }
                var end = css.IndexOf('}', i);
                rules.Add(new CssRule([.. atRules], prelude, css[(i + 1)..end]));
                i = end;
                start = end + 1;
            }
            else if (css[i] == '}')
            {
                atRules.Pop();
                start = i + 1;
            }
        }
        return rules;
    }

    private static bool Displays(CssRule rule, string className) =>
        rule.Selector.Split(',').Any(s => Regex.IsMatch(s.Trim(), Regex.Escape(className) + @"(\[[^\]]*\])?$"))
        && Regex.Match(rule.Declarations, @"(?:^|;)\s*display\s*:\s*([a-z-]+)") is { Success: true } display
        && display.Groups[1].Value != "none";

    private static int MinContentWidth(CssRule rule) => rule.AtRules
        .Select(a => Regex.Match(a, @"^@container\s+content\s*\(\s*min-width\s*:\s*(\d+)px\s*\)$"))
        .Where(m => m.Success)
        .Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture))
        .DefaultIfEmpty(0)
        .Max();

    [Fact]
    public async Task WorkflowDetail_SelectingAMember_RendersItsJobDetailPanelInline()
    {
        var (app, store, http) = await StartAsync();
        await using (app)
        {
            var (workflowId, charge, receipt) = await EnqueueLinearWorkflowAsync(store);
            await DriveToTerminalAsync(store, charge, new JobOutcome.Success());

            // ?member= selects that node in place: the very same JobDetailPanel the Job page renders,
            // with the node marked selected and a link out to the full Job detail page.
            var html = await http.GetStringAsync($"/backwave/workflows/{workflowId}?member={charge}");

            Assert.Contains("Member graph", html);          // graph still shown
            Assert.Contains("is-selected", html);           // the chosen node is highlighted
            Assert.Contains("Transition Log", html);        // the inline detail panel rendered
            Assert.Contains("open full job page", html);     // the link out to the standalone page
            Assert.Contains($"/backwave/jobs/{charge}", html);
        }
    }

    [Fact]
    public async Task WorkflowDetail_SelectingAMember_MarksExactlyThatNodeSelected()
    {
        var (app, store, http) = await StartAsync();
        await using (app)
        {
            var (workflowId, _, receipt) = await EnqueueLinearWorkflowAsync(store);

            var html = await http.GetStringAsync($"/backwave/workflows/{workflowId}?member={receipt}");

            var selected = Regex.Matches(html, "<div class=\"bw-gnode [^\"]*\\bis-selected\\b[^\"]*\"[^>]*>\\s*<a class=\"bw-gnode__hit\" href=\"([^\"]*)\" aria-label=\"([^\"]*)\"");
            var node = Assert.Single(selected);
            Assert.Equal($"/backwave/workflows/{workflowId}", node.Groups[1].Value);
            Assert.Equal("Inspect receipt", node.Groups[2].Value);
        }
    }

    [Fact]
    public async Task WorkflowDetail_InteractiveGraphPane_ScrollsInsteadOfClipping()
    {
        var (app, store, http) = await StartAsync();
        await using (app)
        {
            var (workflowId, _, _) = await EnqueueLinearWorkflowAsync(store);

            var html = await http.GetStringAsync($"/backwave/workflows/{workflowId}");

            Assert.Contains(".bw-graph__pane", html);
            Assert.DoesNotMatch(
                new Regex(@"\.bw-graph\.is-interactive\s+\.bw-graph__pane\s*\{[^}]*overflow\s*:\s*hidden"), html);
        }
    }

    [Fact]
    public async Task WorkflowDetail_ADeepChainFlowsDown_AndAWideFanOutFlowsRight()
    {
        var (app, store, http) = await StartAsync();
        await using (app)
        {
            var chainId = Guid.NewGuid();
            Guid[] chain = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];
            await store.EnqueueWorkflowAsync(new WorkflowDefinition
            {
                WorkflowId = chainId,
                Members = [.. chain.Select((id, i) => Member(id, $"step-{i}", parents: i == 0 ? [] : [chain[i - 1]]))],
            }, T0);
            var fanOutId = Guid.NewGuid();
            var root = Guid.NewGuid();
            Guid[] leaves = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];
            await store.EnqueueWorkflowAsync(new WorkflowDefinition
            {
                WorkflowId = fanOutId,
                Members = [Member(root, "root"), .. leaves.Select((id, i) => Member(id, $"leaf-{i}", parents: [root]))],
            }, T0);

            var down = NodeOrigins(await http.GetStringAsync($"/backwave/workflows/{chainId}"));
            Assert.Equal(4, down.Count);
            Assert.All(down, n => Assert.Equal(down[0].Left, n.Left));
            Assert.True(down.Zip(down.Skip(1)).All(p => p.First.Top < p.Second.Top), "Each step sits below its parent.");

            var right = NodeOrigins(await http.GetStringAsync($"/backwave/workflows/{fanOutId}"));
            Assert.Equal(5, right.Count);
            Assert.All(right.Skip(1), n => Assert.True(n.Left > right[0].Left, "Each leaf sits right of the root."));
            Assert.Equal(4, right.Skip(1).Select(n => n.Top).Distinct().Count());
        }
    }

    [Fact]
    public async Task Workflows_NameAndCreatedCells_NeverWrap()
    {
        var (app, store, http) = await StartAsync();
        await using (app)
        {
            await EnqueueLinearWorkflowAsync(store, "order-fulfillment ORD-9");

            var html = await http.GetStringAsync("/backwave/workflows");

            foreach (var label in (string[])["Name", "Created"])
            {
                var cell = Assert.Single(Regex.Matches(html, $"<td\\b[^>]*data-label=\"{label}\"[^>]*>"));
                Assert.Matches("class=\"[^\"]*\\bnowrap\\b", cell.Value);
            }
        }
    }

    [Fact]
    public async Task WorkflowDetail_MemberNotInThisWorkflow_SelectsNothing()
    {
        var (app, store, http) = await StartAsync();
        await using (app)
        {
            var (workflowId, _, _) = await EnqueueLinearWorkflowAsync(store);

            // A well-formed but foreign member id selects nothing — the graph renders, no panel, no error.
            var resp = await http.GetAsync($"/backwave/workflows/{workflowId}?member={Guid.NewGuid()}");

            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var html = await resp.Content.ReadAsStringAsync();
            Assert.Contains("Member graph", html);
            Assert.DoesNotContain("Transition Log", html);
        }
    }

    [Fact]
    public async Task WorkflowDetail_FailureDominates_IsVisibleAtTheWorkflowLevel()
    {
        var (app, store, http) = await StartAsync();
        await using (app)
        {
            // A Workflow with two independent members: one Succeeds, one Dead-Letters. Failure dominates,
            // so the derived Workflow status is Failed even with a Succeeded sibling.
            var workflowId = Guid.NewGuid();
            var ok = Guid.NewGuid();
            var bad = Guid.NewGuid();
            await store.EnqueueWorkflowAsync(new WorkflowDefinition
            {
                WorkflowId = workflowId,
                Name = "mixed-flow",
                Members = [Member(ok, "ok-step"), Member(bad, "bad-step")],
            }, T0);
            await DriveToTerminalAsync(store, ok, new JobOutcome.Success());
            await DriveToTerminalAsync(store, bad, new JobOutcome.Failure(null, "exhausted"));

            var html = await http.GetStringAsync($"/backwave/workflows/{workflowId}");
            // The Workflow-level status reads Failed (failure dominates), with its blurb.
            Assert.Contains("Failed", html);
            Assert.Contains("failure dominates", html);
            // Both per-member states still show on their nodes.
            Assert.Contains("Succeeded", html);
            Assert.Contains("Dead-Lettered", html);
        }
    }

    [Fact]
    public async Task WorkflowDetail_404sForUnknownId()
    {
        var (app, _, http) = await StartAsync();
        await using (app)
        {
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/backwave/workflows/{Guid.NewGuid()}")).StatusCode);
        }
    }

    [Fact]
    public async Task WorkflowCancel_WorksEndToEnd_WhenAuthorized_AndShowsTheControlOnlyWhileRunning()
    {
        var (app, store, http) = await StartAsync(new BackWaveDashboardOptions
        {
            AuthorizeCancel = _ => ValueTask.FromResult(true),
        });
        await using (app)
        {
            var (workflowId, charge, receipt) = await EnqueueLinearWorkflowAsync(store);

            // Running + Cancel granted ⇒ the Cancel Workflow control renders, with an antiforgery token.
            var (cookie, token) = await AntiforgeryAsync(http, $"/backwave/workflows/{workflowId}");
            Assert.NotEmpty(token);
            var get = await http.GetStringAsync($"/backwave/workflows/{workflowId}");
            Assert.Contains($"/backwave/workflows/{workflowId}/cancel", get);

            var resp = await PostActionAsync(http, $"/backwave/workflows/{workflowId}/cancel", cookie, token);
            Assert.Equal(HttpStatusCode.SeeOther, resp.StatusCode);
            Assert.Equal($"/backwave/workflows/{workflowId}", resp.Headers.Location?.ToString());

            // The fan-out cancelled both non-terminal members; the Workflow now projects Cancelled,
            // distinct from Failed (an operator cancel yields no failed members).
            var monitor = new BackWaveMonitor(store);
            Assert.Equal(JobState.Cancelled, (await monitor.GetJobAsync(charge))!.State);
            Assert.Equal(JobState.Cancelled, (await monitor.GetJobAsync(receipt))!.State);
            Assert.Equal(WorkflowStatus.Cancelled, (await monitor.GetWorkflowAsync(workflowId))!.Status);

            // Now drained (no longer Running), the control is gone.
            var afterHtml = await http.GetStringAsync($"/backwave/workflows/{workflowId}");
            Assert.Contains("Cancelled", afterHtml);
            Assert.DoesNotContain($"/backwave/workflows/{workflowId}/cancel", afterHtml);
        }
    }

    [Fact]
    public async Task WorkflowCancel_OfARun_IsRefused_AndTheControlIsHidden_EvenWhenAuthorized()
    {
        var (app, store, http) = await StartAsync(new BackWaveDashboardOptions
        {
            AuthorizeCancel = _ => ValueTask.FromResult(true),
        });
        await using (app)
        {
            var (plain, _, _) = await EnqueueLinearWorkflowAsync(store);
            var (runId, slotId) = (Guid.NewGuid(), Guid.NewGuid());
            Assert.Equal(WorkflowEnqueueResult.Ok, await store.StartRunAsync(
                new WorkflowDefinition { WorkflowId = runId, Name = "order-follow-up", Members = [Member(slotId, "agent-slot")] },
                T0, new byte[32], "{}"u8.ToArray(), [new RunAttribute(RunAttribute.RunKey, runId.ToString("D"))]));

            var html = await http.GetStringAsync($"/backwave/workflows/{runId}");
            Assert.DoesNotContain($"/backwave/workflows/{runId}/cancel", html);
            Assert.Contains("AgentOperator", html);

            var (cookie, token) = await AntiforgeryAsync(http, $"/backwave/workflows/{plain}");
            var resp = await PostActionAsync(http, $"/backwave/workflows/{runId}/cancel", cookie, token);
            Assert.Equal(HttpStatusCode.SeeOther, resp.StatusCode);
            Assert.Equal($"/backwave/workflows/{runId}", resp.Headers.Location?.ToString());
            Assert.NotEqual(JobState.Cancelled, (await new BackWaveMonitor(store).GetJobAsync(slotId))!.State);
            Assert.Empty(await store.ListAuditRecordsAsync(slotId.ToString()));
        }
    }

    [Fact]
    public async Task WorkflowCancel_IsDenied_AndControlHidden_ForAViewOnlyIdentity()
    {
        var (app, store, http) = await StartAsync(); // all actions default-deny, including Cancel
        await using (app)
        {
            var (workflowId, charge, _) = await EnqueueLinearWorkflowAsync(store);

            // View-only sees the graph, but no Cancel control and no antiforgery token.
            var html = await http.GetStringAsync($"/backwave/workflows/{workflowId}");
            Assert.Contains("Member graph", html);
            Assert.DoesNotContain("/cancel", html);
            Assert.DoesNotContain("__RequestVerificationToken", html);

            // And the POST is refused outright (no new Permission: it is the Cancel Permission).
            var resp = await PostActionAsync(http, $"/backwave/workflows/{workflowId}/cancel", "", "");
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);

            // Nothing was cancelled.
            var monitor = new BackWaveMonitor(store);
            Assert.NotEqual(JobState.Cancelled, (await monitor.GetJobAsync(charge))!.State);
        }
    }

    [Fact]
    public async Task Workflows_RenderThroughTheDesignSystemSpine_ListIsLive_DetailIsStatic()
    {
        var (app, store, http) = await StartAsync();
        await using (app)
        {
            var (workflowId, _, _) = await EnqueueLinearWorkflowAsync(store);

            var list = await http.GetStringAsync("/backwave/workflows");
            Assert.StartsWith("<!DOCTYPE html>", list);
            Assert.Contains("class=\"shell\"", list);
            Assert.Contains("data-screen-label=\"Workflows\"", list);
            Assert.Contains("--wave-500", list);
            Assert.Contains("new EventSource", list);        // the list is a live view
            Assert.DoesNotContain("_framework/blazor", list);

            var detail = await http.GetStringAsync($"/backwave/workflows/{workflowId}");
            Assert.StartsWith("<!DOCTYPE html>", detail);
            Assert.Contains("data-screen-label=\"Workflow\"", detail);
            Assert.DoesNotContain("new EventSource", detail); // the detail page is static
        }
    }

    [Fact]
    public async Task Workflows_NavEntry_IsSlottedAfterFailures()
    {
        var (app, store, http) = await StartAsync();
        await using (app)
        {
            await EnqueueLinearWorkflowAsync(store);

            // The contributed Workflows nav entry appears in the sidebar, slotted right after the
            // built-in Failures entry (its After anchor) and before Observers.
            var html = await http.GetStringAsync("/backwave/");
            var failures = html.IndexOf("/backwave/failures", StringComparison.Ordinal);
            var workflows = html.IndexOf("/backwave/workflows", StringComparison.Ordinal);
            var observers = html.IndexOf("/backwave/observers", StringComparison.Ordinal);
            Assert.True(failures >= 0 && workflows >= 0 && observers >= 0);
            Assert.True(failures < workflows && workflows < observers,
                "The Workflows nav entry should sit between Failures and Observers.");
        }
    }

    /// <summary>Drives one already-enqueued Workflow member to a terminal outcome. Claims the available
    /// batch (worker w1) — sweeping in any claimable siblings, which then sit Leased under w1 — then
    /// reports the target by its current Attempt, whether claimed just now or in an earlier batch.</summary>
    private static async Task DriveToTerminalAsync(InMemoryJobStore store, Guid jobId, JobOutcome outcome)
    {
        await store.ClaimAsync(new ClaimRequest("w1", ["default"], 32, Lease, T0));
        var snapshot = (await new BackWaveMonitor(store).GetJobAsync(jobId))!;
        Assert.Equal(JobState.Leased, snapshot.State); // claimable members are Leased by w1 now
        await store.ReportOutcomeAsync(jobId, "w1", snapshot.Attempt, outcome, T0);
    }

    /// <summary>Asserts each workflow's detail link appears, in the given order, in the rendered HTML.</summary>
    private static void AssertWorkflowsAppearInOrder(string html, params Guid[] workflowIds)
    {
        var positions = workflowIds
            .Select(id => html.IndexOf($"/workflows/{id}", StringComparison.Ordinal))
            .ToList();
        Assert.DoesNotContain(-1, positions);
        for (var i = 1; i < positions.Count; i++)
        {
            Assert.True(positions[i - 1] < positions[i],
                $"Workflow {workflowIds[i - 1]} should appear before {workflowIds[i]}.");
        }
    }

    /// <summary>Asserts each member's Job detail link appears, in the given order, in the rendered HTML.</summary>
    private static void AssertAppearInOrder(string html, params Guid[] jobIds)
    {
        var positions = jobIds
            .Select(id => html.IndexOf($"/jobs/{id}", StringComparison.Ordinal))
            .ToList();
        Assert.DoesNotContain(-1, positions);
        for (var i = 1; i < positions.Count; i++)
        {
            Assert.True(positions[i - 1] < positions[i],
                $"Job {jobIds[i - 1]} should appear before {jobIds[i]}.");
        }
    }

    private static List<(double Left, double Top)> NodeOrigins(string html) =>
        [.. Regex.Matches(html, "<div class=\"bw-gnode [^\"]*\"\\s+style=\"left:([0-9.]+)px;top:([0-9.]+)px;")
            .Select(m => (double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture)))];

    private static async Task<(string Cookie, string Token)> AntiforgeryAsync(HttpClient http, string getPath)
    {
        var get = await http.GetAsync(getPath);
        get.Headers.TryGetValues("Set-Cookie", out var setCookies);
        var cookie = (setCookies ?? [])
            .FirstOrDefault(c => c.Contains(".AspNetCore.Antiforgery"))?.Split(';')[0] ?? "";
        var html = await get.Content.ReadAsStringAsync();
        var token = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        return (cookie, token);
    }

    private static Task<HttpResponseMessage> PostActionAsync(HttpClient http, string path, string cookie, string token)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, path);
        if (cookie.Length > 0)
        {
            req.Headers.Add("Cookie", cookie);
        }
        req.Content = new FormUrlEncodedContent(token.Length == 0
            ? []
            : [new KeyValuePair<string, string>("__RequestVerificationToken", token)]);
        return http.SendAsync(req);
    }
}
