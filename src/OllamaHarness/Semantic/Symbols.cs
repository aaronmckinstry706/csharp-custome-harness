using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using OllamaHarness.Tools;
using FileSandbox = OllamaHarness.Tools.Workspace;

namespace OllamaHarness.Semantic;

/// <summary>
/// Session table of short handles ("#12") -> stable Roslyn keys (DocumentationCommentId, e.g.
/// "M:Demo.Calc.Add(System.Int32,System.Int32)"). Short ids cost ~2 tokens instead of ~20, and keys
/// survive edits as long as the declaration's signature does.
/// </summary>
public sealed class SymbolIds
{
    private readonly Dictionary<string, int> _byKey = new(StringComparer.Ordinal);
    private readonly List<string> _keys = [];

    /// <summary>Id for the symbol, or null if it has no stable key (locals, lambdas...).</summary>
    public int? IdOf(ISymbol symbol)
    {
        var key = KeyOf(symbol);
        if (key is null) return null;
        if (_byKey.TryGetValue(key, out var id)) return id;
        _keys.Add(key);
        return _byKey[key] = _keys.Count;
    }

    public int Count => _keys.Count;

    public string? KeyFor(int id) => id >= 1 && id <= _keys.Count ? _keys[id - 1] : null;

    public static string? KeyOf(ISymbol symbol)
    {
        try { return DocumentationCommentId.CreateDeclarationId(SymbolText.Normalize(symbol)); }
        catch (Exception) { return null; }
    }
}

