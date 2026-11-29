using System.Text.RegularExpressions;

namespace XASweep.Core;

public static class ScriptAudit
{
    public static List<ScriptFinding> Analyze(string relativePath, string text, int maximumFindings = 1000, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        if (maximumFindings < 0) throw new ArgumentOutOfRangeException(nameof(maximumFindings));
        var findings = new List<ScriptFinding>();
        var lines = text.Replace("\r", "").Split('\n');
        var isPrep = relativePath.Contains("prepare", StringComparison.OrdinalIgnoreCase) || relativePath.Contains("release", StringComparison.OrdinalIgnoreCase) || relativePath.Contains("packag", StringComparison.OrdinalIgnoreCase);
        char multilineQuote = '\0';
        for (var i = 0; i < lines.Length; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            if (findings.Count >= maximumFindings) break;
            var line = lines[i].Trim();
            var (code, expression) = CodeOnly(line, ref multilineQuote);
            if (string.IsNullOrWhiteSpace(code)) continue;
            string? kind = null, advice = null;
            if (Regex.IsMatch(code, @"\b(copytree|make_archive|ZipFile)\s*\("))
            { kind = isPrep ? "Prepare/release copy or archive" : "Recursive copy or archive"; advice = "Inspect inputs and exclusions. Repeated snapshots or ZIPs can grow on every run; prefer content hashes and reuse unchanged artifacts."; }
            else if ((expression.Contains("previous-", StringComparison.OrdinalIgnoreCase) || expression.Contains("staging-", StringComparison.OrdinalIgnoreCase)) && (code.Contains('=') || Regex.IsMatch(code, @"\b(rename|replace|move)\s*\(")))
            { kind = "Release retention"; advice = "Check promotion/rollback ownership and failed-run cleanup. Preserve receipts and at least one known-good release; age alone is insufficient."; }
            else if (code.Contains("backup", StringComparison.OrdinalIgnoreCase) && Regex.IsMatch(expression, @"(backup.*(strftime|datetime|%Y)|(?:strftime|datetime).*backup)", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking))
            { kind = "Timestamped backup"; advice = "May create another snapshot per build. Use a source-content manifest, skip unchanged snapshots, and store docs incrementally with retained revisions."; }
            else if (Regex.IsMatch(code, @"(?i)(update_docs_backup|unchanged|sha256|content.address)"))
            { kind = "Incremental/hash signal"; advice = "A positive signal only. Trace the call path to verify both build and prepare do not independently create the same backup."; }
            if (kind != null) findings.Add(new(relativePath, i + 1, kind, line.Length > 240 ? line[..240] : line, advice!));
        }
        return findings;
    }

    private static (string Code, string Expression) CodeOnly(string line, ref char multilineQuote)
    {
        var code = new System.Text.StringBuilder(line.Length);
        var expression = new System.Text.StringBuilder(line.Length);
        for (var index = 0; index < line.Length;)
        {
            if (multilineQuote != '\0')
            {
                var end = line.IndexOf(new string(multilineQuote, 3), index, StringComparison.Ordinal);
                if (end < 0) break;
                multilineQuote = '\0'; index = end + 3; continue;
            }
            var current = line[index];
            if (current == '#') break;
            if (current is '\'' or '"')
            {
                if (index + 2 < line.Length && line[index + 1] == current && line[index + 2] == current)
                { multilineQuote = current; index += 3; continue; }
                var start = index;
                index++;
                while (index < line.Length)
                {
                    if (line[index] == '\\') { index = Math.Min(line.Length, index + 2); continue; }
                    if (line[index++] == current) break;
                }
                code.Append(' ');
                expression.Append(line, start, index - start);
            }
            else { code.Append(current); expression.Append(current); index++; }
        }
        return (code.ToString(), expression.ToString());
    }
}
