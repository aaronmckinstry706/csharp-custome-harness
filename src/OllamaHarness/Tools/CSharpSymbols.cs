using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace OllamaHarness.Tools;

/// <summary>One declaration found by a syntax-only Roslyn parse (no compilation, no semantic model).</summary>
public sealed record CSharpSymbol(
    string Kind,            // namespace | class | struct | interface | record | enum | delegate | method | ctor | ...
    IReadOnlyList<string> Names, // fields can declare several: "int a, b;"
    string Signature,       // header with body/initializers removed, whitespace collapsed
    IReadOnlyList<string> Containers, // enclosing type names, outermost first
    int Depth,              // nesting depth among types (namespaces don't count)
    int StartLine,          // 1-based, after attributes/doc comments
    int EndLine,
    TextSpan Span);

public static partial class CSharpSymbols
{
    public static void EnsureCSharp(string path)
    {
        if (!path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            throw new ToolException("only C# (.cs) files are supported; use search or read_file for other files");
    }

    /// <summary>All declarations in document order. Consecutive top-level statements are reported as one entry.</summary>
    public static List<CSharpSymbol> Parse(string source)
    {
        var tree = CSharpSyntaxTree.ParseText(source);
        var text = tree.GetText();
        var result = new List<CSharpSymbol>();
        Walk(tree.GetCompilationUnitRoot().Members, [], 0, text, result);
        return result;
    }

    private static void Walk(SyntaxList<MemberDeclarationSyntax> members, List<string> containers, int depth,
        SourceText text, List<CSharpSymbol> result)
    {
        GlobalStatementSyntax? firstGlobal = null, lastGlobal = null;
        var globals = new List<GlobalStatementSyntax>();
        void FlushGlobals()
        {
            if (firstGlobal is null) return;
            var span = TextSpan.FromBounds(firstGlobal.SpanStart, lastGlobal!.Span.End);
            result.Add(Make("top-level", ["<top-level>"], "top-level statements", containers, depth, span, text));
            // Functions declared among top-level statements are a program's "methods": list them so outline
            // shows them and read_symbol can read them by name.
            foreach (var fn in globals.Select(x => x.Statement).OfType<LocalFunctionStatementSyntax>())
            {
                var fnSpan = TextSpan.FromBounds(fn.SpanStart, fn.Span.End);
                var end = new[] { fn.Body?.SpanStart ?? -1, fn.ExpressionBody?.SpanStart ?? -1 }.Where(p => p >= 0).DefaultIfEmpty(fn.Span.End).Min();
                var sig = Collapse(text.ToString(TextSpan.FromBounds(fn.SpanStart, end))).TrimEnd(';', ' ');
                result.Add(Make("function", [fn.Identifier.Text], sig, containers, depth + 1, fnSpan, text));
            }
            globals.Clear();
            firstGlobal = lastGlobal = null;
        }

        foreach (var m in members)
        {
            if (m is GlobalStatementSyntax g)
            {
                firstGlobal ??= g;
                lastGlobal = g;
                globals.Add(g);
                continue;
            }
            FlushGlobals();

            var (kind, names) = Describe(m);
            if (kind is null) continue;

            var span = TextSpan.FromBounds(HeaderStart(m), m.Span.End);
            result.Add(Make(kind, names, Signature(m, text), containers, depth, span, text));

            switch (m)
            {
                case BaseNamespaceDeclarationSyntax ns:
                    Walk(ns.Members, containers, depth, text, result);
                    break;
                case TypeDeclarationSyntax type:
                    Walk(type.Members, [.. containers, type.Identifier.Text], depth + 1, text, result);
                    break;
            }
        }
        FlushGlobals();
    }

    private static CSharpSymbol Make(string kind, IReadOnlyList<string> names, string sig, List<string> containers,
        int depth, TextSpan span, SourceText text) =>
        new(kind, names, sig, containers.ToArray(), depth,
            text.Lines.GetLineFromPosition(span.Start).LineNumber + 1,
            text.Lines.GetLineFromPosition(span.End).LineNumber + 1,
            span);

    private static (string? Kind, string[] Names) Describe(MemberDeclarationSyntax m) => m switch
    {
        BaseNamespaceDeclarationSyntax ns => ("namespace", [ns.Name.ToString()]),
        RecordDeclarationSyntax r => (r.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword) ? "record struct" : "record", [r.Identifier.Text]),
        ClassDeclarationSyntax c => ("class", [c.Identifier.Text]),
        StructDeclarationSyntax s => ("struct", [s.Identifier.Text]),
        InterfaceDeclarationSyntax i => ("interface", [i.Identifier.Text]),
        TypeDeclarationSyntax t => (t.Keyword.Text, [t.Identifier.Text]), // e.g. C# 14 "extension" blocks
        EnumDeclarationSyntax e => ("enum", [e.Identifier.Text]),
        DelegateDeclarationSyntax d => ("delegate", [d.Identifier.Text]),
        MethodDeclarationSyntax md => ("method", [md.Identifier.Text]),
        ConstructorDeclarationSyntax cd => ("ctor", [cd.Identifier.Text]),
        DestructorDeclarationSyntax dd => ("dtor", ["~" + dd.Identifier.Text]),
        PropertyDeclarationSyntax p => ("prop", [p.Identifier.Text]),
        IndexerDeclarationSyntax => ("indexer", ["this"]),
        EventDeclarationSyntax ev => ("event", [ev.Identifier.Text]),
        EventFieldDeclarationSyntax ef => ("event", ef.Declaration.Variables.Select(v => v.Identifier.Text).ToArray()),
        FieldDeclarationSyntax f => (f.Modifiers.Any(SyntaxKind.ConstKeyword) ? "const" : "field",
            f.Declaration.Variables.Select(v => v.Identifier.Text).ToArray()),
        OperatorDeclarationSyntax op => ("operator", ["operator" + op.OperatorToken.Text]),
        ConversionOperatorDeclarationSyntax co => ("operator", ["operator " + co.Type]),
        _ => (null, []),
    };