/// <summary>Normalization and compact display of symbols for model-facing output.</summary>
public static class SymbolText
{
    private static readonly SymbolDisplayFormat Format = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypes,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        memberOptions: SymbolDisplayMemberOptions.IncludeContainingType | SymbolDisplayMemberOptions.IncludeParameters |
                       SymbolDisplayMemberOptions.IncludeExplicitInterface,
        parameterOptions: SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeParamsRefOut,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes |
                              SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers);

    /// <summary>
    /// The symbol a node of the call tree should represent:
    /// reduced extension -> its static definition; accessor -> property/event; lambda/local function -> enclosing member;
    /// constructed generic -> definition.
    /// </summary>
    public static ISymbol Normalize(ISymbol s)
    {
        for (var guard = 0; guard < 20; guard++)
        {
            switch (s)
            {
                case IMethodSymbol { ReducedFrom: { } from }:
                    s = from;
                    continue;
                case IMethodSymbol { MethodKind: MethodKind.AnonymousFunction or MethodKind.LocalFunction } m when m.ContainingSymbol is not null:
                    s = m.ContainingSymbol;
                    continue;
                case IMethodSymbol { AssociatedSymbol: IPropertySymbol or IEventSymbol } acc:
                    s = acc.AssociatedSymbol!;
                    continue;
            }
            break;
        }
        return s.OriginalDefinition;
    }

    public static string Kind(ISymbol s) => s switch
    {
        INamedTypeSymbol { IsRecord: true, TypeKind: TypeKind.Struct } => "record struct",
        INamedTypeSymbol { IsRecord: true } => "record",
        INamedTypeSymbol t => t.TypeKind switch
        {
            TypeKind.Class => "class",
            TypeKind.Struct => "struct",
            TypeKind.Interface => "interface",
            TypeKind.Enum => "enum",
            TypeKind.Delegate => "delegate",
            _ => "type",
        },
        IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor } => "ctor",
        IMethodSymbol { MethodKind: MethodKind.UserDefinedOperator or MethodKind.Conversion } => "operator",
        IMethodSymbol { MethodKind: MethodKind.Destructor } => "dtor",
        IMethodSymbol => "method",
        IPropertySymbol { IsIndexer: true } => "indexer",
        IPropertySymbol => "prop",
        IFieldSymbol { IsConst: true } => "const",
        IFieldSymbol => "field",
        IEventSymbol => "event",
        INamespaceSymbol => "namespace",
        _ => s.Kind.ToString().ToLowerInvariant(),
    };

    /// <summary>"Enumerable.Select", "List&lt;T&gt;.Add": containing type + name, no parameters (for compact lists).</summary>
    public static string ShortName(ISymbol s) =>
        s.ContainingType is { } t && s is not INamedTypeSymbol ? $"{t.ToDisplayString(Format)}.{s.Name}" : Display(s);

    public static string Display(ISymbol s) =>
        s is IMethodSymbol { Name: WellKnownMemberNames.TopLevelStatementsEntryPointMethodName } m
            ? $"{m.ContainingType.Name}.<top-level statements>"
            : s.ToDisplayString(Format);

    /// <summary>Auto-property (incl. positional record properties): plain data access, not a call worth listing.</summary>
    public static bool IsAutoProperty(ISymbol s) =>
        s is IPropertySymbol { IsIndexer: false, IsAbstract: false, IsExtern: false } p &&
        p.ContainingType.TypeKind != TypeKind.Interface && p.DeclaringSyntaxReferences.Length > 0 &&
        p.DeclaringSyntaxReferences.All(r => r.GetSyntax() switch
        {
            Microsoft.CodeAnalysis.CSharp.Syntax.ParameterSyntax => true, // record Point(int X, int Y)
            Microsoft.CodeAnalysis.CSharp.Syntax.PropertyDeclarationSyntax pd =>
                pd.ExpressionBody is null && pd.AccessorList is { } al &&
                al.Accessors.All(a => a.Body is null && a.ExpressionBody is null),
            _ => false,
        });

    /// <summary>Declared in a file on disk; source-generated code (in-memory "obj/.../X.g.cs") counts as external.</summary>
    public static bool IsInSource(ISymbol s) => s.Locations.Any(IsOnDisk);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> OnDisk = new(StringComparer.Ordinal);

    /// <summary>A source location whose file exists (generated documents have a path but no file).</summary>
    public static bool IsOnDisk(Location l) =>
        l.IsInSource && l.SourceTree?.FilePath is { Length: > 0 } p && OnDisk.GetOrAdd(p, File.Exists);

    /// <summary>"src/Calc.cs:5" for the first source location, "(external)" otherwise.</summary>
    public static string Where(ISymbol s, FileSandbox ws)
    {
        var loc = s.Locations.FirstOrDefault(IsOnDisk);
        return loc is null ? "(external)" : Where(loc, ws);
    }

    public static string Where(Location loc, FileSandbox ws) =>
        $"{RelPath(loc, ws)}:{loc.GetLineSpan().StartLinePosition.Line + 1}";

    public static string RelPath(Location loc, FileSandbox ws)
    {
        var path = loc.SourceTree?.FilePath;
        return string.IsNullOrEmpty(path) ? "(generated)" : ws.Relative(Path.GetFullPath(path));
    }

    /// <summary>"#4 method Calc.Add(int, int)" (no location).</summary>
    public static string Label(ISymbol s, SymbolIds ids)
    {
        var id = ids.IdOf(s);
        return $"{(id is null ? "" : $"#{id} ")}{Kind(s)} {Display(s)}";
    }

    /// <summary>Symbols worth navigating to (not locals, parameters, namespaces...).</summary>
    public static bool IsNavigable(ISymbol s) =>
        s is INamedTypeSymbol or IMethodSymbol or IPropertySymbol or IFieldSymbol or IEventSymbol
        && !s.IsImplicitlyDeclared;
}

