using System.Text;
using System.Text.Json;

namespace OllamaHarness.Tools;

/// <summary>
/// Non-recursive: entries of one directory (dirs end with '/').
/// Recursive: files under the directory as root-relative paths, optionally glob-filtered. Skips bin/obj/.git etc.
/// </summary>
public sealed class ListFilesTool(Workspace ws) : ITool
{
    public string Name => "list_files";

    public string Description =>
        "List files in a directory. Set recursive=true to include subdirectories; use glob (e.g. \"*.cs\") to filter.";

    public JsonElement ParametersSchema { get; } = ToolArgs.Schema("""
        {
          "type": "object",
          "properties": {
            "path":        { "type": "string",  "description": "Directory relative to the working directory. Default \".\"." },
            "recursive":   { "type": "boolean", "description": "Include files in subdirectories. Default false." },
            "glob":        { "type": "string",  "description": "Optional filter, e.g. \"*.cs\" or \"src/**/*.json\"." },
            "max_results": { "type": "integer", "description": "Max entries. Default 100." }
          }
        }
        """);

    public Task<string> InvokeAsync(JsonElement args, CancellationToken ct)
    {
        var path = ToolArgs.GetString(args, "path") ?? ".";
        var recursive = ToolArgs.GetBool(args, "recursive") ?? false;
        var glob = ToolArgs.GetString(args, "glob");
        var max = Math.Clamp(ToolArgs.GetInt(args, "max_results") ?? 100, 1, 1000);

        var dir = ws.ResolveExistingDirectory(path);
        var globRx = string.IsNullOrWhiteSpace(glob) ? null : Workspace.GlobToRegex(glob);

        // A glob with a directory part ("src/**/*.cs") can only match below this level.
        if (glob is not null && glob.Replace('\\', '/').Contains('/')) recursive = true;

        IEnumerable<string> entries;
        if (recursive)
        {
            entries = ws.EnumerateFiles(dir, recursive: true).Select(ws.Relative);
        }
        else
        {
            var dirs = Directory.GetDirectories(dir)
                .Where(d => !Workspace.IsIgnoredDir(Path.GetFileName(d)) && ws.StaysInside(d))
                .Select(d => ws.Relative(d) + "/")
                .Order(StringComparer.Ordinal);
            entries = dirs.Concat(ws.EnumerateFiles(dir, recursive: false).Select(ws.Relative));
        }
        if (globRx is not null) entries = entries.Where(e => e.EndsWith('/') || globRx.IsMatch(e));

        var sb = new StringBuilder();
        var count = 0;
        foreach (var e in entries)
        {
            ct.ThrowIfCancellationRequested();
            if (count++ < max) sb.Append(e).Append('\n');
        }
        if (count == 0) return Task.FromResult("(no files)");
        if (count > max) sb.Append($"[{count - max} more; narrow path or glob]\n");
        return Task.FromResult(sb.ToString());
    }
}
