using System.Net;
using System.Text.RegularExpressions;

namespace BackWave.Dashboard;

internal static partial class LiveText
{
    public static IReadOnlyList<string>? MarkedTextsIfOnlyTheyChanged(string before, string after)
    {
        var (was, now) = (Marked().Matches(before), Marked().Matches(after));
        if (now.Count == 0 || was.Count != now.Count || Marked().Replace(before, "$1") != Marked().Replace(after, "$1"))
        {
            return null;
        }
        var texts = now.Select(m => WebUtility.HtmlDecode(m.Groups[2].Value)).ToList();
        return texts.Any(t => t.Contains('\n') || t.Contains('\r')) ? null : texts;
    }

    [GeneratedRegex(@"(<[a-z][\w-]*(?:\s+[^\s=<>""]+(?:=""[^""]*"")?)*?\s+data-bw-text(?:=""[^""]*"")?(?:\s+[^\s=<>""]+(?:=""[^""]*"")?)*\s*>)([^<]*)(?=</)", RegexOptions.CultureInvariant)]
    private static partial Regex Marked();
}
