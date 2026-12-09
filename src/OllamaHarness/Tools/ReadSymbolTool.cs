using System.Text;
using System.Text.Json;

namespace OllamaHarness.Tools;

/// <summary>
/// Returns only the source of the named C# declaration(s): far cheaper than read_file for one method.
/// Name forms: "Bar", "Foo.Bar" (qualified by containing types), "Bar@42" (overload nearest line 42).
/// Output has no line-number prefixes, so it can be copied straight into replace's old_text.
/// </summary>
public sealed partial class ReadSymbolTool(Workspace ws, Semantic.CodeIndex? index = null, int maxChars = 16 * 1024, int maxMatches = 5) : ITool
{
    public string Name => "read_symbol";

    public string Description =>
        "Read the source of one C# type or member: name=\"#12\" (id from another tool; path optional), \"Run\", \"Agent.Run\", or \"Run@42\" for the overload at line 42.";

    public JsonElement ParametersSchema { get; } = ToolArgs.Schema("""
        {
          "type": "object",
          "properties": {
            "path": { "type": "string", "description": "C# file path. Optional when name is a #id." },
            "name": { "type": "string", "description": "#id, or symbol name optionally qualified (Type.Member) or with @line." }
          },
          "required": ["name"]
        }
        """);

    public async Task<string> InvokeAsync(JsonElement args, CancellationToken ct)
    {
        var name = ToolArgs.RequireString(args, "name", "symbol", "id", "query").Trim();
        string path;
        int? idLine = null;
        if (IdName().IsMatch(name))
        {
            if (index is null) throw new ToolException("#ids are not available (navigation disabled); pass path and name");
            (path, idLine) = await LocateIdAsync(index, name, ct);
        }
        else
        {
            path = ToolArgs.GetString(args, "path") ?? throw new ToolException("missing 'path' (required unless name is a #id)");
        }
        CSharpSymbols.EnsureCSharp(path);
        var file = await Workspace.ReadTextAsync(ws.ResolveExistingFile(path), ct);
        var symbols = CSharpSymbols.Parse(file.Text);

        if (idLine is { } targetLine)
        {
            // The id's declaration identifier is on targetLine: pick the innermost declaration containing it.
            var innermost = symbols
                .Where(s => s.Kind != "namespace" && s.StartLine <= targetLine && targetLine <= s.EndLine)
                .MinBy(s => s.EndLine - s.StartLine)
                ?? throw new ToolException($"{name} not found in {path}:{targetLine} (file changed?); use find_symbol");
            return Render([innermost], file.Text, path, 1);
        }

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

        return Render(matches, file.Text, path, matches.Count);
    }

    private static async Task<(string Path, int Line)> LocateIdAsync(Semantic.CodeIndex index, string id, CancellationToken ct)
    {
        var solution = await index.GetSolutionAsync(ct);
        var symbol = await Semantic.SymbolResolver.ResolveAsync(index, solution, id, null, ct);
        var loc = symbol.Locations.FirstOrDefault(l => l.IsInSource && !string.IsNullOrEmpty(l.SourceTree?.FilePath))
                  ?? throw new ToolException($"{id} ({Semantic.SymbolText.Display(symbol)}) has no source in this workspace");
        return (index.Files.Relative(Path.GetFullPath(loc.SourceTree!.FilePath)), loc.GetLineSpan().StartLinePosition.Line + 1);
    }

    private string Render(List<CSharpSymbol> matches, string text, string path, int total)
    {
        var sb = new StringBuilder();
        foreach (var s in matches.Take(maxMatches))
        {
            // Start at the beginning of the line so indentation is preserved.
            var lineStart = text.LastIndexOf('\n', Math.Max(0, s.Span.Start - 1)) + 1;
            var body = text[lineStart..s.Span.End];
            var qualified = string.Join('.', s.Containers.Append(s.Names[0]));
            var header = $"// {path}:{s.StartLine}-{s.EndLine} {s.Kind} {qualified}\n";

            if (sb.Length + header.Length + body.Length > maxChars)
            {
                sb.Append(header).Append($"[too large ({body.Length} chars); use read_file with start_line={s.StartLine} and max_lines]\n");
                continue;
            }
            sb.Append(header).Append(body).Append('\n');
        }
        if (total > maxMatches)
            sb.Append($"[{total - maxMatches} more matches; qualify the name or use name@line]\n");
        return sb.ToString();
    }

    private static bool EndsWith(IReadOnlyList<string> containers, string[] suffix) =>
        containers.Count >= suffix.Length &&
        containers.Skip(containers.Count - suffix.Length).SequenceEqual(suffix, StringComparer.Ordinal);

    [System.Text.RegularExpressions.GeneratedRegex(@"^#\d+$")]
    private static partial System.Text.RegularExpressions.Regex IdName();
}
