using System.Buffers;
using System.Globalization;
using BackWave.Storage;

namespace BackWave.Dashboard;

/// <summary>
/// Glossary-normative presentation helpers shared by the Razor views. CONTEXT.md is
/// normative for UI copy, so state spellings and blurbs live in one place — the dashboard
/// is where most users first meet these terms. Also maps each state to a design tone
/// (the badge/progress colour vocabulary: wave = in flight, green = done, red = failed).
/// </summary>
internal static class DashboardGlossary
{
    /// <summary>Reading order for state columns: lifecycle left-to-right, terminals last.</summary>
    public static readonly JobState[] StateOrder =
    [
        JobState.Scheduled, JobState.AwaitingParent, JobState.Leased,
        JobState.Succeeded, JobState.Cancelled, JobState.DeadLettered, JobState.Quarantined,
    ];

    /// <summary>Glossary spellings, exactly.</summary>
    public static string StateName(JobState state) => state switch
    {
        JobState.Scheduled => "Scheduled",
        JobState.AwaitingParent => "Awaiting Parent",
        JobState.Leased => "Leased",
        JobState.Succeeded => "Succeeded",
        JobState.Cancelled => "Cancelled",
        JobState.DeadLettered => "Dead-Lettered",
        JobState.Quarantined => "Quarantined",
        _ => state.ToString(),
    };

    /// <summary>Design tone for a state's badge ("wave", "green", "red", "amber", "navy").</summary>
    public static string Tone(JobState state) => state switch
    {
        JobState.Scheduled => "amber",
        JobState.AwaitingParent => "navy",
        JobState.Leased => "wave",
        JobState.Succeeded => "green",
        JobState.Cancelled => "navy",
        JobState.DeadLettered => "red",
        JobState.Quarantined => "red",
        _ => "navy",
    };

    /// <summary>UTC, sortable, second precision — the dashboard's one time format.</summary>
    public static string Instant(DateTimeOffset instant) => instant.ToUniversalTime().ToString("u");

    /// <summary>The mark a data-table cell shows when it has no value.</summary>
    public const string EmptyCell = "\u2014";

    /// <summary>
    /// The short form of <paramref name="instant"/> for a data-table cell, read against the render
    /// instant <paramref name="now"/>. Both are taken in UTC. An instant on the same UTC date as
    /// <paramref name="now"/> shows only its time ("12:53:00Z"); another date in the same UTC year
    /// drops the seconds and adds the month and day ("Dec 27 02:00Z"); another year adds the year
    /// ("Dec 27 2025 02:00Z"). Month names are invariant English. The full value stays available
    /// through <see cref="Instant"/>.
    /// </summary>
    /// <param name="instant">The instant to show.</param>
    /// <param name="now">The render instant that decides how much of the date the short form needs.</param>
    /// <returns>The short UTC text of <paramref name="instant"/>, always ending in "Z".</returns>
    public static string CompactInstant(DateTimeOffset instant, DateTimeOffset now)
    {
        var at = instant.UtcDateTime;
        var today = now.UtcDateTime;
        var format = at.Date == today.Date ? "HH:mm:ss'Z'"
            : at.Year == today.Year ? "MMM d HH:mm'Z'"
            : "MMM d yyyy HH:mm'Z'";
        return at.ToString(format, CultureInfo.InvariantCulture);
    }

    private const int WorkerIdHexLength = 32;
    private const int WorkerIdShownHex = 8;
    private static readonly SearchValues<char> LowerHex = SearchValues.Create("0123456789abcdef");

    /// <summary>
    /// Splits a worker id of the form <c>{host}:{group}:{32 lowercase hex digits}</c> into the part a
    /// table shows (everything up to and including the first 8 hex digits) and the part it hides (the
    /// other 24 hex digits). An id that does not end in a colon and 32 lowercase hex digits is shown
    /// whole, with an empty hidden part.
    /// </summary>
    /// <param name="id">The worker id, as a worker stamps it on a Lease or a Pump status.</param>
    /// <returns>The shown part and the hidden part; together they are exactly <paramref name="id"/>.</returns>
    public static (string Shown, string Hidden) SplitWorkerId(string id)
    {
        var hexStart = id.Length - WorkerIdHexLength;
        if (hexStart < 1 || id[hexStart - 1] != ':' || id.AsSpan(hexStart).ContainsAnyExcept(LowerHex))
        {
            return (id, "");
        }
        var cut = hexStart + WorkerIdShownHex;
        return (id[..cut], id[cut..]);
    }