/// <summary>
/// Turns a model-supplied symbol spec into one symbol. Accepted forms:
///   "#12"                  id from an earlier tool result
///   "src/Calc.cs:5[:13]"   declaration/reference at a position (same rules as symbol_at)
///   "Add", "Calc.Add", "Demo.Calc.Add", "Add@5", "Add(int, int)"   source declarations by name
/// Ambiguity is an error that lists candidate ids, so the model can pick one.
/// </summary>
public static partial class SymbolResolver
{
    public static async Task<ISymbol> ResolveAsync(CodeIndex index, Solution solution, string spec, string? path, CancellationToken ct)
    {
        spec = spec.Trim().Trim('`', '"', '\'', '[', ']', '<', '>', ' ');
        if (spec.Length == 0) throw new ToolException("symbol is empty");
        // A whole result line pasted back ("#1 method Report.Render()  Report.cs:15"): the leading id is what counts.
        if (LeadingId().Match(spec) is { Success: true } lm) spec = lm.Groups[1].Value;
        // "Helper.Format#12": models glue an id onto a name; the name is the reliable part.
        if (NameWithId().Match(spec) is { Success: true } nm) spec = nm.Groups[1].Value;

        if (IdSpec().Match(spec) is { Success: true } im)
        {
            var id = int.Parse(im.Groups[1].Value);
            var key = index.Ids.KeyFor(id) ?? throw new ToolException(index.Ids.Count == 0
                ? $"#{id} is not a known id: ids only come from find_symbol, symbol_at or call_hierarchy results. Pass a name instead, e.g. \"Type.Member\" (search results show it as [in Type.Member])"
                : $"unknown id #{id} (known: #1-#{index.Ids.Count}); use an id from an earlier result or find_symbol");
            return await FromKeyAsync(solution, key, ct)
                   ?? throw new ToolException($"#{id} no longer exists (renamed or deleted?); use find_symbol");
        }

        if (PositionSpec().Match(spec) is { Success: true } pm)
        {
            var line = int.Parse(pm.Groups["line"].Value);
            int? col = pm.Groups["col"].Success ? int.Parse(pm.Groups["col"].Value) : null;
            var at = await SymbolsAtAsync(index, solution, pm.Groups["path"].Value, line, col, ct);
            var candidates = at.Declared.Concat(at.Referenced).Distinct(SymbolEqualityComparer.Default).ToList();
            return candidates.Count switch
            {
                0 => throw new ToolException($"no symbol at {spec}"),
                1 => candidates[0],
                _ when at.Declared.Count == 1 => at.Declared[0], // a declaration line: the declared symbol wins
                _ => throw Ambiguous(spec, candidates, index),
            };
        }

        return await ByNameAsync(index, solution, spec, path, ct);
    }

