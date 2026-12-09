using System.Text;
using System.Text.Json;

namespace OllamaHarness.Tools;

/// <summary>Reads a line range of a text file. Output is line-numbered so the model can request follow-up ranges.</summary>
public sealed class ReadFileTool(Workspace ws, int maxBytes = 64 * 1024) : ITool
{
    public string Name => "read_file";

    public string Description => "Read a text file (or a line range). Lines are prefixed with line numbers.";

    public JsonElement ParametersSchema { get; } = ToolArgs.Schema("""
        {
          "type": "object",
          "properties": {
            "path":       { "type": "string",  "description": "File path relative to the working directory." },
            "start_line": { "type": "integer", "description": "1-based first line. Default 1." },
            "max_lines":  { "type": "integer", "description": "Max lines to return. Default all." }
          },
          "required": ["path"]
        }
        """);

    public async Task<string> InvokeAsync(JsonElement args, CancellationToken ct)
    {
        var path = ToolArgs.RequireString(args, "path");
        var startLine = ToolArgs.GetInt(args, "start_line") ?? 1;
        var maxLines = ToolArgs.GetInt(args, "max_lines");
        if (startLine < 1) throw new ToolException("start_line must be >= 1");
        if (maxLines is < 1) throw new ToolException("max_lines must be >= 1");

        var file = await Workspace.ReadTextAsync(ws.ResolveExistingFile(path), ct);
        var lines = file.Text.Split('\n');
        if (lines[^1].Length == 0) lines = lines[..^1]; // trailing newline
        if (lines.Length == 0) return "(empty file)";
        if (startLine > lines.Length) throw new ToolException($"start_line {startLine} > line count {lines.Length}");

        var end = maxLines is { } m ? Math.Min(lines.Length, startLine - 1 + m) : lines.Length;
        var width = end.ToString().Length;
        var sb = new StringBuilder();
        for (var i = startLine - 1; i < end; i++)
        {
            var line = $"{(i + 1).ToString().PadLeft(width)}\t{lines[i]}\n";
            if (sb.Length + line.Length > maxBytes)
            {
                if (sb.Length > 0)
                    return sb.Append($"[truncated at line {i}; {lines.Length} lines total. Call again with start_line={i + 1}]\n").ToString();
                // A single line bigger than the cap: show its start, otherwise the model could never get past it.
                var keep = Math.Max(0, maxBytes - 200);
                sb.Append(line.AsSpan(0, keep)).Append($"\n[line {i + 1} cut at {keep} of {lines[i].Length} chars]\n");
                if (i + 1 < lines.Length) sb.Append($"[{lines.Length} lines total. Call again with start_line={i + 2}]\n");
                return sb.ToString();
            }
            sb.Append(line);
        }
        if (end < lines.Length) sb.Append($"[showing lines {startLine}-{end} of {lines.Length}]\n");
        return sb.ToString();
    }
}
