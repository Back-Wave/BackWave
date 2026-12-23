using System.Reflection;

namespace BackWave.Dashboard;

internal static class DesignSystem
{
    private static readonly string[] Sheets = ["design-system.css", "agent-runs.css"];

    public static string Css => Lazy.Value;

    private static readonly Lazy<string> Lazy = new(static () =>
    {
        var assembly = typeof(DesignSystem).Assembly;
        var names = assembly.GetManifestResourceNames();
        return string.Join("\n", Sheets.Select(sheet =>
        {
            var name = Array.Find(names, n => n.EndsWith(sheet, StringComparison.Ordinal))
                ?? throw new InvalidOperationException($"Embedded {sheet} resource was not found.");
            using var stream = assembly.GetManifestResourceStream(name)!;
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }));
    });
}
