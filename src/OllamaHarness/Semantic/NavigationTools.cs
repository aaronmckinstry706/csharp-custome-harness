using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using OllamaHarness.Tools;

namespace OllamaHarness.Semantic;

/// <summary>Base for tools that need the semantic index: prepends the one-time load note.</summary>
public abstract class SemanticTool(CodeIndex index) : ITool
{
    protected CodeIndex Index => index;
    public abstract string Name { get; }
    public abstract string Description { get; }
    public abstract JsonElement ParametersSchema { get; }

    public async Task<string> InvokeAsync(JsonElement arguments, CancellationToken ct)
    {
        var solution = await index.GetSolutionAsync(ct);
        var result = await RunAsync(solution, arguments, ct);
        return index.TakeNote() is { } note ? note + "\n" + result : result;
    }

    protected abstract Task<string> RunAsync(Solution solution, JsonElement args, CancellationToken ct);

    protected string Line(ISymbol s) => $"{SymbolText.Label(s, index.Ids)}  {SymbolText.Where(s, index.Files)}";
}

/// <summary>"Go to symbol": source declarations by (camel-hump / substring) pattern -> ids.</summary>
public sealed class FindSymbolTool(CodeIndex index, int defaultMax = 20) : SemanticTool(index)
{
    private static readonly string[] Kinds = ["type", "class", "interface", "struct", "enum", "record", "delegate", "method", "ctor", "prop", "property", "field", "event"];

    public override string Name => "find_symbol";

    public override string Description =>
        "Find C# types and members by name anywhere in the code (e.g. \"Calc\", \"Calc.Add\", \"RunTurn\"). Returns #ids usable by call_hierarchy and read_symbol.";

    public override JsonElement ParametersSchema { get; } = ToolArgs.Schema("""
        {
          "type": "object",
          "properties": {
            "query":       { "type": "string",  "description": "Name or part of a name; may be qualified (Type.Member)." },
            "kind":        { "type": "string",  "description": "Optional filter: type, class, interface, struct, enum, record, method, ctor, property, field, event." },
            "max_results": { "type": "integer", "description": "Default 20." }
          },
          "required": ["query"]
        }
        """);

    protected override async Task<string> RunAsync(Solution solution, JsonElement args, CancellationToken ct)
    {
        var query = ToolArgs.RequireString(args, "query", "name", "symbol", "pattern", "text").Trim();
        var kind = ToolArgs.GetString(args, "kind")?.Trim().ToLowerInvariant();
        if (kind is "" or "any" or "all") kind = null;
        if (kind is not null && !Kinds.Contains(kind)) throw new ToolException($"unknown kind '{kind}'; use one of {string.Join(", ", Kinds)}");
        var max = Math.Clamp(ToolArgs.GetInt(args, "max_results") ?? defaultMax, 1, 100);

        if (query.IndexOf('(') is var paren and > 0) query = query[..paren];
        var parts = query.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) throw new ToolException("query is empty");
        var leaf = parts[^1];
        var qualifiers = parts[..^1];

        var found = await SymbolFinder.FindSourceDeclarationsWithPatternAsync(solution, leaf, SymbolFilter.TypeAndMember, ct);
        var matches = SymbolResolver.Dedupe(found.Where(s => SymbolText.IsNavigable(s) && SymbolText.IsInSource(s)).Select(SymbolText.Normalize))
            .Where(s => qualifiers.Length == 0 || QualifiersMatch(s, qualifiers))
            .Where(s => kind is null || KindMatches(s, kind))
            .OrderBy(s => Rank(s.Name, leaf))
            .ThenBy(s => qualifiers.Length == 0 || s.ContainingSymbol?.Name.Equals(qualifiers[^1], StringComparison.OrdinalIgnoreCase) == true ? 0 : 1)
            .ThenBy(s => s is INamedTypeSymbol ? 0 : 1)
            .ThenBy(s => s.Name.Length)
            .ThenBy(s => SymbolText.Display(s), StringComparer.Ordinal)
            .ToList();

