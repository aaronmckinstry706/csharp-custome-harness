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
            "path": { "type": "string", "description": "C# file path. Optional for a #id or a name unique in the project." },
            "name": { "type": "string", "description": "#id, or symbol name optionally qualified (Type.Member) or with @line." }
          },
          "required": ["name"]
        }
        """);

    public async Task<string> InvokeAsync(JsonElement args, CancellationToken ct)
    {
        var name = ToolArgs.RequireString(args, "name", "symbol", "id", "query").Trim();
        int? idLine = null;
        // "#Square.Area": a name with a stray '#' (ids are "#<digits>").
        if (name.Length > 1 && name[0] == '#' && !char.IsDigit(name[1])) name = name[1..];
        var path = ToolArgs.GetString(args, "path");
        // Like call_hierarchy: with the index available, a path that doesn't exist is ignored rather than fatal.
        if (path is not null && index is not null && !File.Exists(ws.Resolve(path))) path = null;
        if (IdName().IsMatch(name) || path is null)
        {
            // Ids, and names without a path, go through the semantic index (same resolver as call_hierarchy).
            if (index is null)
                throw new ToolException(path is null ? "missing 'path' (required: navigation is disabled)" : "#ids are not available (navigation disabled); pass path and name");
            (path, idLine) = await LocateAsync(index, name, null, ct);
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
        // Names as other tools print them: "IRepo<T>.Get(int)", "Counter.this[int]", "Money.operator -(Money)".
        var parts = Semantic.SymbolResolver.SplitQualified(Semantic.SymbolResolver.BareName(name));
        if (parts.Length == 0) throw new ToolException($"cannot parse name '{name}'");
        var leaf = NoSpaces(parts[^1]);
        var qualifiers = parts[..^1];

        var matches = symbols
            .Where(s => s.Kind != "namespace" && s.Names.Any(n => NoSpaces(n) == leaf))
            .Where(s => qualifiers.Length == 0 || EndsWith(s.Containers, qualifiers))
            .ToList();

        if (matches.Count == 0 && index is not null)
        {
            // e.g. explicit implementations ("Explicit.IDisposable.Dispose"): let the semantic resolver try.
            try
            {
                var (semPath, semLine) = await LocateAsync(index, name, path, ct);
                if (ws.Resolve(semPath) == ws.Resolve(path))
                    matches = symbols.Where(s => s.Kind != "namespace" && s.StartLine <= semLine && semLine <= s.EndLine)
                        .OrderBy(s => s.EndLine - s.StartLine).Take(1).ToList();
            }
            catch (ToolException) { }
        }

        if (matches.Count == 0)
        {
            var known = symbols.Where(s => s.Kind is not ("namespace" or "top-level")).SelectMany(s => s.Names).Distinct().Take(40);
            return $"error: no declaration named '{name}' in {path}. Declared names: {string.Join(", ", known)}";
        }
        if (atLine is { } line)
            matches = [matches.MinBy(s => Math.Abs(s.StartLine - line))!];

        return Render(matches, file.Text, path, matches.Count);
    }

    private static string NoSpaces(string s) => s.Replace(" ", "");

    private static async Task<(string Path, int Line)> LocateAsync(Semantic.CodeIndex index, string spec, string? path, CancellationToken ct)
    {
        var solution = await index.GetSolutionAsync(ct);
        var symbol = await Semantic.SymbolResolver.ResolveAsync(index, solution, spec, path, ct);
        var loc = symbol.Locations.FirstOrDefault(Semantic.SymbolText.IsOnDisk)
                  ?? throw new ToolException($"{spec} ({Semantic.SymbolText.Display(symbol)}) has no source in this workspace");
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
