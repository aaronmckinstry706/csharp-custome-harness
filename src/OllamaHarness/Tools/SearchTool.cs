using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OllamaHarness.Tools;

/// <summary>
/// Regex search over text files -> "path:line: text". Output capped so the model gets coordinates, not file dumps.
/// An invalid regex falls back to a literal search (small models often pass things like "Foo(").
/// </summary>
public sealed class SearchTool(Workspace ws, int maxFileBytes = 1 << 20, int maxLineChars = 160) : ITool
{
    public string Name => "search";

    public string Description =>
        "Search file contents with a regex. Returns matching lines as path:line: text.";

    public JsonElement ParametersSchema { get; } = ToolArgs.Schema("""
        {
          "type": "object",
          "properties": {
            "pattern":     { "type": "string",  "description": "Regex (.NET syntax) or plain text to find." },
            "path":        { "type": "string",  "description": "Directory or file to search. Default \".\"." },
            "glob":        { "type": "string",  "description": "Optional file filter, e.g. \"*.cs\"." },
            "ignore_case": { "type": "boolean", "description": "Case-insensitive. Default false." },
            "max_results": { "type": "integer", "description": "Max matching lines. Default 20." }
          },
          "required": ["pattern"]
        }
        """);

    public async Task<string> InvokeAsync(JsonElement args, CancellationToken ct)
    {
        var pattern = ToolArgs.RequireString(args, "pattern");
        var path = ToolArgs.GetString(args, "path") ?? ".";
        var glob = ToolArgs.GetString(args, "glob");
        var ignoreCase = ToolArgs.GetBool(args, "ignore_case") ?? false;
        var max = Math.Clamp(ToolArgs.GetInt(args, "max_results") ?? 20, 1, 200);

        var opts = RegexOptions.CultureInvariant | (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None);
        var timeout = TimeSpan.FromMilliseconds(200);
        Regex rx;
        var note = "";
        try { rx = new Regex(pattern, opts, timeout); }
        catch (ArgumentException)
        {
            rx = new Regex(Regex.Escape(pattern), opts, timeout);
            note = "[note: invalid regex; searched as literal text]\n";
        }

        var full = ws.Resolve(path);
        IEnumerable<string> files = File.Exists(full)
            ? [full]
            : ws.EnumerateFiles(ws.ResolveExistingDirectory(path), recursive: true);
        if (!string.IsNullOrWhiteSpace(glob))
        {
            var globRx = Workspace.GlobToRegex(glob);
            files = files.Where(f => globRx.IsMatch(ws.Relative(f)));
        }

        var sb = new StringBuilder(note);
        int hits = 0, filesWithHits = 0;
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            if (new FileInfo(file).Length > maxFileBytes || Workspace.LooksBinary(file)) continue;

            var rel = ws.Relative(file);
            var lineNo = 0;
            var fileHit = false;
            foreach (var line in await File.ReadAllLinesAsync(file, ct))
            {
                lineNo++;
                bool match;
                try { match = rx.IsMatch(line); }
                catch (RegexMatchTimeoutException) { throw new ToolException("regex too slow; simplify the pattern"); }
                if (!match) continue;

                if (!fileHit) { fileHit = true; filesWithHits++; }
                if (hits++ < max)
                {
                    var text = line.Trim();
                    if (text.Length > maxLineChars) text = text[..maxLineChars] + "…";
                    sb.Append($"{rel}:{lineNo}: {text}\n");
                }
            }
        }

        if (hits == 0) return note + "(no matches)";
        if (hits > max) sb.Append($"[{hits - max} more matches in {filesWithHits} files; narrow pattern, path or glob]\n");
        return sb.ToString();
    }
}