        if (matches.Count == 0) return $"(no symbols matching '{query}'{(kind is null ? "" : $" of kind {kind}")}; try a shorter name or search)";
        var sb = new StringBuilder();
        foreach (var s in matches.Take(max)) sb.Append(Line(s)).Append('\n');
        if (matches.Count > max) sb.Append($"[{matches.Count - max} more; refine the query or use kind]\n");
        return sb.ToString();
    }

    private static int Rank(string name, string q) =>
        name == q ? 0 :
        name.Equals(q, StringComparison.OrdinalIgnoreCase) ? 1 :
        name.StartsWith(q, StringComparison.OrdinalIgnoreCase) ? 2 : 3;

    private static bool QualifiersMatch(ISymbol s, string[] qualifiers)
    {
        var chain = new List<string>();
        for (var c = s.ContainingSymbol; c is not null && c is not INamespaceSymbol { IsGlobalNamespace: true }; c = c.ContainingSymbol)
            chain.Insert(0, c.Name);
        if (chain.Count < qualifiers.Length) return false;
        var tail = chain.Skip(chain.Count - qualifiers.Length).ToList();
        // Last qualifier may be partial ("Ca.Add" -> Calc.Add); earlier ones must match exactly (case-insensitive).
        for (var i = 0; i < qualifiers.Length; i++)
        {
            var ok = i == qualifiers.Length - 1
                ? tail[i].Contains(qualifiers[i], StringComparison.OrdinalIgnoreCase)
                : tail[i].Equals(qualifiers[i], StringComparison.OrdinalIgnoreCase);
            if (!ok) return false;
        }
        return true;
    }

    private static bool KindMatches(ISymbol s, string kind) => kind switch
    {
        "type" => s is INamedTypeSymbol,
        "property" or "prop" => s is IPropertySymbol,
        "field" => s is IFieldSymbol,
        "record" => s is INamedTypeSymbol { IsRecord: true },
        _ => SymbolText.Kind(s) == kind,
    };
}

/// <summary>Bridge from a search hit (path:line) to symbols and their ids.</summary>
public sealed class SymbolAtTool(CodeIndex index) : SemanticTool(index)
{
    public override string Name => "symbol_at";

    public override string Description =>
        "List the C# symbols declared or used at a file line (e.g. from a search result), with #ids and the enclosing member.";

    public override JsonElement ParametersSchema { get; } = ToolArgs.Schema("""
        {
          "type": "object",
          "properties": {
            "path": { "type": "string",  "description": "C# file path." },
            "line": { "type": "integer", "description": "1-based line number." },
            "col":  { "type": "integer", "description": "Optional 1-based column to pick one symbol." }
          },
          "required": ["path", "line"]
        }
        """);

    protected override async Task<string> RunAsync(Solution solution, JsonElement args, CancellationToken ct)
    {
        var path = ToolArgs.RequireString(args, "path");
        var line = ToolArgs.GetInt(args, "line") ?? throw new ToolException("missing required argument 'line'");
        var col = ToolArgs.GetInt(args, "col");
        CSharpSymbols.EnsureCSharp(path);

        var r = await SymbolResolver.SymbolsAtAsync(Index, solution, path, line, col, ct);
        var sb = new StringBuilder($"{r.Path}:{r.Line}: {r.LineText.Trim()}\n");
        foreach (var d in r.Declared) sb.Append("  declares ").Append(Line(d)).Append('\n');
        foreach (var s in r.Referenced) sb.Append("  uses ").Append(Line(s)).Append('\n');
        if (r.Declared.Count == 0 && r.Referenced.Count == 0) sb.Append("  (no named symbols on this line)\n");
        if (r.Enclosing is { } e && !r.Declared.Contains(e, SymbolEqualityComparer.Default))
            sb.Append("  [in ").Append(SymbolText.Label(e, Index.Ids)).Append("]\n");
        return sb.ToString();
    }
}

/// <summary>
/// Progressive call / type hierarchy, one level (or a few) per call, expanded by #id like Visual Studio's
/// Call Hierarchy window. Directions: callers, callees, implementations (implementers/overrides/derived),
/// base (overridden/implemented/base types), references.
/// </summary>
public sealed class CallHierarchyTool(CodeIndex index, int maxLines = 80, int nestedFanOut = 10) : SemanticTool(index)
{
    public override string Name => "call_hierarchy";

    public override string Description =>
        "Explore C# code relationships for a symbol: direction=callers (who calls it), callees (what it calls), " +
        "implementations (implementers/overrides/derived types), base (what it overrides/implements), references (all usages). " +
        "Expand further by calling again with a returned #id.";

