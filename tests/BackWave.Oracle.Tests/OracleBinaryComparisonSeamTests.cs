using System.Text;
using System.Text.RegularExpressions;

namespace BackWave.Oracle.Tests;

/// <summary>
/// Guards that every text comparison and text ordering in the Oracle adapter's SQL is binary whatever NLS
/// settings the session has. A session can carry NLS_COMP = LINGUISTIC or a linguistic NLS_SORT from an app's
/// ALTER SESSION, a logon trigger, or the driver logging on in a non-English .NET culture. Then a plain
/// <c>queue = :queue</c> follows NLS_SORT, so a claim of queue Orders under BINARY_CI takes the jobs of queue
/// orders, and a plain <c>ORDER BY queue</c> sorts in the order NLS_SORT names.
///
/// The NLS-independent form is NLSSORT(x, 'NLS_SORT=BINARY') on both sides. The optimizer turns an equality,
/// an IN list, a range or a join of that form back into a binary comparison of the columns, so the index
/// access stays as it is. An equality may also put COLLATE BINARY on its bind, as in
/// <c>queue = :queue COLLATE BINARY</c>: the explicit collation outranks the column's USING_NLS_COMP, so
/// NLS_COMP never applies. DISTINCT, a GROUP BY, a UNION and MIN or MAX of a text column follow NLS_SORT too,
/// so a statement that dedupes text must group on the binary key and read MIN of each group, whose values are
/// all the same bytes.
/// </summary>
public sealed class OracleBinaryComparisonSeamTests
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    private static readonly Regex TableDefinition = new(@"CREATE TABLE backwave\.\w+\s*\((.*?)\)\s*\}'\)", Options | RegexOptions.Singleline);
    private static readonly Regex ColumnDefinition = new(@"^\s*(\w+)\s+([A-Z0-9_]+)", Options | RegexOptions.Multiline);
    private static readonly Regex AddedColumn = new(@"ALTER TABLE backwave\.\w+ ADD \((\w+) ([A-Z0-9_]+)", Options);

    private static readonly Regex BinaryKey = new(
        @"NLSSORT\s*\((?:[^()]|\((?:[^()]|\([^()]*\))*\))*?,\s*'NLS_SORT=BINARY'\s*\)", Options);

    private static readonly Regex CollatedEquality = new(
        @"(?:\w+\.)?\w+\s*=\s*:\w+\s+COLLATE\s+BINARY\b", Options);

    private static readonly Regex SetList = new(
        @"(?<!SESSION\s+)\bSET\b(.*?)(?=\bWHERE\b|\bRETURNING\b|\bWHEN\b|;|$)", Options | RegexOptions.Singleline);

    private const string Comparison =
        @"(?:=(?!>)|<>|!=|\^=|<=|>=|<(?![<=>])|>(?![>=])|\bNOT\s+IN\b|\bIN\b|\bNOT\s+LIKE\b|\bLIKE\b|\bBETWEEN\b)";

    // A comparison whose NLSSORT form gives the wrong answer: in a CASE, Oracle folds
    // NLSSORT(a, 'NLS_SORT=BINARY') = NLSSORT(b, 'NLS_SORT=BINARY') back to a = b and then compares it under the
    // session's NLS_COMP. DECODE over the two NLSSORT values compares the RAW values themselves.
    private static readonly Regex CaseOverBinaryKey = new(@"\bWHEN\s+NLSSORT_BINARY\b", Options);

    private static readonly Regex SqlSplicedIntoBinaryKey = new(@"\bNLSSORT\s*\((?:[^()']|\([^()]*\))*\{SQL\}", Options);

    // A wrong result of Oracle 23ai: SELECT MIN(value), COUNT(DISTINCT job_id) ... GROUP BY
    // NLSSORT(value, 'NLS_SORT=BINARY') returned one group for prod and Prod, under every NLS setting.
    private static readonly Regex DistinctAggregateOverBinaryGroups = new(
        @"\b(?:COUNT|SUM|AVG)\s*\(\s*DISTINCT\b(?=.*\bGROUP\s+BY\b[^;]*NLSSORT_BINARY)", Options | RegexOptions.Singleline);

    [Fact]
    public void EveryTextComparisonAndOrderingInTheAdapterSqlIsBinary()
    {
        Assert.Contains("queue", Columns.Value);

        var offenders = new List<string>();
        foreach (var file in OracleRoundTripSeamTests.AdapterSources())
        {
            foreach (var (line, text) in Statements(File.ReadAllText(file)))
            {
                offenders.AddRange(FindingsIn(text).Distinct().Select(f => $"  {Path.GetFileName(file)}({line}): {Squeeze(f)}"));
            }
        }

        Assert.True(
            offenders.Count == 0,
            $"""
             {offenders.Count} text comparison(s) or ordering(s) in the Oracle adapter's SQL follow the session's NLS_COMP
             or NLS_SORT, so their result depends on the settings of the pooled session the statement runs on:

             {string.Join(Environment.NewLine, offenders)}

             Write each side as NLSSORT(x, 'NLS_SORT=BINARY'): NLSSORT(queue, 'NLS_SORT=BINARY') = NLSSORT(:queue, 'NLS_SORT=BINARY'),
             NLSSORT(queue, 'NLS_SORT=BINARY') IN (NLSSORT(:q0, 'NLS_SORT=BINARY'), ...) with BinaryParameterList,
             and ORDER BY NLSSORT(queue, 'NLS_SORT=BINARY'). Dedupe text with SELECT MIN(queue) ... GROUP BY
             NLSSORT(queue, 'NLS_SORT=BINARY') in place of DISTINCT or GROUP BY queue, and with UNION ALL in place of UNION.
             In a CASE, compare with DECODE(NLSSORT(a, 'NLS_SORT=BINARY'), NLSSORT(b, 'NLS_SORT=BINARY'), ...). A prefix LIKE
             goes through FoldedPrefixMatch.
             """);
    }

    [Fact]
    public void TheGuardFindsEachFormOfAPlainTextComparison()
    {
        var plain = new[]
        {
            "SELECT 1 FROM backwave.jobs WHERE queue = :queue",
            "SELECT 1 FROM backwave.jobs j WHERE :queue = j.queue",
            "SELECT 1 FROM backwave.jobs WHERE queue IN (:q0, :q1)",
            "SELECT 1 FROM backwave.job_tags WHERE key_lower LIKE :p",
            "SELECT 1 FROM backwave.job_tags WHERE LOWER(key) >= :lo",
            "SELECT queue FROM backwave.queue_limits ORDER BY queue",
            "SELECT queue, count(*) FROM backwave.jobs GROUP BY queue",
            "SELECT CASE WHEN NLSSORT(queue, 'NLS_SORT=BINARY') = NLSSORT(:q, 'NLS_SORT=BINARY') THEN 1 END FROM dual",
            "SELECT value, count(*) FROM backwave.job_tags GROUP BY NLSSORT(value, 'NLS_SORT=BINARY'), value",
            "SELECT DISTINCT value, value_lower FROM backwave.job_tags",
            "SELECT name FROM (SELECT DISTINCT key AS name FROM backwave.job_tags)",
            "SELECT count(DISTINCT j.queue) FROM backwave.jobs j",
            "SELECT budget_key FROM backwave.agent_budgets UNION SELECT l.budget_key FROM backwave.agent_budget_reservation_lines l",
            "SELECT MAX(queue) FROM backwave.jobs",
            "SELECT MIN(value) FROM backwave.job_tags GROUP BY NLSSORT(key, 'NLS_SORT=BINARY')",
            "SELECT MIN(value), count(DISTINCT job_id) FROM backwave.job_tags GROUP BY NLSSORT(value, 'NLS_SORT=BINARY')",
            "SELECT 1 FROM backwave.agent_run_attributes WHERE NLSSORT(value, 'NLS_SORT=BINARY') = NLSSORT(:value{SQL}, 'NLS_SORT=BINARY')",
            "s.agent",
            "SELECT 1 FROM backwave.jobs j WHERE (:queue IS NULL OR j.queue = :queue COLLATE BINARY_CI)",
        };
        var binary = new[]
        {
            "SELECT 1 FROM backwave.jobs WHERE NLSSORT(queue, 'NLS_SORT=BINARY') = NLSSORT(:queue, 'NLS_SORT=BINARY')",
            "UPDATE backwave.jobs SET queue = :queue, lease_owner = NULL WHERE job_id = :id",
            "SELECT queue FROM backwave.queue_limits ORDER BY NLSSORT(queue, 'NLS_SORT=BINARY')",
            "UPDATE backwave.jobs SET lease_owner = NULL",
            "SELECT MIN(queue), state, count(*) FROM backwave.jobs GROUP BY NLSSORT(queue, 'NLS_SORT=BINARY'), state",
            "SELECT MIN(j.queue) AS queue FROM backwave.jobs j GROUP BY NLSSORT(j.queue, 'NLS_SORT=BINARY')",
            "SELECT 1 FROM backwave.agent_inboxes WHERE run_id = inbox_id",
            "SELECT DISTINCT parent_id FROM backwave.job_parents",
            "SELECT budget_key FROM backwave.agent_budgets UNION ALL SELECT l.budget_key FROM backwave.agent_budget_reservation_lines l",
            "SELECT job_id FROM backwave.jobs UNION SELECT job_id FROM backwave.job_tags",
            "SELECT 1 FROM backwave.agent_run_attributes WHERE NLSSORT(key, 'NLS_SORT=BINARY') = NLSSORT(:key{X}, 'NLS_SORT=BINARY')",
            "SELECT 1 FROM backwave.jobs j WHERE (:queue IS NULL OR j.queue = :queue COLLATE BINARY)",
        };

        Assert.All(plain, sql => Assert.NotEmpty(FindingsIn(sql)));
        Assert.All(binary, sql => Assert.Empty(FindingsIn(sql)));
    }

    private static readonly Lazy<HashSet<string>> Columns = new(TextColumns);

    private static readonly Lazy<(Regex Left, Regex Right, Regex Bare, Regex Extreme, Regex DedupedList, Regex QualifiedColumn)> Patterns = new(() =>
    {
        var names = string.Join("|", Columns.Value.OrderByDescending(c => c.Length).Select(Regex.Escape));
        var column = $@"(?<![\w.:])(?:\w+\.)?(?:{names})(?![\w(])";
        return (
            new Regex($@"{column}\s*\)*\s*{Comparison}(?!\s*NULL\b)", Options),
            new Regex($@"(?<![:<>!=^]){Comparison}\s*(?:\w+\s*\(\s*)*{column}", Options),
            new Regex($@"^(?:\w+\s*\(\s*)?{column}\s*\)?(?:\s+(?:ASC|DESC))?(?:\s+NULLS\s+(?:FIRST|LAST))?(?:\s+AS\s+\w+)?$", Options),
            new Regex($@"\b(?:MIN|MAX)\s*\(\s*({column})\s*\)", Options),
            new Regex(@"(?:\bSELECT\s+DISTINCT\b|\bUNION\s+(?!ALL\b)SELECT\b|\bSELECT\b(?=(?:(?!\bSELECT\b).)*?\bUNION\b(?!\s+ALL\b)))(.*?)\bFROM\b", Options | RegexOptions.Singleline),
            new Regex($@"^\w+\.(?:{names})$", Options));
    });

    private static List<string> FindingsIn(string sqlText)
    {
        var (left, right, bare, extreme, dedupedList, qualifiedColumn) = Patterns.Value;
        var sql = Normalize(sqlText);
        var findings = new List<string>();
        findings.AddRange(left.Matches(sql).Select(m => m.Value));
        findings.AddRange(right.Matches(sql).Select(m => m.Value));
        findings.AddRange(OrderingLists(sql).SelectMany(list => list).Where(item => bare.IsMatch(item)));
        findings.AddRange(dedupedList.Matches(sql)
            .SelectMany(m => SplitTopLevel(m.Groups[1].Value))
            .Where(item => bare.IsMatch(item)));
        findings.AddRange(Regex.Matches(sql, @"\bcount\s*\(\s*DISTINCT\s+([^()]*?)\)", Options)
            .Where(m => bare.IsMatch(m.Groups[1].Value.Trim()))
            .Select(m => m.Value));

        // MIN or MAX of a text column is binary only over a group of one binary key, where every value is the
        // same bytes.
        findings.AddRange(extreme.Matches(sql)
            .Where(m => !Regex.IsMatch(
                sqlText,
                $@"\bGROUP\s+BY\b[^;]*?\bNLSSORT\s*\(\s*{Regex.Escape(m.Groups[1].Value)}\s*,\s*'NLS_SORT=BINARY'\s*\)",
                Options))
            .Select(m => m.Value));
        findings.AddRange(CaseOverBinaryKey.Matches(sql).Select(m => m.Value));
        findings.AddRange(DistinctAggregateOverBinaryGroups.Matches(sql).Select(m => m.Value));
        findings.AddRange(SqlSplicedIntoBinaryKey.Matches(sqlText).Select(m => m.Value));
        findings.AddRange(qualifiedColumn.Matches(sqlText.Trim()).Select(m => m.Value));
        return findings;
    }

    private static IEnumerable<string> SplitTopLevel(string list)
    {
        var depth = 0;
        var item = new StringBuilder();
        foreach (var c in list)
        {
            depth += c == '(' ? 1 : c == ')' ? -1 : 0;
            if (depth == 0 && c == ',')
            {
                yield return item.ToString().Trim();
                item.Clear();
                continue;
            }
            item.Append(c);
        }
        yield return item.ToString().Trim();
    }

    private static HashSet<string> TextColumns()
    {
        var schema = Path.Combine(Path.GetDirectoryName(OracleRoundTripSeamTests.AdapterSources().First())!, "Schema");
        var types = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var script in Directory.EnumerateFiles(schema, "*.sql"))
        {
            var text = File.ReadAllText(script);
            var pairs = TableDefinition.Matches(text)
                .SelectMany(table => ColumnDefinition.Matches(table.Groups[1].Value).Select(c => (c.Groups[1].Value, c.Groups[2].Value)))
                .Concat(AddedColumn.Matches(text).Select(c => (c.Groups[1].Value, c.Groups[2].Value)));
            foreach (var (name, type) in pairs)
            {
                (types.TryGetValue(name, out var set) ? set : types[name] = new(StringComparer.OrdinalIgnoreCase)).Add(type);
            }
        }
        string[] textTypes = ["VARCHAR2", "CHAR", "NVARCHAR2"];
        return types.Where(t => t.Value.All(textTypes.Contains)).Select(t => t.Key.ToLowerInvariant()).ToHashSet();
    }

    private static string Normalize(string text)
    {
        var sql = Regex.Replace(text, "--[^\n]*", string.Empty);
        sql = BinaryKey.Replace(sql, "NLSSORT_BINARY");
        sql = CollatedEquality.Replace(sql, "NLSSORT_BINARY = NLSSORT_BINARY");
        return SetList.Replace(sql, m => "SET " + new string(' ', m.Groups[1].Length));
    }

    private static IEnumerable<List<string>> OrderingLists(string sql)
    {
        foreach (Match clause in Regex.Matches(sql, @"\b(?:ORDER|GROUP|PARTITION)\s+BY\b", Options))
        {
            var items = new List<string>();
            var depth = 0;
            var item = new StringBuilder();
            for (var i = clause.Index + clause.Length; i < sql.Length; i++)
            {
                var c = sql[i];
                if (c == '(')
                {
                    depth++;
                }
                else if (c == ')' && --depth < 0)
                {
                    break;
                }
                else if (depth == 0 && (c == ',' || c == ';'))
                {
                    items.Add(item.ToString().Trim());
                    item.Clear();
                    if (c == ';')
                    {
                        break;
                    }
                    continue;
                }
                if (depth == 0 && Regex.IsMatch(sql[i..], @"^\s(?:FETCH|OFFSET|FOR|HAVING|UNION|ROWS|RANGE|FROM|WHERE|SELECT)\b", Options))
                {
                    break;
                }
                item.Append(c);
            }
            items.Add(item.ToString().Trim());
            yield return items;
        }
    }

    private static IEnumerable<(int Line, string Text)> Statements(string code)
    {
        (int Line, int End, StringBuilder Text)? open = null;
        foreach (var (line, start, end, text) in LiteralSpans(code))
        {
            if (open is { } current && Regex.IsMatch(
                    code[current.End..start], @"^\s*\+\s*(?:[\w.]+(?:\([^()]*\))?\s*\+\s*)?$", Options))
            {
                var spliced = code[current.End..start].Count(c => c == '+') == 2;
                current.Text.Append(spliced ? " {X} " : string.Empty).Append(text);
                open = (current.Line, end, current.Text);
                continue;
            }
            if (open is { } done)
            {
                yield return (done.Line, done.Text.ToString());
            }
            open = (line, end, new StringBuilder(text));
        }
        if (open is { } last)
        {
            yield return (last.Line, last.Text.ToString());
        }
    }

    private static string Squeeze(string text) => Regex.Replace(text, @"\s+", " ").Trim();

    private static IEnumerable<(int Line, int Start, int End, string Text)> LiteralSpans(string code)
    {
        var line = 1;
        var i = 0;
        while (i < code.Length)
        {
            if (code.AsSpan(i).StartsWith("//"))
            {
                var end = code.IndexOf('\n', i);
                i = end < 0 ? code.Length : end;
                continue;
            }
            if (code.AsSpan(i).StartsWith("/*"))
            {
                var end = code.IndexOf("*/", i, StringComparison.Ordinal) + 2;
                line += code.AsSpan(i, end - i).Count('\n');
                i = end;
                continue;
            }
            var c = code[i];
            if (c == '\n')
            {
                line++;
                i++;
                continue;
            }
            if (c == '\'')
            {
                i++;
                while (code[i] != '\'')
                {
                    i += code[i] == '\\' ? 2 : 1;
                }
                i++;
                continue;
            }
            var prefix = Regex.Match(code[i..Math.Min(code.Length, i + 20)], "^(\\$*)(@?)(\"+)");
            if (!prefix.Success)
            {
                i++;
                continue;
            }

            var literalStart = i;
            var dollars = prefix.Groups[1].Length;
            var verbatim = prefix.Groups[2].Length > 0;
            var quotes = prefix.Groups[3].Length;
            var start = line;
            var text = new StringBuilder();
            i += prefix.Length;
            if (quotes == 2 && !verbatim)
            {
                yield return (start, literalStart, i, string.Empty);
                continue;
            }
            var raw = quotes >= 3;
            var depth = 0;
            while (i < code.Length)
            {
                var ch = code[i];
                if (depth == 0)
                {
                    if (raw && code.AsSpan(i).StartsWith(new string('"', quotes)))
                    {
                        i += quotes;
                        break;
                    }
                    if (!raw && verbatim && code.AsSpan(i).StartsWith("\"\""))
                    {
                        text.Append('"');
                        i += 2;
                        continue;
                    }
                    if (!raw && !verbatim && ch == '\\')
                    {
                        text.Append(code, i, 2);
                        i += 2;
                        continue;
                    }
                    if (!raw && ch == '"')
                    {
                        i++;
                        break;
                    }
                    if (dollars > 0 && ch == '{')
                    {
                        var open = raw ? dollars : 1;
                        if (!raw && code.AsSpan(i).StartsWith("{{"))
                        {
                            text.Append('{');
                            i += 2;
                            continue;
                        }
                        depth = 1;
                        i += open;
                        text.Append("{X}");
                        continue;
                    }
                    if (ch == '\n')
                    {
                        line++;
                    }
                    text.Append(ch);
                    i++;
                    continue;
                }
                if (ch == '{')
                {
                    depth++;
                }
                else if (ch == '}')
                {
                    depth--;
                    if (depth == 0)
                    {
                        i += raw ? dollars : 1;
                        continue;
                    }
                }
                else if (ch == '"')
                {
                    if (text.ToString().EndsWith("{X}", StringComparison.Ordinal))
                    {
                        text.Length -= 3;
                        text.Append("{SQL}");
                    }
                    i++;
                    while (code[i] != '"')
                    {
                        i += code[i] == '\\' ? 2 : 1;
                    }
                }
                i++;
            }
            yield return (start, literalStart, i, text.ToString());
        }
    }
}
