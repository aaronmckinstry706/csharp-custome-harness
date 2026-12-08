using System.Text;
using System.Text.Json;

namespace OllamaHarness.Tools;

/// <summary>Declarations of a C# file as "start-end kind signature", indented by type nesting. Bodies omitted.</summary>
public sealed class OutlineTool(Workspace ws) : ITool
{
    public string Name => "outline";

    public string Description =>
        "Show the structure of a C# file: types and members with line ranges, without bodies. " +
        "Use before read_symbol or read_file.";

    public JsonElement ParametersSchema { get; } = ToolArgs.Schema("""
        {
          "type": "object",
          "properties": {
            "path": { "type": "string", "description": "C# file path relative to the working directory." }
          },
          "required": ["path"]
        }
        """);

    public async Task<string> InvokeAsync(JsonElement args, CancellationToken ct)
    {
        var path = ToolArgs.RequireString(args, "path");
        CSharpSymbols.EnsureCSharp(path);
        var file = await Workspace.ReadTextAsync(ws.ResolveExistingFile(path), ct);
        var symbols = CSharpSymbols.Parse(file.Text);
        if (symbols.Count == 0) return "(no declarations)";

        var sb = new StringBuilder();
        foreach (var s in symbols)
        {
            sb.Append(' ', s.Depth * 2)
              .Append(s.StartLine == s.EndLine ? $"{s.StartLine}" : $"{s.StartLine}-{s.EndLine}")
              .Append(' ');
            // Type signatures already begin with their keyword ("class Foo"); member kinds need a tag.
            if (s.Kind == "top-level") sb.Append("top-level statements");
            else if (s.Kind is "namespace" or "class" or "struct" or "interface" or "record" or "record struct" or "enum" or "delegate")
                sb.Append(s.Signature);
            else
                sb.Append(s.Kind).Append(' ').Append(s.Signature);
            sb.Append('\n');
        }
        return sb.ToString();
    }
}
