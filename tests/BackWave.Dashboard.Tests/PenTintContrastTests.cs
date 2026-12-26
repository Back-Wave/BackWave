using System.Globalization;
using System.Text.RegularExpressions;

namespace BackWave.Dashboard.Tests;

public sealed partial class PenTintContrastTests
{
    private const double AaText = 4.5;

    [Fact]
    public void TextOnAPenTint_ReadsAtLeast4_5To1_InTheLightAndTheDarkTheme()
    {
        var css = Comment().Replace(DesignSystem.Css, "");
        var (light, dark) = Themes(css);

        var pairs = Rule().Matches(css)
            .Select(m => (Selector: m.Groups[1].Value.Trim(), Body: m.Groups[2].Value))
            .Select(r => (r.Selector, Text: TextColor().Match(r.Body), Fill: TintFill().Match(r.Body)))
            .Where(r => r.Text.Success && r.Fill.Success)
            .ToList();
        Assert.Contains(pairs, p => p.Selector == ".bw-badge--green");

        var failing = pairs
            .SelectMany(p => new[] { ("light", light), ("dark", dark) }.Select(theme =>
                (p.Selector, Theme: theme.Item1, Ratio: Contrast(Resolve(p.Text.Groups[1].Value, theme.Item2), Resolve(p.Fill.Groups[1].Value, theme.Item2)))))
            .Where(p => p.Ratio < AaText)
            .Select(p => $"{p.Selector} ({p.Theme}) {p.Ratio.ToString("0.00", CultureInfo.InvariantCulture)}:1")
            .ToList();
        Assert.Empty(failing);
    }

    private static readonly string[] PageSurfaces = ["--surface-app", "--surface-card", "--surface-sunken", "--surface-input", "--wave-100"];

    // Graphics, not text: an icon needs 3:1 against what it sits on (WCAG 1.4.11), not 4.5:1.
    private static readonly HashSet<string> Icons =
    [
        ".ag-callout--amber .ag-callout__icon", ".ag-callout--red .ag-callout__icon", ".ag-callout--wave .ag-callout__icon",
        ".ag-g-gate--failed span", ".ag-g-gate--ok span", ".ag-g-gate--running span", ".ag-g-gate--waiting span",
        ".ag-g-node--amber .ag-g-node__icon", ".ag-g-node--green .ag-g-node__icon", ".ag-g-node--red .ag-g-node__icon", ".ag-g-node--wave .ag-g-node__icon",
        ".ag-notice svg", ".ag-notice--no svg",
        ".ag-st__dot--amber", ".ag-st__dot--green", ".ag-st__dot--red", ".ag-st__dot--wave",
        ".ag-tl-row--wait .ag-tl-icon", ".bw-copy.is-copied",
        ".bw-gnode--amber .bw-gnode__icon", ".bw-gnode--green .bw-gnode__icon", ".bw-gnode--red .bw-gnode__icon", ".bw-gnode--wave .bw-gnode__icon",
    ];

    [Fact]
    public void EveryTextColourOfTheDesignSystem_ReadsAtLeast4_5To1_OnItsOwnFillOrEveryPageSurface_InBothThemes()
    {
        var css = Comment().Replace(DesignSystem.Css, "");
        var (light, dark) = Themes(css);

        var rules = Rule().Matches(css)
            .Select(m => (Selector: m.Groups[1].Value.Trim(), Body: m.Groups[2].Value))
            .Select(r => (r.Selector, Text: TextColor().Match(r.Body), Fill: OwnFill().Match(r.Body)))
            .Where(r => r.Text.Success && Paint().IsMatch(r.Text.Groups[1].Value.Trim()))
            .Where(r => !r.Selector.Contains(":disabled", StringComparison.Ordinal))
            .ToList();
        Assert.True(rules.Count > 100, $"only {rules.Count} rules set a text colour");

        var failing = rules
            .SelectMany(r => (r.Fill.Success ? [r.Fill.Groups[1].Value] : PageSurfaces.Select(s => $"var({s})"))
                .SelectMany(surface => new[] { ("light", light), ("dark", dark) }.Select(theme =>
                    (r.Selector, surface, Theme: theme.Item1, Need: Icons.Contains(r.Selector) ? 3 : AaText,
                        Ratio: Contrast(Resolve(r.Text.Groups[1].Value, theme.Item2), Resolve(surface, theme.Item2))))))
            .Where(p => p.Ratio < p.Need)
            .Select(p => $"{p.Selector} on {p.surface} ({p.Theme}) {p.Ratio.ToString("0.00", CultureInfo.InvariantCulture)}:1")
            .ToList();
        Assert.Empty(failing);
    }

