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
        var light = Tokens(css, @":root");
        var dark = new Dictionary<string, string>(light);
        foreach (var (name, value) in Tokens(css, @"\[data-theme=""dark""\]"))
        {
            dark[name] = value;
        }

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

    [GeneratedRegex(@"background(?:-color)?\s*:\s*(var\(--pen-[a-z]+-tint\))\s*(?:;|$)")]
    private static partial Regex TintFill();

    [GeneratedRegex(@"^var\((--[\w-]+)\)$")]
    private static partial Regex Var();
}
