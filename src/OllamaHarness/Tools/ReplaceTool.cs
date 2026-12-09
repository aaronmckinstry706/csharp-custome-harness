using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OllamaHarness.Tools;

/// <summary>
/// Snippet edit: old_text must match exactly once. Failure modes are reported so a small model can retry:
///   0 exact matches -> retry ignoring indentation/whitespace runs (line-based, must be unique; re-indents new_text)
///                   -> else show the closest-looking lines
///   >1 matches      -> list the line numbers; ask for more context
/// Line-number prefixes copied from read_file output ("12\t...") are stripped from old_text/new_text.
/// On success, returns the edited region with context so the model can verify without re-reading.
/// </summary>
public sealed partial class ReplaceTool(Workspace ws, int contextLines = 3) : ITool
{
    public string Name => "replace";

    public bool Mutates => true;

    public string Description =>
        "Edit a file by replacing old_text with new_text. old_text must appear exactly once; include a few " +
        "surrounding lines to make it unique. Keep snippets small. Empty new_text deletes old_text.";

    public JsonElement ParametersSchema { get; } = ToolArgs.Schema("""
        {
          "type": "object",
          "properties": {
            "path":     { "type": "string", "description": "File path relative to the working directory." },
            "old_text": { "type": "string", "description": "Exact text to replace (no line numbers)." },
            "new_text": { "type": "string", "description": "Replacement text." }
          },
          "required": ["path", "old_text", "new_text"]
        }
        """);

    public async Task<string> InvokeAsync(JsonElement args, CancellationToken ct)
    {
        var path = ToolArgs.RequireString(args, "path");
        var oldText = Workspace.NormalizeNewlines(ToolArgs.GetString(args, "old_text") ?? "");
        var newText = Workspace.NormalizeNewlines(ToolArgs.GetString(args, "new_text") ?? "");
        if (oldText.Length == 0) throw new ToolException("old_text must not be empty");

        var full = ws.ResolveExistingFile(path);
        var file = await Workspace.ReadTextAsync(full, ct, strict: true);
        var text = file.Text;

        // Models often paste read_file output ("12\tcode"). Strip those prefixes, but only when the text as
        // given isn't in the file (TSV data looks the same) and only from new_text if old_text had them.
        if (!text.Contains(oldText, StringComparison.Ordinal) && StripLineNumbers(oldText) is var stripped && stripped != oldText)
        {
            oldText = stripped;
            newText = StripLineNumbers(newText);
        }
        if (oldText.Trim().Length == 0) throw new ToolException("old_text must contain more than whitespace/line numbers");
        if (oldText == newText) throw new ToolException("old_text and new_text are identical; nothing to change");

        var positions = AllIndexesOf(text, oldText);
        string updated;
        int editStart, newLen;
        var note = "";

        if (positions.Count == 1)
        {
            editStart = positions[0];
            updated = string.Concat(text.AsSpan(0, editStart), newText, text.AsSpan(editStart + oldText.Length));
            newLen = newText.Length;
        }
        else if (positions.Count > 1)
        {
            var lines = positions.Select(p => LineOf(text, p)).ToList();
            throw new ToolException($"old_text matches {positions.Count} times (lines {string.Join(", ", lines)}); include more surrounding lines to make it unique");
        }
        else
        {
            (updated, editStart, newLen) = FuzzyReplace(text, oldText, newText, path);
            note = " (matched ignoring whitespace; new_text re-indented)";
        }

        await Workspace.WriteTextAsync(full, file with { Text = updated }, ct);
        return $"ok: edited {path}{note}\n" + Excerpt(updated, editStart, newLen);
    }

    // ---- matching ----

    private static List<int> AllIndexesOf(string text, string value)
    {
        var result = new List<int>();
        for (var i = text.IndexOf(value, StringComparison.Ordinal); i >= 0;
             i = text.IndexOf(value, i + value.Length, StringComparison.Ordinal))
            result.Add(i);
        return result;
    }