    [Fact]
    public void EveryInlineTextColour_ReadsAtLeast4_5To1_OnEveryPageSurface_InBothThemes()
    {
        var (light, dark) = Themes(Comment().Replace(DesignSystem.Css, ""));
        var inline = new[] { "BackWave.Dashboard", "BackWave.Pro.Dashboard" }
            .SelectMany(project => Directory.EnumerateFiles(Path.Combine(SourceDirectory(), project), "*.*", SearchOption.AllDirectories))
            .Where(path => path.EndsWith(".razor", StringComparison.Ordinal) || path.EndsWith(".cs", StringComparison.Ordinal))
            .SelectMany(path => InlineColor().Matches(File.ReadAllText(path)).Select(m => (File: Path.GetFileName(path), Value: m.Groups[1].Value)))
            .ToList();
        Assert.Contains(inline, i => i.Value == "var(--text-secondary)");
        Assert.All(inline, i => Assert.True(
            TokenUse().IsMatch(i.Value) && !Unresolvable().IsMatch(i.Value),
            $"{i.File}: inline color {i.Value} names no design token this test can resolve"));

        var failing = inline
            .SelectMany(i => TokenUse().Matches(i.Value).Select(t => (i.File, Token: t.Groups[1].Value)))
            .Distinct()
            .SelectMany(i => PageSurfaces.SelectMany(surface => new[] { ("light", light), ("dark", dark) }.Select(theme =>
                (i.File, i.Token, surface, Theme: theme.Item1, Ratio: Contrast(Resolve($"var({i.Token})", theme.Item2), Resolve($"var({surface})", theme.Item2))))))
            .Where(p => p.Ratio < AaText)
            .Select(p => $"{p.File}: {p.Token} on {p.surface} ({p.Theme}) {p.Ratio.ToString("0.00", CultureInfo.InvariantCulture)}:1")
            .ToList();
        Assert.Empty(failing);
    }

    public static TheoryData<string, string> RunPageText => new()
    {
        { ".ag-diff__row--add span, .ag-diff__row--add code", "--pen-green-tint" },
        { ".ag-diff__row--del span, .ag-diff__row--del code", "--pen-red-tint" },
        { ".ag-diff__row--same code", "--surface-card" },
        { ".ag-diff__same", "--surface-sunken" },
        { ".ag-wait-row", "--surface-card" },
        { ".ag-wait-row--red", "--surface-card" },
        { ".ag-audit__cut", "--surface-card" },
        { ".ag-audit__cut", "--surface-sunken" },
        { ".ag-st__n", "--surface-card" },
        { ".ag-st__n", "--surface-sunken" },
        { ".ag-st__n", "--wave-100" },
        { ".ag-st__dec", "--wave-100" },
        { ".ag-st__took", "--wave-100" },
        { ".ag-st__att", "--surface-card" },
        { ".ag-st__att", "--surface-sunken" },
        { ".ag-st__att", "--wave-100" },
        { ".ag-err", "--surface-card" },
        { ".ag-err", "--surface-sunken" },
        { ".ag-lane__sub", "--surface-sunken" },
        { ".ag-lane__sub", "--wave-100" },
        { ".ag-chip", "--surface-sunken" },
        { ".ag-tl-name small", "--surface-card" },
        { ".ag-tl-name small", "--wave-100" },
        { ".ag-tl-took", "--wave-100" },
        { ".ag-tl-none", "--surface-card" },
        { ".ag-g-term__label", "--surface-sunken" },
        { ".ag-g-node__start", "--surface-sunken" },
        { ".ag-g-node--off .ag-g-node__text b", "--surface-card" },
        { ".ag-g-node__text small", "--surface-card" },
        { ".ag-g-hidden", "--surface-card" },
        { ".ag-edge-label", "--surface-sunken" },
        { ".ag-edge-label--pending", "--surface-sunken" },
        { ".bw-json__str", "--surface-sunken" },
        { ".bw-json__num", "--surface-sunken" },
        { ".bw-json__bool", "--surface-sunken" },
        { ".bw-graph__controls .bw-graph__minimap-toggle[aria-pressed=\"true\"]:enabled", "--wave-100" },
        { ".bw-tab__count", "--surface-app" },
        { ".bw-tab__count", "--surface-card" },
        { ".ag-runs-lede", "--surface-app" },
        { ".ag-stat__num.ag-is-red", "--surface-card" },
        { ".ag-stat__sub", "--surface-card" },
        { ".ag-runs-note", "--surface-card" },
        { ".ag-why--red", "--surface-card" },
        { ".ag-why--red", "--surface-sunken" },
        { ".ag-why--amber", "--surface-card" },
        { ".ag-why--amber", "--surface-sunken" },
        { ".ag-why__sub", "--surface-card" },
        { ".ag-why__sub", "--surface-sunken" },
        { ".ag-glyph__more", "--surface-card" },
        { ".ag-glyph__more", "--surface-sunken" },
    };

