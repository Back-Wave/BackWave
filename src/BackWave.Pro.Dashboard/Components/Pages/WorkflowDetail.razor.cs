using System.Globalization;
using BackWave.Dashboard;
using BackWave.Monitor;
using BackWave.Storage;
using Microsoft.AspNetCore.Components;

namespace BackWave.Pro.Dashboard;

// Code-behind for WorkflowDetail. The status glyphs and the graph client script are C# raw string
// literals; they live here rather than in the .razor @code block so the C# compiler (not the
// per-target-framework Razor parser) reads them, which keeps the component compiling across every
// shipped TFM. The Razor markup partial sees these members by name.

/// <summary>The BackWave Pro Workflow graph page: the member DAG laid out by dependency depth with
/// each member's live state, the immutable Dependency edges, and an inline Job detail panel for the
/// selected member. Not consumer API — the Pro dashboard surface renders it.</summary>
public partial class WorkflowDetail
{
    /// <summary>Path the dashboard is mounted at (the request PathBase), e.g. <c>/backwave</c>.</summary>
    [Parameter, EditorRequired] public string BasePath { get; set; } = "";

    /// <summary>The Workflow being viewed: its members, structural edges, and derived status.</summary>
    [Parameter, EditorRequired] public WorkflowView Workflow { get; set; } = null!;

    /// <summary>The actions the viewer is permitted to take (gates the Cancel Workflow control).</summary>
    [Parameter, EditorRequired] public DashboardActions Actions { get; set; } = DashboardActions.None;

    /// <summary>The agent run this Workflow is a segment of, when the viewer may view that run; null otherwise.</summary>
    [Parameter] public Guid? AgentRunId { get; set; }

    /// <summary>Why the viewer may not cancel this Workflow, or null: an Agents run ends only by a Cancel control.</summary>
    [Parameter] public string? CancelRefusal { get; set; }

    /// <summary>The member selected via <c>?member=</c>, whose Job detail renders below the graph; null when none.</summary>
    [Parameter] public JobSnapshot? Selected { get; set; }

    /// <summary>The selected member's remaining gating parents; empty unless it is Awaiting Parent.</summary>
    [Parameter] public IReadOnlyList<Guid> SelectedGatingParents { get; set; } = [];

    /// <summary>The selected member's Transition Log, oldest first.</summary>
    [Parameter] public IReadOnlyList<JobTransition> SelectedHistory { get; set; } = [];

    /// <summary>Whether the global Job History Policy is Off — applies to every job.</summary>
    [Parameter] public bool HistoryDisabled { get; set; }

    /// <summary>Whether the viewer may see the selected member's sensitive content.</summary>
    [Parameter] public bool SelectedCanViewSensitiveData { get; set; }

    /// <summary>The selected member's payload, or null when withheld/absent.</summary>
    [Parameter] public JobPayloadView? SelectedPayload { get; set; }

    /// <summary>The selected member's Job Output, or null when withheld/absent.</summary>
    [Parameter] public JobPayloadView? SelectedOutput { get; set; }