    public override JsonElement ParametersSchema { get; } = ToolArgs.Schema("""
        {
          "type": "object",
          "properties": {
            "symbol":           { "type": "string",  "description": "#id from an earlier result, a name like \"Calc.Add\", or \"path.cs:line\"." },
            "direction":        { "type": "string",  "enum": ["callers", "callees", "implementations", "base", "references"], "description": "callers = who calls it; callees = what it calls; implementations = derived/overriding; base = what it overrides/implements; references = all usages." },
            "depth":            { "type": "integer", "description": "Levels to expand, 1-3. Default 1." },
            "include_external": { "type": "boolean", "description": "Include framework/library symbols. Default false." },
            "path":             { "type": "string",  "description": "Optional file to disambiguate a symbol name." },
            "offset":           { "type": "integer", "description": "Skip this many first-level results (paging). Default 0." },
            "max_results":      { "type": "integer", "description": "First-level results to show. Default 20." }
          },
          "required": ["symbol", "direction"]
        }
        """);

    protected override async Task<string> RunAsync(Solution solution, JsonElement args, CancellationToken ct)
    {
        var spec = ToolArgs.RequireString(args, "symbol", "name", "query", "id", "target");
        // Required: defaulting silently answered the wrong question when small models omitted it.
        var direction = Navigator.ParseDirection(ToolArgs.GetString(args, "direction")
            ?? throw new ToolException("missing required argument 'direction' (callers, callees, implementations, base or references)"));
        var depth = Math.Clamp(ToolArgs.GetInt(args, "depth") ?? 1, 1, 3);
        var includeExternal = ToolArgs.GetBool(args, "include_external") ?? false;
        var path = ToolArgs.GetString(args, "path");
        var offset = Math.Max(0, ToolArgs.GetInt(args, "offset") ?? 0);
        var max = Math.Clamp(ToolArgs.GetInt(args, "max_results") ?? 20, 1, 100);

        var root = await SymbolResolver.ResolveAsync(Index, solution, spec, path, ct);
        var sb = new StringBuilder($"{direction.ToString().ToLowerInvariant()} of {Line(root)}\n");

        if (direction == Direction.References)
        {
            await RenderReferencesAsync(sb, root, solution, offset, max, ct);
            return sb.ToString();
        }

        var state = new RenderState(direction, solution, includeExternal, depth);
        state.Expanded.Add(KeyOf(root));
        await RenderChildrenAsync(sb, state, root, level: 1, offset, max, ct);
        return sb.ToString();
    }

    private sealed class RenderState(Direction d, Solution solution, bool includeExternal, int depth)
    {
        public Direction Direction => d;
        public Solution Solution => solution;
        public bool IncludeExternal => includeExternal;
        public int Depth => depth;
        public HashSet<string> Expanded { get; } = new(StringComparer.Ordinal);
        public int Lines;
        public bool Truncated;
    }

    private async Task RenderChildrenAsync(StringBuilder sb, RenderState st, ISymbol parent, int level, int offset, int max, CancellationToken ct)
    {
        var children = await Navigator.ChildrenAsync(st.Direction, parent, st.Solution, st.IncludeExternal, ct);
        var indent = new string(' ', level * 2);

        if (children.Edges.Count == 0 && children.HiddenExternal.Count == 0 && children.Unresolved.Count == 0)
        {
            if (level == 1) Emit(sb, st, $"{indent}(none: {children.EmptyReason ?? "nothing found"})"); // nested leaves: silent
            return;
        }

        var start = level == 1 ? offset : 0;
        if (start >= children.Edges.Count && children.Edges.Count > 0)
        {
            Emit(sb, st, $"{indent}(nothing at offset={start}; there are {children.Edges.Count})");
            return;
        }
        var page = children.Edges.Skip(start).Take(level == 1 ? max : nestedFanOut).ToList();
        var shown = 0;
        foreach (var edge in page)
        {
            if (st.Lines >= maxLines) { st.Truncated = true; break; }
            shown++;
            var key = KeyOf(edge.Target);
            var line = new StringBuilder(indent).Append(SymbolText.Label(edge.Target, Index.Ids));
            AppendLocation(line, st.Direction, edge);
            if (edge.Note is not null) line.Append("  (").Append(edge.Note).Append(')');

            var canExpand = level < st.Depth && SymbolText.IsInSource(edge.Target);
            if (canExpand && st.Expanded.Contains(key)) line.Append("  (expanded above)");
            Emit(sb, st, line.ToString());

            if (canExpand && st.Expanded.Add(key))
                await RenderChildrenAsync(sb, st, edge.Target, level + 1, 0, nestedFanOut, ct);
        }

        var shownEnd = start + shown; // not page.Count: the line limit may have cut the page short
        var remaining = children.Edges.Count - shownEnd;
        if (remaining > 0)
            Emit(sb, st, level == 1
                ? $"{indent}[{remaining} more; call again with offset={shownEnd}]"
                : $"{indent}[{remaining} more; expand #{Index.Ids.IdOf(parent)} directly]");
        if (children.HiddenExternal.Count > 0)
        {
            var names = children.HiddenExternal.Select(SymbolText.ShortName).Distinct().ToList(); // overloads share a name
            Emit(sb, st, $"{indent}[{children.HiddenExternal.Count} external hidden: " +
                         string.Join(", ", names.Take(4)) + (names.Count > 4 ? ", …" : "") + "; include_external=true to show]");
        }
        if (children.Unresolved.Count > 0)
            Emit(sb, st, $"{indent}[{children.Unresolved.Count} unresolved (does not compile): " +
                         string.Join(", ", children.Unresolved.Take(3)) + (children.Unresolved.Count > 3 ? ", …" : "") + "]");
        if (level == 1 && st.Truncated)
            Emit(sb, st, "[output limit reached; expand individual #ids with depth=1]");
    }