    /// <summary>Line-window match on whitespace-normalized lines. Throws a ToolException with a hint if not unique.</summary>
    private static (string Updated, int EditStart, int NewLen) FuzzyReplace(string text, string oldText, string newText, string path)
    {
        var fileLines = text.Split('\n');
        var oldLines = TrimBlankEdges(oldText.Split('\n'));
        if (oldLines.Length == 0) throw new ToolException("old_text is only whitespace");
        var oldKeys = oldLines.Select(Key).ToArray();

        var windows = new List<int>();
        for (var i = 0; i + oldKeys.Length <= fileLines.Length; i++)
        {
            var ok = true;
            for (var j = 0; j < oldKeys.Length && ok; j++) ok = Key(fileLines[i + j]) == oldKeys[j];
            if (ok) windows.Add(i);
        }

        if (windows.Count > 1)
            throw new ToolException($"old_text (ignoring whitespace) matches {windows.Count} times (lines {string.Join(", ", windows.Select(w => w + 1))}); include more surrounding lines");
        if (windows.Count == 0)
            throw new ToolException($"old_text not found in {path}. {ClosestHint(fileLines, oldLines)}Copy the exact text from read_file/read_symbol (without line numbers).");

        var start = windows[0];
        var fileIndent = LeadingWhitespace(fileLines[start]);
        var oldIndent = LeadingWhitespace(oldLines[0]);
        var replacement = TrimBlankEdges(newText.Split('\n'))
            .Select(l => l.Trim().Length == 0 ? ""
                : l.StartsWith(oldIndent, StringComparison.Ordinal) ? fileIndent + l[oldIndent.Length..]
                : l)
            .ToArray();

        var result = fileLines[..start].Concat(replacement).Concat(fileLines[(start + oldLines.Length)..]).ToArray();
        var editStart = fileLines[..start].Sum(l => l.Length + 1);
        var newLen = replacement.Length == 0 ? 0 : replacement.Sum(l => l.Length + 1) - 1;
        return (string.Join('\n', result), editStart, newLen);
    }

    private static string ClosestHint(string[] fileLines, string[] oldLines)
    {
        var target = Tokens(oldLines.First(l => l.Trim().Length > 0));
        if (target.Count == 0) return "";

        var best = -1;
        var bestScore = 0.0;
        for (var i = 0; i < fileLines.Length; i++)
        {
            var t = Tokens(fileLines[i]);
            if (t.Count == 0) continue;
            var score = (double)t.Intersect(target).Count() / t.Union(target).Count(); // Jaccard
            if (score > bestScore) { bestScore = score; best = i; }
        }
        if (best < 0 || bestScore < 0.3) return "";

        var from = Math.Max(0, best - 1);
        var to = Math.Min(fileLines.Length, best + oldLines.Length + 1);
        var sb = new StringBuilder($"Closest text is at line {best + 1}:\n");
        for (var i = from; i < to; i++) sb.Append(i + 1).Append('\t').Append(fileLines[i]).Append('\n');
        return sb.ToString();
    }

    // ---- helpers ----

    private static string Key(string line) => Whitespace().Replace(line.Trim(), " ");

    private static HashSet<string> Tokens(string line) =>
        WordToken().Matches(line).Select(m => m.Value).ToHashSet(StringComparer.Ordinal);

    private static string LeadingWhitespace(string line) => line[..(line.Length - line.TrimStart().Length)];

    private static string[] TrimBlankEdges(string[] lines)
    {
        int a = 0, b = lines.Length;
        while (a < b && lines[a].Trim().Length == 0) a++;
        while (b > a && lines[b - 1].Trim().Length == 0) b--;
        return lines[a..b];
    }

    /// <summary>Strip "  12\t" prefixes, but only if every non-empty line has one (avoids mangling real code).</summary>
    internal static string StripLineNumbers(string s)
    {
        var lines = s.Split('\n');
        var nonEmpty = lines.Where(l => l.Length > 0).ToList();
        if (nonEmpty.Count == 0 || !nonEmpty.All(l => LineNumberPrefix().IsMatch(l))) return s;
        return string.Join('\n', lines.Select(l => LineNumberPrefix().Replace(l, "", 1)));
    }

    private static int LineOf(string text, int pos) => text.AsSpan(0, pos).Count('\n') + 1;

    /// <summary>The edited region plus context, line-numbered.</summary>
    private string Excerpt(string text, int editStart, int newLen)
    {
        var lines = text.Split('\n');
        var first = LineOf(text, editStart) - 1;
        var last = LineOf(text, editStart + Math.Max(0, newLen - 1)) - 1;
        var from = Math.Max(0, first - contextLines);
        var lineCount = lines.Length - (lines.Length > 1 && lines[^1].Length == 0 ? 1 : 0); // trailing newline isn't a line
        var to = Math.Min(lineCount - 1, last + contextLines);
        from = Math.Min(from, to);

        var sb = new StringBuilder();
        for (var i = from; i <= to; i++)
        {
            if (to - from > 40 && i == from + 20) // keep huge edits short
            {
                sb.Append($"[... {to - from - 30} lines ...]\n");
                i = to - 10;
            }
            sb.Append(i + 1).Append('\t').Append(lines[i]).Append('\n');
        }
        return sb.ToString();
    }

    [GeneratedRegex(@"\s+")] private static partial Regex Whitespace();
    [GeneratedRegex(@"\w+")] private static partial Regex WordToken();
    [GeneratedRegex(@"^\s*\d+\t")] private static partial Regex LineNumberPrefix();
}
