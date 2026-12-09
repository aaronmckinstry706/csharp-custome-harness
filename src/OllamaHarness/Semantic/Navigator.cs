using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Operations;
using OllamaHarness.Tools;

namespace OllamaHarness.Semantic;

public enum Direction { Callers, Callees, Implementations, Base, References }

/// <summary>One child in the hierarchy. Sites: call sites (callers: in the child; callees: in the parent).</summary>
public sealed record Edge(ISymbol Target, List<Location> Sites, string? Note);

public sealed record Children(List<Edge> Edges, List<ISymbol> HiddenExternal, string? EmptyReason)
{
    /// <summary>Calls that did not bind (compile errors), as "Expr (line N)".</summary>
    public List<string> Unresolved { get; init; } = [];
}

/// <summary>Computes one level of the call / type hierarchy with Roslyn's semantic model and SymbolFinder.</summary>
public static class Navigator
{
    public static Direction ParseDirection(string? s) => (s ?? "callers").Trim().ToLowerInvariant().Replace('-', '_') switch
    {
        "callers" or "caller" or "incoming" or "called_by" or "calledby" or "who_calls" => Direction.Callers,
        "callees" or "callee" or "outgoing" or "calls" => Direction.Callees,
        "implementations" or "implementation" or "impls" or "implementers" or "overrides" or "overriders"
            or "derived" or "subclasses" or "subtypes" => Direction.Implementations,
        "base" or "bases" or "overridden" or "implements" or "supertypes" or "parents" or "parent" => Direction.Base,
        "references" or "reference" or "refs" or "usages" or "uses" => Direction.References,
        _ => throw new ToolException($"unknown direction '{s}'; use callers, callees, implementations, base or references"),
    };

    public static Task<Children> ChildrenAsync(Direction d, ISymbol symbol, Solution solution, bool includeExternal, CancellationToken ct) => d switch
    {
        Direction.Callers => CallersAsync(symbol, solution, ct),
        Direction.Callees => CalleesAsync(symbol, solution, includeExternal, ct),
        Direction.Implementations => ImplementationsAsync(symbol, solution, ct),
        Direction.Base => Task.FromResult(Bases(symbol, includeExternal)),
        _ => throw new ArgumentOutOfRangeException(nameof(d)),
    };

    // ---- callers ----

    private static async Task<Children> CallersAsync(ISymbol symbol, Solution solution, CancellationToken ct)
    {
        // A type isn't called; its constructors are ("who creates X").
        var targets = new List<ISymbol> { symbol };
        if (symbol is INamedTypeSymbol type)
        {
            if (type.TypeKind is not (TypeKind.Class or TypeKind.Struct) || type.IsStatic || type.IsAbstract)
                return new Children([], [], $"a {SymbolText.Kind(type)} is not constructed directly; use direction=references (or implementations)");
            targets = [.. type.InstanceConstructors];
        }

        var edges = new Merger();
        foreach (var target in targets)
        foreach (var info in await SymbolFinder.FindCallersAsync(target, solution, ct))
        {
            var caller = SymbolText.Normalize(info.CallingSymbol);
            var called = SymbolText.Normalize(info.CalledSymbol);
            // Indirect = the call goes through an interface member / base declaration of this symbol.
            var note = symbol is INamedTypeSymbol
                ? (targets.Count > 1 ? $"new {SymbolText.Display(called)}" : null)
                : info.IsDirect || SymbolEqualityComparer.Default.Equals(called, symbol) ? null : $"via {SymbolText.Display(called)}";
            edges.Add(caller, info.Locations.Where(SymbolText.IsOnDisk), note);
        }
        var sorted = edges.ToList().OrderBy(e => SiteKey(e.Sites.FirstOrDefault()), StringComparer.Ordinal).ToList();
        return new Children(sorted, [], edges.Count == 0 ? "no callers found in the loaded projects" : null);
    }

    // ---- callees ----