    private void AppendLocation(StringBuilder line, Direction d, Edge edge)
    {
        if (d == Direction.Callers && edge.Sites.Count > 0)
        {
            line.Append("  calls at ").Append(FormatSites(edge.Sites));
            return;
        }
        line.Append("  ").Append(SymbolText.Where(edge.Target, Index.Files));
        if (d == Direction.Callees && edge.Sites.Count > 1) line.Append($"  ×{edge.Sites.Count}");
    }

    /// <summary>"src/A.cs:22,25; src/B.cs:3" (max 6 lines total).</summary>
    private string FormatSites(List<Location> sites)
    {
        var byFile = sites
            .Select(s => (File: SymbolText.RelPath(s, Index.Files), Line: s.GetLineSpan().StartLinePosition.Line + 1))
            .Distinct()
            .GroupBy(x => x.File)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .ToList();
        var parts = new List<string>();
        var shown = 0;
        var total = byFile.Sum(g => g.Count()); // distinct lines: several calls on one line count once
        foreach (var g in byFile)
        {
            if (shown >= 6) break;
            var lines = g.Select(x => x.Line).Order().Take(6 - shown).ToList();
            shown += lines.Count;
            parts.Add($"{g.Key}:{string.Join(',', lines)}");
        }
        return string.Join("; ", parts) + (total > shown ? $" (+{total - shown})" : "");
    }

    private async Task RenderReferencesAsync(StringBuilder sb, ISymbol root, Solution solution, int offset, int max, CancellationToken ct)
    {
        var refs = await Navigator.ReferencesAsync(root, solution, ct);
        if (refs.Count == 0)
        {
            sb.Append("  (none: no references in the loaded projects)\n");
            return;
        }
        if (offset >= refs.Count)
        {
            sb.Append($"  (nothing at offset={offset}; there are {refs.Count})\n");
            return;
        }
        foreach (var r in refs.Skip(offset).Take(max))
        {
            var text = r.LineText.Length > 120 ? r.LineText[..120] + "…" : r.LineText;
            sb.Append("  ").Append(SymbolText.Where(r.Location, Index.Files)).Append(": ").Append(text);
            if (r.Count > 1) sb.Append($"  (x{r.Count})");
            if (r.Enclosing is not null) sb.Append("  [in ").Append(SymbolText.Label(r.Enclosing, Index.Ids)).Append(']');
            sb.Append('\n');
        }
        var shownEnd = offset + Math.Min(max, Math.Max(0, refs.Count - offset));
        if (refs.Count > shownEnd) sb.Append($"  [{refs.Count - shownEnd} more; call again with offset={shownEnd}]\n");
    }

    private static void Emit(StringBuilder sb, RenderState st, string line)
    {
        sb.Append(line).Append('\n');
        st.Lines++;
    }

    private static string KeyOf(ISymbol s) => SymbolIds.KeyOf(s) ?? SymbolText.Display(s);
}
