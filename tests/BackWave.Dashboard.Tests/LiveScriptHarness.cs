using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BackWave.Dashboard.Tests;

/// <summary>
/// Runs the dashboard's live-refresh script, as a page ships it, under Node against a small stand-in for the DOM, and
/// reports what each scenario left in the live region.
/// </summary>
internal static partial class LiveScriptHarness
{
    public static async Task<IReadOnlyDictionary<string, JsonElement>> RunAsync(string pageHtml)
    {
        var script = LiveScript().Matches(pageHtml).Select(m => m.Groups[1].Value).Single(s => s.Contains("new EventSource", StringComparison.Ordinal));
        var dir = Directory.CreateTempSubdirectory("bw-live-");
        try
        {
            var scriptPath = Path.Combine(dir.FullName, "live.js");
            var harnessPath = Path.Combine(dir.FullName, "harness.js");
            await File.WriteAllTextAsync(scriptPath, script);
            await File.WriteAllTextAsync(harnessPath, Harness);
            var start = new ProcessStartInfo("node", [harnessPath, scriptPath]) { RedirectStandardOutput = true, RedirectStandardError = true };
            Process process;
            try
            {
                process = Process.Start(start)!;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                throw new InvalidOperationException("This test runs the live-refresh script under Node: put node on the PATH.");
            }
            using (process)
            {
                var output = await process.StandardOutput.ReadToEndAsync();
                var error = await process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync();
                Assert.True(process.ExitCode == 0, error);
                return JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(output)!;
            }
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [GeneratedRegex(@"<script>([\s\S]*?)</script>")]
    private static partial Regex LiveScript();

    private const string Harness =
        """
        const vm = require('vm');
        const fs = require('fs');
        const source = fs.readFileSync(process.argv[2], 'utf8');
        const tick = () => new Promise(r => setTimeout(r, 5));

        function element(spec, doc) {
          return {
            tagName: spec.tag.toUpperCase(), id: spec.id || '', open: !!spec.open, scrollTop: 0, scrollLeft: 0, spec,
            textContent: spec.text || '', form: spec.action ? { getAttribute: n => n === 'action' ? spec.action : null } : null,
            getAttribute(name) { return spec[name] === undefined ? null : spec[name]; },
            querySelector(s) { return s === 'summary' && spec.summary ? { textContent: spec.summary } : null; },
            matches(s) { return !!spec.field && s.includes('textarea'); },
            focus() { doc.activeElement = this; },
          };
        }

        function page(children) {
          const listeners = {};
          const doc = { activeElement: null, addEventListener(name, fn) { (listeners[name] = listeners[name] || []).push(fn); }, dispatchEvent(e) { (listeners[e.type] || []).forEach(fn => fn(e)); } };
          const region = {
            children: [], swaps: 0,
            set innerHTML(value) { this.swaps++; this.children = JSON.parse(value).map(s => element(s, doc)); },
            querySelector(s) { return this.children.find(c => c.spec.popoverOpen && s.includes(':popover-open')) || null; },
            querySelectorAll(s) { return this.children.filter(c => s === '*' || c.tagName === s.toUpperCase()); },
            contains(node) { return this.children.includes(node); },
          };
          region.children = children.map(s => element(s, doc));
          doc.body = {};
          doc.activeElement = doc.body;
          const why = { textContent: '' };
          const cue = { hidden: true, querySelector: s => s === '[data-why]' ? why : null, get why() { return why.textContent; } };
          doc.getElementById = id => id === 'bw-live' ? region : id === 'bw-live-held' ? cue : null;
          let stream = null;
          let selection = { isCollapsed: true, rangeCount: 0 };
          const window = {
            location: { href: 'http://localhost/backwave/failures' }, scrollX: 0, scrollY: 0, scrollTo() {},
            addEventListener() {}, getSelection: () => selection,
            EventSource: function (url) { stream = this; this.handlers = {}; this.addEventListener = (n, fn) => { this.handlers[n] = fn; }; this.close = () => {}; },
          };
          window.window = window;
          window.document = doc;
          window.URL = URL;
          window.setTimeout = setTimeout;
          window.Event = function (type) { this.type = type; };
          vm.runInNewContext(source, window);
          return {
            region, doc, cue,
            push(children) { stream.handlers.update({ data: JSON.stringify(children) }); },
            fire(name) { (listeners[name] || []).forEach(fn => fn({})); },
            select(node) { selection = node ? { isCollapsed: false, rangeCount: 1, getRangeAt: () => ({ commonAncestorContainer: node }) } : { isCollapsed: true, rangeCount: 0 }; },
          };
        }

        (async () => {
          const results = {};

          let p = page([{ tag: 'table' }]);
          p.push([{ tag: 'table' }, { tag: 'p' }]);
          results.plain = p.region.swaps === 1 && p.region.children.length === 2;

          p = page([{ tag: 'a', href: '/jobs/1' }]);
          p.doc.activeElement = p.region.children[0];
          p.push([{ tag: 'a', href: '/jobs/1' }]);
          results.focusedLink = p.region.swaps === 1 && p.doc.activeElement === p.region.children[0];

          p = page([{ tag: 'input', field: true }]);
          p.doc.activeElement = p.region.children[0];
          p.push([{ tag: 'input', field: true }]);
          const heldByField = p.region.swaps === 0, fieldCue = !p.cue.hidden && p.cue.why === 'Live updates paused while you edit a field';
          p.doc.activeElement = p.doc.body;
          p.fire('focusout');
          await tick();
          results.field = heldByField && p.region.swaps === 1;
          results.fieldCue = fieldCue && p.cue.hidden;

          p = page([{ tag: 'div', popoverOpen: true }]);
          p.push([{ tag: 'div' }]);
          results.popover = p.region.swaps === 0;
          results.popoverCue = !p.cue.hidden && p.cue.why === 'Live updates paused while a dialog is open';

          p = page([{ tag: 'pre' }]);
          p.select(p.region.children[0]);
          p.push([{ tag: 'pre' }]);
          const heldBySelection = p.region.swaps === 0, cueWhileHeld = !p.cue.hidden && p.cue.why === 'Live updates paused while text is selected';
          p.select(null);
          p.fire('selectionchange');
          await tick();
          results.selection = heldBySelection && p.region.swaps === 1;
          results.selectionCue = cueWhileHeld && p.cue.hidden;

          p = page([{ tag: 'details', summary: 'why', class: 'ag-explain' }, { tag: 'pre', class: 'ag-code' }, { tag: 'a', href: '/x' }]);
          p.region.children[0].open = true;
          p.region.children[1].scrollTop = 120;
          p.doc.activeElement = p.region.children[2];
          p.push([{ tag: 'details', summary: 'why', class: 'ag-explain' }, { tag: 'pre', class: 'ag-code' }, { tag: 'a', href: '/x' }]);
          const [details, pre, link] = p.region.children;
          results.kept = p.region.swaps === 1 && details.open && pre.scrollTop === 120 && p.doc.activeElement === link;

          const requeue = job => ({ tag: 'button', class: 'bw-btn bw-btn--sm', action: `/backwave/jobs/${job}/requeue`, text: 'Requeue', job });
          p = page([requeue('J2'), requeue('J1')]);
          p.doc.activeElement = p.region.children[1];
          p.push([requeue('J3'), requeue('J2'), requeue('J1')]);
          results.prependedRow = p.region.swaps === 1 && p.doc.activeElement.spec.job === 'J1' && p.region.children.includes(p.doc.activeElement);

          const toggle = (queue, paused) => paused
            ? { tag: 'button', class: 'bw-btn bw-btn--primary', action: `/backwave/queues/${queue}/resume`, text: 'Resume', queue }
            : { tag: 'button', class: 'bw-btn bw-btn--sm', action: `/backwave/queues/${queue}/pause`, text: 'Pause', queue };
          p = page([toggle('a', false), toggle('b', false)]);
          p.doc.activeElement = p.region.children[0];
          p.push([toggle('a', true), toggle('b', false)]);
          results.pauseBecameResume = p.region.swaps === 1 && !p.region.children.includes(p.doc.activeElement);

          const copy = { tag: 'button', class: 'bw-copy', text: 'Copy' };
          p = page([copy, copy]);
          p.doc.activeElement = p.region.children[1];
          p.push([copy, copy]);
          results.ambiguous = p.region.swaps === 1 && !p.region.children.includes(p.doc.activeElement);

          p = page([{ tag: 'details', summary: 'why', class: 'ag-explain' }]);
          p.region.children[0].open = true;
          let atSwap = null;
          p.doc.addEventListener('bw:live-swap', () => { atSwap = { swaps: p.region.swaps, open: !!p.region.children[0].open }; });
          p.push([{ tag: 'details', summary: 'why', class: 'ag-explain' }]);
          results.swapEventBeforeRestore = atSwap !== null && atSwap.swaps === 1 && !atSwap.open && p.region.children[0].open;

          process.stdout.write(JSON.stringify(results));
        })().catch(err => { console.error(err); process.exit(1); });
        """;
}

/// <summary>
/// A test that runs the live-refresh script under Node. It skips when node is not on the PATH, so a contributor
/// without Node keeps a green suite. With the <c>CI</c> environment variable set it runs, and fails without Node.
/// </summary>
public sealed class NodeFactAttribute : FactAttribute
{
    public NodeFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI")) && !NodeOnPath())
        {
            Skip = "Runs the live-refresh script under Node, and node is not on the PATH. Install Node to run it.";
        }
    }

    private static bool NodeOnPath() => (Environment.GetEnvironmentVariable("PATH") ?? "")
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        .Any(dir => File.Exists(Path.Combine(dir, OperatingSystem.IsWindows() ? "node.exe" : "node")));
}