    private static async Task<Children> CalleesAsync(ISymbol symbol, Solution solution, bool includeExternal, CancellationToken ct)
    {
        if (symbol is INamedTypeSymbol or INamespaceSymbol)
            return new Children([], [], $"callees needs a method, constructor, property or event; for a {SymbolText.Kind(symbol)} use outline or direction=references");
        if (symbol.DeclaringSyntaxReferences.Length == 0)
            return new Children([], [], "no source available (external symbol)");

        var edges = new Merger();
        var hidden = new List<ISymbol>();
        var unresolved = new List<string>();
        var sawBody = false;
        foreach (var syntaxRef in symbol.DeclaringSyntaxReferences)
        {
            var node = await syntaxRef.GetSyntaxAsync(ct);
            var doc = solution.GetDocument(node.SyntaxTree);
            if (doc is null) continue;
            var model = (await doc.GetSemanticModelAsync(ct))!;

            foreach (var root in OperationRoots(node, model, ct))
            {
                sawBody = true;
                foreach (var op in root.DescendantsAndSelf())
                {
                    if (op is IInvalidOperation { Syntax: InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax } bad)
                    {
                        var expr = bad.Syntax is InvocationExpressionSyntax inv ? inv.Expression.ToString() : bad.Syntax.ToString();
                        if (expr.Length > 60) expr = expr[..60] + "…";
                        unresolved.Add($"{expr} (line {bad.Syntax.GetLocation().GetLineSpan().StartLinePosition.Line + 1})");
                        continue;
                    }
                    ISymbol? target = op switch
                    {
                        IInvocationOperation i => i.TargetMethod,
                        IObjectCreationOperation o => o.Constructor,
                        IPropertyReferenceOperation p => p.Property,
                        IEventReferenceOperation e => e.Event,
                        IMethodReferenceOperation m => m.Method, // method groups: Select(Parse), delegates
                        IBinaryOperation { OperatorMethod: { } bm } => bm,
                        IUnaryOperation { OperatorMethod: { } um } => um,
                        IConversionOperation { OperatorMethod: { } cm } => cm, // incl. implicit user-defined conversions
                        _ => null,
                    };
                    if (target is null) continue;
                    if (target is IMethodSymbol { MethodKind: MethodKind.LocalFunction or MethodKind.AnonymousFunction }) continue; // inlined into parent

                    var norm = SymbolText.Normalize(target);
                    if (SymbolText.IsAutoProperty(norm)) continue; // data access, not behavior (still in references)
                    if (!SymbolText.IsInSource(norm) && !includeExternal)
                    {
                        if (!hidden.Contains(norm, SymbolEqualityComparer.Default)) hidden.Add(norm);
                        continue;
                    }
                    edges.Add(norm, [op.Syntax.GetLocation()], null);
                }
            }
        }

        // Virtual dispatch: list where the call can actually land.
        var list = edges.ToList();
        for (var i = 0; i < list.Count; i++)
        {
            var t = list[i].Target;
            if (!IsDispatched(t)) continue;
            var impls = await DispatchTargetsAsync(t, solution, ct);
            if (impls.Count == 0) continue;
            list[i] = list[i] with { Note = "dispatches to " + string.Join(", ", impls.Take(5).Select(SymbolText.Display)) + (impls.Count > 5 ? $", +{impls.Count - 5}" : "") };
        }

        var reason = list.Count > 0 ? null
            : !sawBody ? $"{SymbolText.Display(symbol)} has no body (abstract/interface/partial declaration); try direction=implementations"
            : hidden.Count > 0 || unresolved.Count > 0 ? null : "makes no calls";
        return new Children(list, hidden, reason) { Unresolved = unresolved };
    }

