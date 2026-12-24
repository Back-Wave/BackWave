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
        var rule = Assert.Single(Rule().Matches(css), m => m.Groups[1].Value.Trim() == selector).Groups[2].Value;
        var ink = Ink().Match(rule) is { Success: true } paint ? paint.Groups[1].Value : TextColor().Match(rule).Groups[1].Value;
        var (light, dark) = Themes(css);

        var ratios = new[] { ("light", light), ("dark", dark) }
            .Select(theme => (Theme: theme.Item1, Ratio: Contrast(Resolve(ink, theme.Item2), Resolve($"var({surface})", theme.Item2))))
            .Where(r => r.Ratio < AaText)
            .Select(r => $"{r.Theme} {r.Ratio.ToString("0.00", CultureInfo.InvariantCulture)}:1");
        Assert.Empty(ratios);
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

    [GeneratedRegex(@"^var\((--[\w-]+)\)$")]
    private static partial Regex Var();
}