    /// <summary>First token after attribute lists (so the reported start line is the declaration itself).</summary>
    private static int HeaderStart(MemberDeclarationSyntax m) =>
        m.AttributeLists.Count > 0 ? m.AttributeLists.Last().GetLastToken().GetNextToken().SpanStart : m.SpanStart;

    private static string Signature(MemberDeclarationSyntax m, SourceText text)
    {
        static int Pos(SyntaxNode? n) => n?.SpanStart ?? -1;
        static int Tok(SyntaxToken t) => t.IsMissing || t.IsKind(SyntaxKind.None) ? -1 : t.SpanStart;

        if (m is BaseFieldDeclarationSyntax f) // drop initializers
            return Collapse($"{f.Modifiers} {(m is EventFieldDeclarationSyntax ? "event " : "")}{f.Declaration.Type} " +
                            string.Join(", ", f.Declaration.Variables.Select(v => v.Identifier.Text)));
        if (m is BaseNamespaceDeclarationSyntax ns) return "namespace " + ns.Name;

        var end = m switch
        {
            BaseTypeDeclarationSyntax t => Tok(t.OpenBraceToken),
            BaseMethodDeclarationSyntax bm => new[] { Pos(bm.Body), Pos(bm.ExpressionBody) }.Where(p => p >= 0).DefaultIfEmpty(-1).Min(),
            PropertyDeclarationSyntax p => new[] { Pos(p.AccessorList), Pos(p.ExpressionBody) }.Where(x => x >= 0).DefaultIfEmpty(-1).Min(),
            IndexerDeclarationSyntax ix => new[] { Pos(ix.AccessorList), Pos(ix.ExpressionBody) }.Where(x => x >= 0).DefaultIfEmpty(-1).Min(),
            BasePropertyDeclarationSyntax bp => Pos(bp.AccessorList),
            _ => -1,
        };
        var start = HeaderStart(m);
        if (end < start) end = m.Span.End;
        var sig = Collapse(text.ToString(TextSpan.FromBounds(start, end))).TrimEnd(';', ' ');
        return sig.Length <= 200 ? sig : sig[..200] + "…";
    }

    private static string Collapse(string s) => Whitespace().Replace(s, " ").Trim();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