    [Theory]
    [MemberData(nameof(RunPageText))]
    public void RunPageText_ReadsAtLeast4_5To1_OnTheSurfaceItSitsOn_InBothThemes(string selector, string surface)
    {
        var css = Comment().Replace(DesignSystem.Css, "");
        var rule = Assert.Single(Rule().Matches(css), m => m.Groups[1].Value.Trim() == selector && SetsInk(m.Groups[2].Value)).Groups[2].Value;
        var ink = Ink().Match(rule) is { Success: true } paint ? paint.Groups[1].Value : TextColor().Match(rule).Groups[1].Value;
        var (light, dark) = Themes(css);

        var ratios = new[] { ("light", light), ("dark", dark) }
            .Select(theme => (Theme: theme.Item1, Ratio: Contrast(Resolve(ink, theme.Item2), Resolve($"var({surface})", theme.Item2))))
            .Where(r => r.Ratio < AaText)
            .Select(r => $"{r.Theme} {r.Ratio.ToString("0.00", CultureInfo.InvariantCulture)}:1");
        Assert.Empty(ratios);
    }

    private static bool SetsInk(string body) => Ink().IsMatch(body) || TextColor().IsMatch(body);

    private static string SourceDirectory()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var source = Path.Combine(dir.FullName, "src");
            if (Directory.Exists(Path.Combine(source, "BackWave.Dashboard")))
            {
                return source;
            }
        }
        throw new DirectoryNotFoundException($"No directory above {AppContext.BaseDirectory} holds src/BackWave.Dashboard.");
    }

    private static (Dictionary<string, string> Light, Dictionary<string, string> Dark) Themes(string css)
    {
        var light = Tokens(css, @":root");
        var dark = new Dictionary<string, string>(light);
        foreach (var (name, value) in Tokens(css, @"\[data-theme=""dark""\]"))
        {
            dark[name] = value;
        }
        return (light, dark);
    }

    private static Dictionary<string, string> Tokens(string css, string selector)
    {
        var tokens = new Dictionary<string, string>();
        foreach (Match block in Regex.Matches(css, selector + @"\s*\{([^}]*)\}"))
        {
            foreach (Match token in Token().Matches(block.Groups[1].Value))
            {
                tokens[token.Groups[1].Value] = token.Groups[2].Value.Trim();
            }
        }
        return tokens;
    }

    private static string Resolve(string value, IReadOnlyDictionary<string, string> tokens)
    {
        while (Var().Match(value.Trim()) is { Success: true } reference)
        {
            value = tokens[reference.Groups[1].Value];
        }
        return value.Trim();
    }

    private static double Contrast(string a, string b)
    {
        var (la, lb) = (Luminance(a), Luminance(b));
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static double Luminance(string hex)
    {
        double Channel(int at)
        {
            var c = int.Parse(hex.AsSpan(at, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255d;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(1) + 0.7152 * Channel(3) + 0.0722 * Channel(5);
    }

    [GeneratedRegex(@"/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex Comment();

    [GeneratedRegex(@"([^{}@]+)\{([^{}]*)\}")]
    private static partial Regex Rule();

    [GeneratedRegex(@"(--[\w-]+)\s*:\s*([^;]+);")]
    private static partial Regex Token();

    [GeneratedRegex(@"(?:^|;)\s*color\s*:\s*([^;]+)")]
    private static partial Regex TextColor();

    [GeneratedRegex(@"(?:^|;)\s*fill\s*:\s*([^;]+)")]
    private static partial Regex Ink();

    [GeneratedRegex(@"background(?:-color)?\s*:\s*(var\(--pen-[a-z]+-tint\))\s*(?:;|$)")]
    private static partial Regex TintFill();

    [GeneratedRegex(@"background(?:-color)?\s*:\s*(var\(--[\w-]+\)|#[0-9A-Fa-f]{6})\s*(?:;|$)")]
    private static partial Regex OwnFill();

    [GeneratedRegex(@"^(?:var\(--[\w-]+\)|#[0-9A-Fa-f]{6})$")]
    private static partial Regex Paint();

    [GeneratedRegex(@"[""; ]color:\s*(@\((?:[^()]|\([^()]*\))*\)|[^;""]+)")]
    private static partial Regex InlineColor();

    [GeneratedRegex(@"var\((--[\w-]+)\)")]
    private static partial Regex TokenUse();

    [GeneratedRegex(@"#[0-9A-Fa-f]{3,8}\b|var\(--[\w-]*@|rgb|hsl")]
    private static partial Regex Unresolvable();

    [GeneratedRegex(@"^var\((--[\w-]+)\)$")]
    private static partial Regex Var();
}
