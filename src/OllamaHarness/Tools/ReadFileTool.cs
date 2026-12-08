using System.Text;
using System.Text.Json;

namespace OllamaHarness.Tools;

/// <summary>
/// Reads a UTF-8 text file under a sandbox root. Paths outside the root (incl. via symlink) are refused.
/// Output is line-numbered so the model can request follow-up ranges.
/// </summary>
public sealed class ReadFileTool(string rootDirectory, int maxBytes = 64 * 1024) : ITool
{
    private readonly string _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory));

    public string Name => "read_file";

    public string Description =>
        "Read the contents of a text file. Paths are relative to the working directory. " +
        "Returns the file's lines prefixed with line numbers.";

    public JsonElement ParametersSchema { get; } = JsonDocument.Parse("""
        {
          "type": "object",
          "properties": {
            "path":       { "type": "string",  "description": "Path of the file to read, relative to the working directory." },
            "start_line": { "type": "integer", "description": "Optional 1-based first line to return. Default 1." },
            "max_lines":  { "type": "integer", "description": "Optional maximum number of lines to return. Default: all." }
          },
          "required": ["path"]
        }
        """).RootElement.Clone();

    public async Task<string> InvokeAsync(JsonElement args, CancellationToken ct)
    {
        var path = GetString(args, "path") ?? throw new ToolException("missing required argument 'path'");
        var startLine = GetInt(args, "start_line") ?? 1;
        var maxLines = GetInt(args, "max_lines");
        if (startLine < 1) throw new ToolException("start_line must be >= 1");
        if (maxLines is < 1) throw new ToolException("max_lines must be >= 1");

        var full = Resolve(path);
        if (Directory.Exists(full)) throw new ToolException($"'{path}' is a directory");
        if (!File.Exists(full)) throw new ToolException($"file not found: '{path}'");

        // Refuse symlinks whose final target escapes the root.
        var target = new FileInfo(full).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? full;
        EnsureUnderRoot(target, path);

        var bytes = await File.ReadAllBytesAsync(full, ct);
        if (Array.IndexOf(bytes, (byte)0) >= 0) throw new ToolException($"'{path}' looks like a binary file");

        var lines = Encoding.UTF8.GetString(bytes).ReplaceLineEndings("\n").Split('\n');
        if (lines.Length > 0 && lines[^1].Length == 0) lines = lines[..^1]; // trailing newline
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
                sb.Append($"[truncated at line {i}; {lines.Length} lines total. Call again with start_line={i + 1}]\n");
                return sb.ToString();
            }
            sb.Append(line);
        }
        if (end < lines.Length) sb.Append($"[showing lines {startLine}-{end} of {lines.Length}]\n");
        return sb.ToString();
    }

    private string Resolve(string path)
    {
        var full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(_root, path));
        EnsureUnderRoot(full, path);
        return full;
    }

    private void EnsureUnderRoot(string full, string original)
    {
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!(full.Equals(_root, cmp) || full.StartsWith(_root + Path.DirectorySeparatorChar, cmp)))
            throw new ToolException($"access denied: '{original}' is outside the working directory");
    }

    // Small models often send numbers as strings; accept both.
    private static string? GetString(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.String => v.GetString(),
                JsonValueKind.Null or JsonValueKind.Undefined => null,
                _ => v.GetRawText(),
            }
            : null;

    private static int? GetInt(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.Number when v.TryGetInt32(out var i) => i,
            JsonValueKind.String when int.TryParse(v.GetString(), out var i) => i,
            JsonValueKind.Null => null,
            _ => throw new ToolException($"argument '{name}' must be an integer"),
        };
    }
}