    private static async Task<ISymbol> ByNameAsync(CodeIndex index, Solution solution, string spec, string? path, CancellationToken ct)
    {
        int? atLine = null;
        if (spec.LastIndexOf('@') is var at and > 0 && int.TryParse(spec[(at + 1)..], out var l))
        {
            atLine = l;
            spec = spec[..at];
        }
        // Parameter list as results print it ("(Money, Money)"): used below to pick an overload.
        var paramList = spec.IndexOf('(') is var pi and > 0 ? NoSpaces(spec[pi..]) : null;
        spec = BareName(spec);
        var parts = SplitQualified(spec);
        if (parts.Length == 0) throw new ToolException($"cannot parse symbol '{spec}'");
        var leaf = parts[^1];
        var qualifiers = parts[..^1];
        var isOperator = leaf.StartsWith("operator", StringComparison.Ordinal) || leaf.Contains(" operator", StringComparison.Ordinal);

        // Exact case first; small models often get case wrong ("helper.format"), so fall back to ignoring it.
        // Names as results print them must round-trip: indexers ("Counter.this[int]"), operators ("Money.operator -"),
        // constructors ("Primary.Primary(int)") and explicit implementations ("Explicit.IDisposable.Dispose").
        if (leaf.Equals("this", StringComparison.OrdinalIgnoreCase)) leaf = "this";
        var special = leaf == "this" || isOperator || qualifiers.Length > 0 && leaf == qualifiers[^1];
        if (special && qualifiers.Length == 0)
            throw new ToolException($"qualify '{spec}' with its type, e.g. \"TypeName.{spec}\"");
        List<ISymbol> candidates = [];
        foreach (var cmp in new[] { StringComparison.Ordinal, StringComparison.OrdinalIgnoreCase })
        {
            IEnumerable<ISymbol> found;
            if (special)
            {
                // Indexer/operator/ctor names ("this[]", "op_Addition", ".ctor") aren't in the declaration index
                // under the names models use: find the containing type, then pick from its members.
                var typeName = qualifiers[^1];
                var types = (await SymbolFinder.FindSourceDeclarationsAsync(solution, n => n.Equals(typeName, cmp), SymbolFilter.Type, ct))
                    .Where(t => ContainerSuffixMatches(t, qualifiers[..^1], cmp));
                found = types.OfType<INamedTypeSymbol>().SelectMany(t => t.GetMembers()).Where(m =>
                    leaf == "this" ? m is IPropertySymbol { IsIndexer: true }
                    : isOperator ? m is IMethodSymbol { MethodKind: MethodKind.UserDefinedOperator or MethodKind.Conversion } && DisplayEndsWith(m, spec, cmp)
                    : m is IMethodSymbol { MethodKind: MethodKind.Constructor });
                // A type nested in a same-named type ("Outer.Outer") is rare; "T.T" falls through to it below.
                if (!isOperator && leaf != "this" && !found.Any()) special = false;
            }
            else found = [];

            if (!special)
            {
                Func<string, bool> nameMatches = n => n.Equals(leaf, cmp) || n.EndsWith("." + leaf, cmp);
                found = (await SymbolFinder.FindSourceDeclarationsAsync(solution, nameMatches, SymbolFilter.TypeAndMember, ct))
                    .Where(s => qualifiers.Length == 0 || ContainerSuffixMatches(s, qualifiers, cmp) || DisplayEndsWith(s, spec, cmp));
            }
            // Implicit default ctors are kept: callees list them ("IntRepo.IntRepo()"), so the name must resolve.
            candidates = Dedupe(found.Where(SymbolText.IsInSource).Where(s => SymbolText.IsNavigable(s) || s is IMethodSymbol { MethodKind: MethodKind.Constructor }).Select(SymbolText.Normalize));
            if (candidates.Count > 0) break;
        }
        if (paramList is not null && candidates.Count > 1 &&
            candidates.Where(c => SymbolText.Display(c) is var d && d.IndexOf('(') is var p and >= 0 &&
                                  NoSpaces(d[p..]).Equals(paramList, StringComparison.OrdinalIgnoreCase)).ToList() is [_, ..] exact)
            candidates = exact;

        // path only disambiguates; ignore junk the model puts there ("ShapeBase", "src/X.cs:line").
        if (path is not null && path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && TryResolveFile(index, path) is { } full)
        {
            var inFile = candidates.Where(s => s.Locations.Any(loc => SymbolText.IsOnDisk(loc) && SamePath(loc, full))).ToList();
            if (inFile.Count > 0) candidates = inFile;
        }
        if (atLine is { } line && candidates.Count > 1)
            candidates = [candidates.MinBy(s => s.Locations.Where(SymbolText.IsOnDisk).Min(x => Math.Abs(x.GetLineSpan().StartLinePosition.Line + 1 - line)))!];

        return candidates.Count switch
        {
            0 => throw new ToolException($"no source declaration named '{spec}'; try find_symbol"),
            1 => candidates[0],
            _ => throw Ambiguous(spec, candidates, index),
        };
    }

    private static string? TryResolveFile(CodeIndex index, string path)
    {
        try { return index.Files.ResolveExistingFile(path); }
        catch (ToolException) { return null; }
    }

    private static ToolException Ambiguous(string spec, List<ISymbol> candidates, CodeIndex index) =>
        new($"'{spec}' is ambiguous; call again with one of these ids:\n" +
            string.Join('\n', candidates.Take(10).Select(c => $"  {SymbolText.Label(c, index.Ids)}  {SymbolText.Where(c, index.Files)}")) +
            (candidates.Count > 10 ? $"\n  [+{candidates.Count - 10} more]" : ""));