    /// <summary>
    /// Top-level operations under a declaration (method/accessor bodies, arrow bodies, field/property initializers,
    /// constructor initializers), found by descending syntax until GetOperation yields a parentless operation.
    /// Nested type declarations are skipped.
    /// </summary>
    private static IEnumerable<IOperation> OperationRoots(SyntaxNode decl, SemanticModel model, CancellationToken ct)
    {
        var stack = new Stack<SyntaxNode>();
        stack.Push(decl);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            if (n != decl && n is BaseTypeDeclarationSyntax) continue;
            var op = model.GetOperation(n, ct);
            if (op is { Parent: null })
            {
                yield return op;
                continue;
            }
            foreach (var child in n.ChildNodes().Reverse()) stack.Push(child);
        }
    }

    /// <summary>Concrete members a virtual/interface call can land on: implementations + all their overrides, minus abstract ones.</summary>
    private static async Task<List<ISymbol>> DispatchTargetsAsync(ISymbol member, Solution solution, CancellationToken ct)
    {
        var all = new List<ISymbol>();
        if (member.ContainingType?.TypeKind == TypeKind.Interface)
            all.AddRange(await SymbolFinder.FindImplementationsAsync(member, solution, cancellationToken: ct));
        else
            all.Add(member);
        foreach (var m in all.ToList().Where(m => m.IsAbstract || m.IsVirtual || m.IsOverride))
            all.AddRange(await SymbolFinder.FindOverridesAsync(m, solution, cancellationToken: ct)); // transitive
        return SymbolResolver.Dedupe(all.Select(SymbolText.Normalize).Where(s => !s.IsAbstract && SymbolText.IsInSource(s)))
            .OrderBy(s => SiteKey(s.Locations.FirstOrDefault(SymbolText.IsOnDisk)), StringComparer.Ordinal)
            .ToList();
    }

    private static bool IsDispatched(ISymbol s) =>
        !s.IsStatic && s is IMethodSymbol or IPropertySymbol or IEventSymbol &&
        (s.IsAbstract || s.IsVirtual || s.IsOverride || s.ContainingType?.TypeKind == TypeKind.Interface);

    // ---- implementations (down) ----

    private static async Task<Children> ImplementationsAsync(ISymbol symbol, Solution solution, CancellationToken ct)
    {
        var down = await DownAsync(symbol, solution, ct);
        var reason = down.Count > 0 ? null : symbol switch
        {
            INamedTypeSymbol { IsSealed: true } or INamedTypeSymbol { TypeKind: TypeKind.Struct or TypeKind.Enum } => $"{SymbolText.Display(symbol)} cannot be derived from",
            INamedTypeSymbol => "no derived types or implementations in the loaded projects",
            _ when IsDispatched(symbol) => "no implementations or overrides in the loaded projects",
            _ => $"{SymbolText.Display(symbol)} is not virtual, abstract or an interface member; try direction=base or callers",
        };
        return new Children(down.Select(s => new Edge(s, [], null)).ToList(), [], reason);
    }

    /// <summary>Direct implementers / overriders / derived types (source only).</summary>
    private static async Task<List<ISymbol>> DownAsync(ISymbol symbol, Solution solution, CancellationToken ct)
    {
        IEnumerable<ISymbol> found = symbol switch
        {
            INamedTypeSymbol { TypeKind: TypeKind.Interface } t =>
                (await SymbolFinder.FindImplementationsAsync(t, solution, transitive: false, cancellationToken: ct))
                .Concat(await SymbolFinder.FindDerivedInterfacesAsync(t, solution, transitive: false, cancellationToken: ct)),
            INamedTypeSymbol { TypeKind: TypeKind.Class } t =>
                await SymbolFinder.FindDerivedClassesAsync(t, solution, transitive: false, cancellationToken: ct),
            INamedTypeSymbol => [],
            _ when symbol.ContainingType?.TypeKind == TypeKind.Interface =>
                await SymbolFinder.FindImplementationsAsync(symbol, solution, cancellationToken: ct),
            _ when symbol.IsAbstract || symbol.IsVirtual || symbol.IsOverride =>
                (await SymbolFinder.FindOverridesAsync(symbol, solution, cancellationToken: ct))
                .Where(o => SymbolEqualityComparer.Default.Equals(Overridden(o), symbol.OriginalDefinition)), // direct only
            _ => [],
        };
        return SymbolResolver.Dedupe(found.Select(SymbolText.Normalize).Where(SymbolText.IsInSource))
            .OrderBy(s => SiteKey(s.Locations.FirstOrDefault(SymbolText.IsOnDisk)), StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Deterministic ordering key "path:000123" (results feed the prompt cache; order must be stable).</summary>
    private static string SiteKey(Location? loc) =>
        loc is null ? "~" : $"{loc.SourceTree?.FilePath}:{loc.GetLineSpan().StartLinePosition.Line:D7}";

    private static ISymbol? Overridden(ISymbol s) => (s switch
    {
        IMethodSymbol m => m.OverriddenMethod,
        IPropertySymbol p => p.OverriddenProperty,
        IEventSymbol e => (ISymbol?)e.OverriddenEvent,
        _ => null,
    })?.OriginalDefinition;

    // ---- base (up) ----

    private static Children Bases(ISymbol symbol, bool includeExternal)
    {
        var up = new List<ISymbol>();
        if (symbol is INamedTypeSymbol t)
        {
            if (t.BaseType is { SpecialType: not (SpecialType.System_Object or SpecialType.System_ValueType or SpecialType.System_Enum) } bt)
                up.Add(bt.OriginalDefinition);
            up.AddRange(t.Interfaces.Select(i => i.OriginalDefinition));
        }
        else
        {
            if (Overridden(symbol) is { } o) up.Add(o);
            var type = symbol.ContainingType;
            if (type is not null)
            {
                up.AddRange(symbol switch
                {
                    IMethodSymbol m => m.ExplicitInterfaceImplementations,
                    IPropertySymbol p => p.ExplicitInterfaceImplementations,
                    IEventSymbol e => e.ExplicitInterfaceImplementations.Cast<ISymbol>(),
                    _ => [],
                });
                foreach (var iface in type.AllInterfaces)
                    foreach (var member in iface.GetMembers())
                        if (SymbolEqualityComparer.Default.Equals(type.FindImplementationForInterfaceMember(member)?.OriginalDefinition, symbol))
                            up.Add(member.OriginalDefinition);
            }
        }

        var all = SymbolResolver.Dedupe(up.Select(SymbolText.Normalize));
        var hidden = includeExternal ? [] : all.Where(s => !SymbolText.IsInSource(s)).ToList();
        var shown = all.Except(hidden, SymbolEqualityComparer.Default).ToList();
        var reason = all.Count > 0 ? null : symbol is INamedTypeSymbol
            ? "no base type (other than object) and no interfaces"
            : $"{SymbolText.Display(symbol)} does not override or implement anything";
        return new Children(shown.Select(s => new Edge(s, [], null)).ToList(), hidden, reason);
    }

    // ---- references (flat) ----

    /// <summary>One line with references; <see cref="Count"/> &gt; 1 when the line references the symbol several times.</summary>
    public sealed record Reference(Location Location, string LineText, ISymbol? Enclosing, int Count = 1);

    public static async Task<List<Reference>> ReferencesAsync(ISymbol symbol, Solution solution, CancellationToken ct)
    {
        var refs = await SymbolFinder.FindReferencesAsync(symbol, solution, ct);
        // FindReferences cascades to implementations/overrides (each as its own ReferencedSymbol); keep only
        // this symbol (accessors normalize to their property). Wider views: implementations, callers (via ...).
        var key = SymbolIds.KeyOf(symbol);
        var own = refs.Where(r => SymbolIds.KeyOf(SymbolText.Normalize(r.Definition)) == key);
        var seen = new HashSet<(string, int)>();
        var byLine = new Dictionary<(string, int), int>(); // (path, line) -> index in result
        var result = new List<Reference>();
        foreach (var loc in own.SelectMany(r => r.Locations).Where(l => !l.IsImplicit && SymbolText.IsOnDisk(l.Location)))
        {
            var span = loc.Location.GetLineSpan();
            if (!seen.Add((span.Path, loc.Location.SourceSpan.Start))) continue; // linked docs (multi-target)
            if (byLine.TryGetValue((span.Path, span.StartLinePosition.Line), out var existing))
            {
                result[existing] = result[existing] with { Count = result[existing].Count + 1 };
                continue;
            }
            byLine[(span.Path, span.StartLinePosition.Line)] = result.Count;
            var text = await loc.Document.GetTextAsync(ct);
            var line = text.Lines[span.StartLinePosition.Line].ToString().Trim();
            var model = await loc.Document.GetSemanticModelAsync(ct);
            var enclosing = model?.GetEnclosingSymbol(loc.Location.SourceSpan.Start, ct);
            if (enclosing is not null) enclosing = SymbolText.Normalize(enclosing);
            if (enclosing is not null && !SymbolText.IsNavigable(enclosing)) enclosing = null;
            result.Add(new Reference(loc.Location, line, enclosing));
        }
        return result
            .OrderBy(r => r.Location.SourceTree?.FilePath, StringComparer.Ordinal)
            .ThenBy(r => r.Location.SourceSpan.Start)
            .ToList();
    }

    /// <summary>Merges edges to the same target (multiple call sites, multi-target duplicates).</summary>
    private sealed class Merger
    {
        private readonly Dictionary<string, Edge> _byKey = new(StringComparer.Ordinal);
        private readonly List<string> _order = [];

        public int Count => _order.Count;

        public void Add(ISymbol target, IEnumerable<Location> sites, string? note)
        {
            var key = SymbolIds.KeyOf(target) ?? SymbolText.Display(target);
            if (!_byKey.TryGetValue(key, out var edge))
            {
                _byKey[key] = edge = new Edge(target, [], note);
                _order.Add(key);
            }
            foreach (var s in sites)
            {
                var ls = s.GetLineSpan();
                if (!edge.Sites.Any(e => e.GetLineSpan() is var x && x.Path == ls.Path && x.StartLinePosition == ls.StartLinePosition))
                    edge.Sites.Add(s);
            }
        }

        public List<Edge> ToList() => _order.Select(k => _byKey[k]).ToList();
    }
}