    /// <summary>
    /// A short human-readable gloss of a canonical 6-field cron expression (seconds first) — e.g.
    /// "Every hour", "Every 5 minutes", "Daily at 02:00", "Weekly on Monday at 08:00" — or
    /// <see langword="null"/> when the expression is not one of the common shapes and only the raw
    /// cron should be shown. Presentation sugar only; the stored cron stays authoritative. Kept
    /// deliberately conservative: anything with a non-zero seconds field, a month restriction, or a
    /// list/range in a time field falls through to null rather than risk a misleading gloss.
    /// </summary>
    public static string? CronFriendly(string canonical)
    {
        var f = canonical.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (f.Length != 6) return null;
        var (sec, min, hour, dom, month, dow) = (f[0], f[1], f[2], f[3], f[4], f[5]);

        // Only gloss "at second 0" schedules; a seconds pattern or month restriction stays raw.
        if (sec != "0" || month != "*") return null;

        // Every minute / every N minutes: "0 * * * * *" or "0 */N * * * *"
        if (hour == "*" && dom == "*" && dow == "*")
        {
            if (min == "*") return "Every minute";
            if (TryStep(min, out var stepMin)) return $"Every {stepMin} minutes";
        }

        // Every hour / every N hours (on the hour): "0 0 * * * *" or "0 0 */N * * *"
        if (min == "0" && dom == "*" && dow == "*")
        {
            if (hour == "*") return "Every hour";
            if (TryStep(hour, out var stepHour)) return $"Every {stepHour} hours";
        }

        // Every hour at a fixed minute: "0 M * * * *"
        if (hour == "*" && dom == "*" && dow == "*" && TryFixed(min, 0, 59, out var atMin))
            return $"Every hour at :{atMin:D2}";

        // Fixed time of day → daily / weekly / monthly.
        if (TryFixed(min, 0, 59, out var m) && TryFixed(hour, 0, 23, out var h))
        {
            var at = $"{h:D2}:{m:D2}";
            if (dom == "*" && dow == "*") return $"Daily at {at}";
            if (dom == "*" && TryFixed(dow, 0, 7, out var d)) return $"Weekly on {DayName(d)} at {at}";
            if (dow == "*" && TryFixed(dom, 1, 31, out var day)) return $"Monthly on the {Ordinal(day)} at {at}";
        }

        return null;

        static bool TryStep(string field, out int step)
            => (step = field.StartsWith("*/", StringComparison.Ordinal)
                && int.TryParse(field[2..], out var s) && s > 1 ? s : 0) > 0;

        static bool TryFixed(string field, int min, int max, out int value)
            => int.TryParse(field, out value) && value >= min && value <= max;

        static string DayName(int dow) => (dow % 7) switch
        {
            0 => "Sunday", 1 => "Monday", 2 => "Tuesday", 3 => "Wednesday",
            4 => "Thursday", 5 => "Friday", _ => "Saturday",
        };

        static string Ordinal(int n) => (n % 100 is >= 11 and <= 13 ? 0 : n % 10) switch
        {
            1 => $"{n}st", 2 => $"{n}nd", 3 => $"{n}rd", _ => $"{n}th",
        };
    }

    /// <summary>
    /// A Job Tag's pill text: a Label renders as its bare value; a Keyed Tag renders as
    /// <c>key:value</c>. This is a <b>display</b> choice only — the Tag is stored structurally and the
    /// colon is never parsed, so a Label whose value itself contains a colon shows that colon as-is.
    /// </summary>
    public static string TagLabel(JobTag tag) => tag.IsLabel ? tag.Value : $"{tag.Key}:{tag.Value}";

    /// <summary>
    /// The State-filter value that selects Retrying jobs. Retrying is not a state: it is a Scheduled job
    /// that carries a retry cause, so it is waiting for another attempt because something went wrong.
    /// </summary>
    public const string RetryingFilterValue = "Retrying";

    /// <summary>A retry cause in plain words, for the Retrying list and the job detail.</summary>
    public static string RetryCauseName(RetryCause cause) => cause switch
    {
        RetryCause.HandlerFailed => "Handler failed",
        RetryCause.LeaseExpired => "Lease expired",
        _ => cause.ToString(),
    };

    /// <summary>Terminal states are settled; only non-terminal jobs can be Cancelled.</summary>
    public static bool IsTerminal(JobState state) => state is
        JobState.Succeeded or JobState.Cancelled or JobState.DeadLettered or JobState.Quarantined;

    /// <summary>A Workflow's derived status spelled exactly: always a projection of its
    /// members, never stored.</summary>
    public static string WorkflowStatusName(WorkflowStatus status) => status switch
    {
        WorkflowStatus.Running => "Running",
        WorkflowStatus.Failed => "Failed",
        WorkflowStatus.Cancelled => "Cancelled",
        WorkflowStatus.Succeeded => "Succeeded",
        _ => status.ToString(),
    };

    /// <summary>One-line blurb for a Workflow's derived status — the failure-dominates precedence, plainly.</summary>
    public static string WorkflowStatusBlurb(WorkflowStatus status) => status switch
    {
        WorkflowStatus.Running => "at least one member is still non-terminal",
        WorkflowStatus.Failed => "all members terminal, at least one Dead-Lettered or Quarantined (failure dominates)",
        WorkflowStatus.Cancelled => "all members terminal, no failures, at least one Cancelled (e.g. an operator cancel)",
        WorkflowStatus.Succeeded => "every member Succeeded",
        _ => "",
    };

    /// <summary>Design tone for a Workflow status badge — wave for in-flight, green done, red failure, navy cancelled.</summary>
    public static string WorkflowStatusTone(WorkflowStatus status) => status switch
    {
        WorkflowStatus.Running => "wave",
        WorkflowStatus.Failed => "red",
        WorkflowStatus.Cancelled => "navy",
        WorkflowStatus.Succeeded => "green",
        _ => "navy",
    };
}