    /// <summary>"IRepo&lt;T&gt;.Get(int)" / "Counter.this[int]" -> "IRepo.Get" / "Counter.this": drop type args and parameter lists.</summary>
    internal static string BareName(string spec)
    {
        if (spec.IndexOf('(') is var paren and > 0) spec = spec[..paren];
        if (spec.IndexOf('[') is var bracket and > 0) spec = spec[..bracket];
        // Balanced (possibly nested) generic argument lists anywhere, not just at the end.
        string prev;
        do { prev = spec; spec = GenericArgs().Replace(spec, ""); } while (spec != prev);
        return spec.Trim();
    }

    /// <summary>Split on '.'; everything from "operator" on is one part ("operator +", "implicit operator int").</summary>
    internal static string[] SplitQualified(string spec)
    {
        var op = spec.IndexOf("operator", StringComparison.Ordinal);
        var head = op > 0 ? spec[..op] : op == 0 ? "" : spec;
        var parts = head.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        if (op >= 0)
        {
            // "implicit operator int" / "explicit operator X": keep the keyword with the operator.
            var opName = spec[op..].Trim();
            if (parts.Count > 0 && parts[^1].Split(' ')[^1] is "implicit" or "explicit" && parts[^1] is var last)
            {
                var words = last.Split(' ');
                opName = $"{words[^1]} {opName}";
                if (words.Length == 1) parts.RemoveAt(parts.Count - 1);
                else parts[^1] = string.Join(' ', words[..^1]);
            }
            parts.Add(opName);
        }
        return [.. parts];
    }

    /// <summary>Display name (type args and parameters removed, spaces ignored) equals or ends with ".spec".</summary>
    private static bool DisplayEndsWith(ISymbol s, string spec, StringComparison cmp)
    {
        var display = NoSpaces(BareName(SymbolText.Display(s)));
        var want = NoSpaces(spec);
        return display.Equals(want, cmp) || display.EndsWith("." + want, cmp);
    }

    private static string NoSpaces(string s) => s.Replace(" ", "");

    private static bool ContainerSuffixMatches(ISymbol s, string[] qualifiers, StringComparison cmp)
    {
        var chain = new List<string>();
        for (var c = s.ContainingSymbol; c is not null && !(c is INamespaceSymbol { IsGlobalNamespace: true }); c = c.ContainingSymbol)
            chain.Insert(0, c.Name);
        return chain.Count >= qualifiers.Length &&
               chain.Skip(chain.Count - qualifiers.Length).SequenceEqual(qualifiers,
                   cmp == StringComparison.Ordinal ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Distinct by stable key (multi-target projects yield one symbol per target framework).</summary>
    public static List<ISymbol> Dedupe(IEnumerable<ISymbol> symbols)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<ISymbol>();
        foreach (var s in symbols)
            if (seen.Add(SymbolIds.KeyOf(s) ?? $"{s.Kind}:{SymbolText.Display(s)}:{s.Locations.FirstOrDefault()}"))
                result.Add(s);
        return result;
    }

    public static async Task<ISymbol?> FromKeyAsync(Solution solution, string key, CancellationToken ct)
    {
        ISymbol? external = null;
        foreach (var project in solution.Projects)
        {
            var compilation = await project.GetCompilationAsync(ct);
            if (compilation is null) continue;
            foreach (var s in DocumentationCommentId.GetSymbolsForDeclarationId(key, compilation))
            {
                if (SymbolText.IsInSource(s)) return s;
                external ??= s;
            }
        }
        return external;
    }

    internal static bool SamePath(Location loc, string fullPath) =>
        loc.SourceTree?.FilePath is { Length: > 0 } p && string.Equals(Path.GetFullPath(p), fullPath, StringComparison.Ordinal);

    // ---- position lookup (shared with symbol_at) ----

    public sealed record PositionResult(string Path, int Line, string LineText, List<ISymbol> Declared, List<ISymbol> Referenced, ISymbol? Enclosing);

    /// <summary>Symbols declared/referenced at line[:col] (1-based) of a file.</summary>
    public static async Task<PositionResult> SymbolsAtAsync(CodeIndex index, Solution solution, string path, int line, int? col, CancellationToken ct)
    {
        var full = index.Files.ResolveExistingFile(path);
        var doc = index.DocumentsForPath(solution, full).FirstOrDefault()
                  ?? throw new ToolException($"'{path}' is not part of the loaded C# projects");
        var text = await doc.GetTextAsync(ct);
        if (line < 1 || line > text.Lines.Count) throw new ToolException($"line {line} out of range (1-{text.Lines.Count})");
        var textLine = text.Lines[line - 1];
        var root = (await doc.GetSyntaxRootAsync(ct))!;
        var model = (await doc.GetSemanticModelAsync(ct))!;

        IEnumerable<SyntaxToken> tokens;
        if (col is { } c)
        {
            if (c < 1 || c > textLine.Span.Length + 1) throw new ToolException($"col {c} out of range (1-{textLine.Span.Length + 1})");
            tokens = [root.FindToken(textLine.Start + c - 1)];
        }
        else
        {
            tokens = root.DescendantTokens(textLine.Span).Where(t => textLine.Span.IntersectsWith(t.Span));
        }

        var declared = new List<ISymbol>();
        var referenced = new List<ISymbol>();
        foreach (var token in tokens)
        {
            if (!token.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.IdentifierToken) &&
                !token.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.ThisKeyword) &&
                !token.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.BaseKeyword)) continue;
            var node = token.Parent;
            if (node is null) continue;