    /// <summary>Pixels, invariant-formatted — never the ambient culture's decimal comma in a style or SVG path.</summary>
    private static string Px(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    private const double MinControlReach = 28;

    private static string EdgePath(WorkflowGraphLayout.Edge e, bool flowsDown)
    {
        if (flowsDown)
        {
            var dy = Math.Max(MinControlReach, (e.Y2 - e.Y1) / 2);
            return string.Create(CultureInfo.InvariantCulture,
                $"M {e.X1} {e.Y1} C {e.X1} {e.Y1 + dy} {e.X2} {e.Y2 - dy} {e.X2} {e.Y2}");
        }
        var dx = Math.Max(MinControlReach, (e.X2 - e.X1) / 2);
        return string.Create(CultureInfo.InvariantCulture,
            $"M {e.X1} {e.Y1} C {e.X1 + dx} {e.Y1} {e.X2 - dx} {e.Y2} {e.X2} {e.Y2}");
    }

    /// <summary>The small status glyph drawn on a node, by job state.</summary>
    private static MarkupString StateGlyph(JobState state) => (MarkupString)(state switch
    {
        JobState.Succeeded =>
            """<svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="9"/><path d="M8.5 12.5 11 15l4.5-5"/></svg>""",
        JobState.Leased =>
            """<svg class="bw-gnode__spin" width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round"><path d="M12 3a9 9 0 1 0 9 9" opacity="0.9"/></svg>""",
        JobState.DeadLettered or JobState.Quarantined =>
            """<svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="9"/><path d="M12 7.5v5"/><path d="M12 16h.01" stroke-width="2.2"/></svg>""",
        JobState.Cancelled =>
            """<svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="9"/><path d="M9 9l6 6M15 9l-6 6"/></svg>""",
        JobState.AwaitingParent =>
            """<svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><rect x="5" y="11" width="14" height="9" rx="2"/><path d="M8 11V8a4 4 0 0 1 8 0v3"/></svg>""",
        _ => // Scheduled and any future non-terminal state: a clock
            """<svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="9"/><path d="M12 7.5V12l3 2"/></svg>""",
    });

    private const string GraphScript =
        """
        <script>
        (function () {
            var root = document.querySelector('[data-graph]');
            if (!root) return;
            var pane = root.querySelector('[data-graph-pane]');
            var canvas = root.querySelector('[data-graph-canvas]');
            if (!pane || !canvas) return;
            var mini = root.querySelector('[data-graph-minimap]');
            var miniView = root.querySelector('[data-graph-view]');
            var controls = document.querySelector('[data-graph-controls]');
            var miniToggle = controls.querySelector('[data-graph-minimap-toggle]');
            var cw = parseFloat(canvas.getAttribute('data-w')) || canvas.offsetWidth;
            var ch = parseFloat(canvas.getAttribute('data-h')) || canvas.offsetHeight;
            var scale = 1, minS = 0.2, maxS = 2.5;

            function clamp(s) { return Math.min(maxS, Math.max(minS, s)); }
            function paneClientBox() {
                var r = pane.getBoundingClientRect();
                var left = r.left + pane.clientLeft, top = r.top + pane.clientTop;
                return { left: left, top: top, right: left + pane.clientWidth, bottom: top + pane.clientHeight };
            }
            function syncMini() {
                if (!miniView) return;
                var vx = pane.scrollLeft / scale, vy = pane.scrollTop / scale;
                miniView.setAttribute('x', vx);
                miniView.setAttribute('y', vy);
                miniView.setAttribute('width', Math.min(cw - vx, pane.clientWidth / scale));
                miniView.setAttribute('height', Math.min(ch - vy, pane.clientHeight / scale));
                var over = pane.scrollWidth > pane.clientWidth + 1 || pane.scrollHeight > pane.clientHeight + 1;
                root.classList.toggle('is-overflowing', over);
                miniToggle.disabled = !over;
                titleMini();
            }
            function titleMini() {
                miniToggle.title = miniToggle.disabled ? 'The whole graph is in view, so no minimap shows'
                    : root.classList.contains('is-minimap-off') ? 'Show minimap' : 'Hide minimap';
            }
            function onScrollbar(e) {
                var v = paneClientBox();
                return e.clientX >= v.right || e.clientY >= v.bottom;
            }
            // Client positions of canvas points come from the layout, never from the rects of the
            // zoomed canvas: older WebKit and Chrome before 128 report those rects unzoomed.
            function canvasOrigin() {
                return { x: Math.max(0, (pane.clientWidth - cw * scale) / 2), y: Math.max(0, (pane.clientHeight - ch * scale) / 2) };
            }
            function toClient(cx, cy) {
                var v = paneClientBox(), o = canvasOrigin();
                return { x: v.left + o.x + cx * scale - pane.scrollLeft, y: v.top + o.y + cy * scale - pane.scrollTop };
            }
            function toCanvas(x, y) {
                var v = paneClientBox(), o = canvasOrigin();
                return { x: (x - v.left - o.x + pane.scrollLeft) / scale, y: (y - v.top - o.y + pane.scrollTop) / scale };
            }
            function setScale(s) {
                scale = s;
                canvas.style.zoom = s;
            }
            function centerOn(x, y, horizontal, vertical) {
                var v = paneClientBox();
                if (horizontal) pane.scrollLeft += x - (v.left + v.right) / 2;
                if (vertical) pane.scrollTop += y - (v.top + v.bottom) / 2;
            }
            function zoomAt(factor, x, y) {
                var ns = clamp(scale * factor);
                if (ns === scale) return;
                var p = toCanvas(x, y);
                setScale(ns);
                var v = paneClientBox(), o = canvasOrigin();
                pane.scrollLeft = v.left + o.x + p.x * ns - x;
                pane.scrollTop = v.top + o.y + p.y * ns - y;
                syncMini();
            }
            var minReadableScale = 0.7;
            function fitScale() { return Math.max(minReadableScale, Math.min(1, pane.clientWidth / cw)); }
            function fit() {
                lockPaneHeightToFit();
                pane.scrollLeft = 0;
                pane.scrollTop = 0;
                syncMini();
            }
            var fitted = 0;
            function lockPaneHeightToFit() {
                pane.style.height = '';
                fitted = fitScale();
                setScale(fitted);
                pane.style.height = pane.offsetHeight + 'px';
            }
            function revealSelected() {
                var node = canvas.querySelector('.bw-gnode.is-selected');
                if (!node) return;
                function nodeBox() {
                    var l = parseFloat(node.style.left), t = parseFloat(node.style.top);
                    var a = toClient(l, t), b = toClient(l + parseFloat(node.style.width), t + parseFloat(node.style.height));
                    return { left: a.x, top: a.y, right: b.x, bottom: b.y };
                }
                var n = nodeBox(), v = paneClientBox();
                var outX = n.left < v.left || n.right > v.right, outY = n.top < v.top || n.bottom > v.bottom;
                var m = mini ? mini.getBoundingClientRect() : null;
                var underMini = !!m && m.width > 0 && n.right > m.left && n.left < m.right && n.bottom > m.top && n.top < m.bottom;
                if (outX || outY || underMini) {
                    centerOn((n.left + n.right) / 2, (n.top + n.bottom) / 2, outX || underMini, outY || underMini);
                    n = nodeBox();
                }
                if (n.top < 0) window.scrollBy(0, n.top);
                else if (n.bottom > window.innerHeight) window.scrollBy(0, n.bottom - window.innerHeight);
            }

            root.classList.add('is-interactive');
            controls.hidden = false;

            pane.addEventListener('wheel', function (e) {
                // Pinch on a trackpad arrives as a wheel with ctrlKey.
                if (!e.ctrlKey && !e.metaKey) return;
                e.preventDefault();
                zoomAt(Math.exp(-e.deltaY * 0.002), e.clientX, e.clientY);
            }, { passive: false });
            pane.addEventListener('scroll', syncMini, { passive: true });

            var dragging = false, moved = false, sx = 0, sy = 0, sl = 0, st = 0;
            pane.addEventListener('pointerdown', function (e) {
                moved = false;
                if (e.button !== 0 || e.pointerType === 'touch') return;
                if (onScrollbar(e)) return;
                dragging = true; moved = false;
                sx = e.clientX; sy = e.clientY; sl = pane.scrollLeft; st = pane.scrollTop;
            });
            pane.addEventListener('pointermove', function (e) {
                if (!dragging) return;
                var dx = e.clientX - sx, dy = e.clientY - sy;
                // Capturing on pointerdown would retarget the trailing click to the pane,
                // so a plain click on a node would never reach its link.
                if (!moved && Math.abs(dx) + Math.abs(dy) > 4) {
                    moved = true;
                    try { pane.setPointerCapture(e.pointerId); } catch (_) {}
                }
                if (!moved) return;
                pane.scrollLeft = sl - dx;
                pane.scrollTop = st - dy;
            });
            function end(e) {
                if (!dragging) return;
                dragging = false;
                try { pane.releasePointerCapture(e.pointerId); } catch (_) {}
            }
            pane.addEventListener('pointerup', end);
            pane.addEventListener('pointercancel', function (e) { end(e); moved = false; });
            pane.addEventListener('click', function (e) {
                if (moved) { e.preventDefault(); e.stopPropagation(); moved = false; }
            }, true);

            controls.querySelectorAll('[data-graph-zoom]').forEach(function (btn) {
                btn.addEventListener('click', function () {
                    var v = paneClientBox(), kind = btn.getAttribute('data-graph-zoom');
                    if (kind === 'fit') fit();
                    else zoomAt(kind === 'in' ? 1.2 : 0.8, (v.left + v.right) / 2, (v.top + v.bottom) / 2);
                });
            });

            var miniKey = 'bw-graph-minimap';
            function showMini(on) {
                root.classList.toggle('is-minimap-off', !on);
                miniToggle.setAttribute('aria-pressed', on ? 'true' : 'false');
                titleMini();
            }
            try { showMini(localStorage.getItem(miniKey) !== 'off'); } catch (_) {}
            miniToggle.addEventListener('click', function () {
                var turnOn = root.classList.contains('is-minimap-off');
                showMini(turnOn);
                try { localStorage.setItem(miniKey, turnOn ? 'on' : 'off'); } catch (_) {}
            });

            if (mini) {
                mini.addEventListener('click', function (e) {
                    var svg = mini.querySelector('svg');
                    if (!svg) return;
                    var r = svg.getBoundingClientRect();
                    var s = Math.min(r.width / cw, r.height / ch);
                    var ox = (r.width - cw * s) / 2, oy = (r.height - ch * s) / 2;
                    var canX = (e.clientX - r.left - ox) / s, canY = (e.clientY - r.top - oy) / s;
                    var target = toClient(canX, canY);
                    centerOn(target.x, target.y, true, true);
                });
            }

            var stateKey = 'bw-graph-scroll:' + location.pathname;
            function saveState() {
                try {
                    sessionStorage.setItem(stateKey, JSON.stringify({ s: scale, f: scale === fitted, x: pane.scrollLeft, y: pane.scrollTop, sc: window.scrollY }));
                } catch (_) {}
            }
            var restoredScrollY = null;
            function restoreState() {
                try {
                    var saved = JSON.parse(sessionStorage.getItem(stateKey) || 'null');
                    if (!saved || typeof saved.s !== 'number') return;
                    if (!saved.f) setScale(clamp(saved.s));
                    pane.scrollLeft = saved.x;
                    pane.scrollTop = saved.y;
                    syncMini();
                    if (typeof saved.sc === 'number') restoredScrollY = saved.sc;
                } catch (_) {}
            }
            function settle() {
                if (restoredScrollY !== null) window.scrollTo(0, restoredScrollY);
                revealSelected();
            }

            fit();
            restoreState();
            settle();
            window.addEventListener('load', settle);
            window.addEventListener('pagehide', saveState);
            window.addEventListener('resize', function () {
                if (scale === fitted) lockPaneHeightToFit();
                syncMini();
            });
        })();
        </script>
        """;
}
