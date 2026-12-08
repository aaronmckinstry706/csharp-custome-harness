using System.Text;
using System.Text.Json;

namespace OllamaHarness.Tools;

/// <summary>
/// Returns only the source of the named C# declaration(s): far cheaper than read_file for one method.
/// Name forms: "Bar", "Foo.Bar" (qualified by containing types), "Bar@42" (overload nearest line 42).
/// Output has no line-number prefixes, so it can be copied straight into replace's old_text.
/// </summary>
public sealed class ReadSymbolTool(Workspace ws, int maxChars = 16 * 1024, int maxMatches = 5) : ITool
{
    public string Name => "read_symbol";

    public string Description =>
        "Read the source of one C# type or member by name (e.g. \"Run\", \"Agent.Run\", or \"Run@42\" for the overload at line 42).";

    public JsonElement ParametersSchema { get; } = ToolArgs.Schema("""
        {
          "type": "object",
          "properties": {
            "path": { "type": "string", "description": "C# file path relative to the working directory." },
            "name": { "type": "string", "description": "Symbol name, optionally qualified (Type.Member) or with @line." }
          },
          "required": ["path", "name"]
        }
        """);

    public async Task<string> InvokeAsync(JsonElement args, CancellationToken ct)
    {
        var path = ToolArgs.RequireString(args, "path");
        var name = ToolArgs.RequireString(args, "name").Trim();
        CSharpSymbols.EnsureCSharp(path);
        var file = await Workspace.ReadTextAsync(ws.ResolveExistingFile(path), ct);
        var symbols = CSharpSymbols.Parse(file.Text);

        int? atLine = null;
        if (name.LastIndexOf('@') is var at and > 0 && int.TryParse(name[(at + 1)..], out var l))
        {
            atLine = l;
            name = name[..at];
        }
        // Tolerate "Foo()" / "Foo(int x)" from the model.
        if (name.IndexOf('(') is var paren and > 0) name = name[..paren];

        var parts = name.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var leaf = parts[^1];
        var qualifiers = parts[..^1];

        var matches = symbols
            .Where(s => s.Kind != "namespace" && s.Names.Contains(leaf, StringComparer.Ordinal))
            .Where(s => qualifiers.Length == 0 || EndsWith(s.Containers, qualifiers))
            .ToList();

        if (matches.Count == 0)
        {
            var known = symbols.Where(s => s.Kind is not ("namespace" or "top-level")).SelectMany(s => s.Names).Distinct().Take(40);
            return $"error: no declaration named '{name}' in {path}. Declared names: {string.Join(", ", known)}";
        }
        if (atLine is { } line)
            matches = [matches.MinBy(s => Math.Abs(s.StartLine - line))!];

        var sb = new StringBuilder();
        foreach (var s in matches.Take(maxMatches))
        {
            // Start at the beginning of the line so indentation is preserved.
            var lineStart = file.Text.LastIndexOf('\n', Math.Max(0, s.Span.Start - 1)) + 1;
            var body = file.Text[lineStart..s.Span.End];
            var qualified = string.Join('.', s.Containers.Append(s.Names[0]));
            var header = $"// {path}:{s.StartLine}-{s.EndLine} {s.Kind} {qualified}\n";

            if (sb.Length + header.Length + body.Length > maxChars)
            {
                sb.Append(header).Append($"[too large ({body.Length} chars); use read_file with start_line={s.StartLine} and max_lines]\n");
                continue;
            }
            sb.Append(header).Append(body).Append('\n');
        }
        if (matches.Count > maxMatches)
            sb.Append($"[{matches.Count - maxMatches} more matches; qualify the name or use name@line]\n");
        return sb.ToString();
    }

    private static bool EndsWith(IReadOnlyList<string> containers, string[] suffix) =>
        containers.Count >= suffix.Length &&
        containers.Skip(containers.Count - suffix.Length).SequenceEqual(suffix, StringComparer.Ordinal);
}