            var decl = model.GetDeclaredSymbol(node, ct);
            // A local function's declaration normalizes to its container ("declares Parser.Parse" on the
            // line of a local function inside Parse): wrong, so leave it out; [in ...] still names the container.
            if (decl is IMethodSymbol { MethodKind: MethodKind.LocalFunction }) continue;
            if (decl is not null && SymbolText.IsNavigable(decl))
            {
                declared.Add(SymbolText.Normalize(decl));
                continue;
            }
            // The identifier's own node usually binds; climb at most two levels for qualified/generic names.
            var n = node;
            for (var level = 0; level < 3 && n is not null; level++, n = n.Parent)
            {
                var info = model.GetSymbolInfo(n, ct);
                var sym = info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
                if (sym is null) continue;
                // A local function normalizes to its container ("uses Part.Run()" inside Part.Run): not useful.
                if (SymbolText.IsNavigable(sym) && sym is not IMethodSymbol { MethodKind: MethodKind.LocalFunction })
                    referenced.Add(SymbolText.Normalize(sym));
                break;
            }
        }

        var enclosing = model.GetEnclosingSymbol(textLine.Start + (textLine.Span.Length - text.ToString(textLine.Span).TrimStart().Length), ct);
        if (enclosing is not null) enclosing = SymbolText.Normalize(enclosing);
        if (enclosing is INamespaceSymbol || (enclosing is not null && !SymbolText.IsNavigable(enclosing))) enclosing = null;

        return new PositionResult(index.Files.Relative(full), line, text.ToString(textLine.Span),
            Dedupe(declared), Dedupe(referenced).Where(r => !declared.Contains(r, SymbolEqualityComparer.Default)).ToList(), enclosing);
    }

    [GeneratedRegex(@"<[^<>]*>")] private static partial Regex GenericArgs();
    [GeneratedRegex(@"^#(\d+)$")] private static partial Regex IdSpec();
    [GeneratedRegex(@"^([^#\s]+?)\s*#\d+$")] private static partial Regex NameWithId();
    [GeneratedRegex(@"^(#\d+)\s+\S")] private static partial Regex LeadingId();
    [GeneratedRegex(@"^(?<path>.+\.cs):(?<line>\d+)(?::(?<col>\d+))?$", RegexOptions.IgnoreCase)] private static partial Regex PositionSpec();
}
