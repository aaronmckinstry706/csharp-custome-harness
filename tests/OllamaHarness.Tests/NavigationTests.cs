using System.Text.RegularExpressions;
using OllamaHarness.Semantic;
using OllamaHarness.Tools;

namespace OllamaHarness.Tests;

/// <summary>Fixture source covering the call/type-hierarchy edge cases.</summary>
internal static class NavFixture
{
    public const string Shapes = """
        namespace Demo;

        public interface IShape
        {
            double Area();
            string Name { get; }
        }

        public abstract class ShapeBase : IShape
        {
            public abstract double Area();
            public virtual string Name => GetType().Name;
            public string Describe() => $"{Name}: {Area():F2}";
        }

        public sealed class Circle(double r) : ShapeBase
        {
            public override double Area() => Math.PI * r * r;
        }

        public class Square(double s) : ShapeBase
        {
            public override double Area() => s * s;
            public override string Name => "Square";
        }

        public class BigSquare(double s) : Square(s)
        {
            public override double Area() => base.Area() * 2;
        }

        public static class ShapeExtensions
        {
            public static double TotalArea(this IEnumerable<IShape> shapes) => shapes.Sum(s => s.Area());
        }

        public readonly record struct Money(decimal Amount)
        {
            public static Money operator +(Money a, Money b) => new(a.Amount + b.Amount);
            public static implicit operator Money(decimal d) => new(d);
        }
        """;

    public const string Report = """
        namespace Demo;

        public class Report
        {
            private readonly List<IShape> _shapes = [];
            public int Count { get; private set; }

            public void Add(IShape s)
            {
                _shapes.Add(s);
                Count++;
                Log("added");
            }

            public string Render()
            {
                string Line(IShape s) => s.Name + " " + Helper.Format(s.Area());
                var lines = _shapes.Select(Line).ToList();
                Func<double> total = () => _shapes.TotalArea();
                Money m = 1.5m;
                m = m + m;
                return string.Join("\n", lines) + total() + m.Amount;
            }

            private static void Log(string msg) => Console.WriteLine(msg);

            public static int Fact(int n) => n <= 1 ? 1 : n * Fact(n - 1);
        }

        public static class Helper
        {
            public static string Format(double d) => d.ToString("F1");
        }

        public static class App
        {
            public static string Run()
            {
                var r = new Report();
                r.Add(new Circle(1));
                r.Add(new Square(2));
                return r.Render();
            }
        }
        """;

    public const string Csproj = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
            <ImplicitUsings>enable</ImplicitUsings>
            <Nullable>enable</Nullable>
          </PropertyGroup>
        </Project>
        """;

    public static int LineOf(string source, string text) =>
        source.ReplaceLineEndings("\n").Split('\n').Select((l, i) => (l, i)).First(x => x.l.Contains(text)).i + 1;
}

/// <summary>Navigation over an ad-hoc compilation (no project file): fast, shared across tests.</summary>
public sealed class NavigationFixture : IDisposable
{
    public TestWorkspace T { get; } = new();
    public CodeIndex Index { get; }

    public NavigationFixture()
    {
        T.Write("Shapes.cs", NavFixture.Shapes);
        T.Write("Report.cs", NavFixture.Report);
        Index = new CodeIndex(T.Ws, useMsBuild: false);
    }

    public void Dispose()
    {
        Index.Dispose();
        T.Dispose();
    }
}

public sealed class NavigationTests(NavigationFixture f) : IClassFixture<NavigationFixture>
{
    private Task<string> Hierarchy(object args) => new CallHierarchyTool(f.Index).CallViaRegistry(args);

    /// <summary>Lines of the result without the one-time load note, ids replaced by "#" (ids depend on test order).</summary>
    private static string[] Norm(string result) =>
        Regex.Replace(result, @"#\d+", "#").Split('\n', StringSplitOptions.RemoveEmptyEntries)
             .Where(l => !l.StartsWith("[code index")).ToArray();

    [Fact]
    public async Task Callers_AttributesLocalFunctionAndLambdaCallsToEnclosingMember()
    {
        var r = Norm(await Hierarchy(new { symbol = "Helper.Format", direction = "callers" }));
        var line = NavFixture.LineOf(NavFixture.Report, "string Line(IShape s)");
        Assert.Equal([
            "callers of # method Helper.Format(double)  Report.cs:" + NavFixture.LineOf(NavFixture.Report, "public static string Format"),
            $"  # method Report.Render()  calls at Report.cs:{line}",
        ], r);
    }

    [Fact]
    public async Task Callers_OfType_AreConstructorCallers()
    {
        var r = Norm(await Hierarchy(new { symbol = "Circle", direction = "callers" }));
        Assert.Equal($"  # method App.Run()  calls at Report.cs:{NavFixture.LineOf(NavFixture.Report, "new Circle(1)")}", r[1]);
        Assert.Contains("is not constructed directly; use direction=references", await Hierarchy(new { symbol = "IShape", direction = "callers" }));
    }

    [Fact]
    public async Task Callers_ThroughInterfaceAndBase_AreMarkedVia()
    {
        var r = Norm(await Hierarchy(new { symbol = "Circle.Area", direction = "callers" }));
        Assert.Contains(r, l => l.StartsWith("  # method ShapeExtensions.TotalArea(IEnumerable<IShape>)") && l.EndsWith("(via IShape.Area())"));
        Assert.Contains(r, l => l.StartsWith("  # method Report.Render()") && l.EndsWith("(via IShape.Area())"));
        Assert.Contains(r, l => l.StartsWith("  # method ShapeBase.Describe()") && l.EndsWith("(via ShapeBase.Area())"));
    }

    [Fact]
    public async Task Callees_IncludeOperatorsConversionsExtensionsAndDispatch_HideExternalAndAutoProps()
    {
        var r = Norm(await Hierarchy(new { symbol = "Report.Render", direction = "callees" }));
        Assert.Contains(r, l => l.StartsWith("  # prop IShape.Name") && l.EndsWith("(dispatches to ShapeBase.Name, Square.Name)"));
        Assert.Contains(r, l => l.StartsWith("  # method Helper.Format(double)"));
        Assert.Contains(r, l => l.StartsWith("  # method IShape.Area()") && l.EndsWith("(dispatches to Circle.Area(), Square.Area(), BigSquare.Area())"));
        Assert.Contains(r, l => l.StartsWith("  # method ShapeExtensions.TotalArea(IEnumerable<IShape>)"));
        Assert.Contains(r, l => l.StartsWith("  # operator Money.operator +(Money, Money)"));
        Assert.Contains(r, l => l.StartsWith("  # operator Money.implicit operator Money(decimal)"));
        Assert.DoesNotContain(r, l => l.Contains("Report.Count") || l.Contains("Money.Amount")); // auto-properties
        Assert.DoesNotContain(r, l => l.Contains("Line(IShape)"));                               // local fn inlined
        Assert.Contains("  [4 external hidden: Enumerable.ToList, Enumerable.Select, string.Join, Func<TResult>.Invoke; include_external=true to show]", r);
    }

    [Fact]
    public async Task Callees_IncludeExternal()
    {
        var r = Norm(await Hierarchy(new { symbol = "Report.Render", direction = "callees", include_external = true }));
        Assert.Contains(r, l => l.Contains("Enumerable.Select") && l.Contains("(external)"));
        Assert.DoesNotContain(r, l => l.Contains("external hidden"));
    }

    [Fact]
    public async Task Callees_Recursion_ShowsExpandedAbove()
    {
        var r = Norm(await Hierarchy(new { symbol = "Report.Fact", direction = "callees", depth = 3 }));
        Assert.Equal("  # method Report.Fact(int)  Report.cs:" + NavFixture.LineOf(NavFixture.Report, "Fact(int n)") + "  (expanded above)", r[1]);
        Assert.Equal(2, r.Length);
    }

    [Fact]
    public async Task Callees_Depth2_ExpandsInSourceChildren()
    {
        var r = Norm(await Hierarchy(new { symbol = "App.Run", direction = "callees", depth = 2 }));
        var add = Array.FindIndex(r, l => l.StartsWith("  # method Report.Add(IShape)"));
        Assert.True(add > 0);
        Assert.StartsWith("    # method Report.Log(string)", r[add + 1]);
        Assert.Contains(r, l => l.StartsWith("  # ctor Circle.Circle(double)"));
    }

    [Fact]
    public async Task Callees_OnType_And_Abstract_GiveReasons()
    {
        Assert.Contains("(none: callees needs a method", await Hierarchy(new { symbol = "Report", direction = "callees" }));
        Assert.Contains("has no body (abstract/interface/partial declaration); try direction=implementations",
            await Hierarchy(new { symbol = "ShapeBase.Area", direction = "callees" }));
    }

    [Fact]
    public async Task Implementations_TypeHierarchy_DirectChildrenWithDepth()
    {
        var r = Norm(await Hierarchy(new { symbol = "ShapeBase", direction = "implementations", depth = 2 }));
        Assert.Equal([
            "implementations of # class ShapeBase  Shapes.cs:9",
            "  # class Circle  Shapes.cs:16",
            "  # class Square  Shapes.cs:21",
            "    # class BigSquare  Shapes.cs:27",
        ], r);
        var i = Norm(await Hierarchy(new { symbol = "IShape", direction = "derived" })); // alias
        Assert.Equal("  # class ShapeBase  Shapes.cs:9", i[1]);
    }

    [Fact]
    public async Task Implementations_Overrides_AreDirectOnly()
    {
        var r = Norm(await Hierarchy(new { symbol = "ShapeBase.Area", direction = "overrides" })); // alias
        Assert.Equal(["  # method Circle.Area()  Shapes.cs:18", "  # method Square.Area()  Shapes.cs:23"], r[1..]);
        var deep = Norm(await Hierarchy(new { symbol = "Square.Area", direction = "implementations" }));
        Assert.Equal(["  # method BigSquare.Area()  Shapes.cs:29"], deep[1..]);
    }

    [Fact]
    public async Task Implementations_NonVirtual_ExplainsWhy() =>
        Assert.Contains("is not virtual, abstract or an interface member; try direction=base or callers",
            await Hierarchy(new { symbol = "Helper.Format", direction = "implementations" }));

    [Fact]
    public async Task Base_MembersAndTypes()
    {
        Assert.Equal(["  # method Square.Area()  Shapes.cs:23"], Norm(await Hierarchy(new { symbol = "BigSquare.Area", direction = "base" }))[1..]);
        Assert.Equal(["  # method IShape.Area()  Shapes.cs:5"], Norm(await Hierarchy(new { symbol = "ShapeBase.Area", direction = "base" }))[1..]);
        Assert.Equal(["  # class ShapeBase  Shapes.cs:9"], Norm(await Hierarchy(new { symbol = "Square", direction = "base" }))[1..]);
        Assert.Equal(["  # interface IShape  Shapes.cs:3"], Norm(await Hierarchy(new { symbol = "ShapeBase", direction = "base" }))[1..]);
        var rec = await Hierarchy(new { symbol = "Money", direction = "base" });
        Assert.Contains("external hidden: IEquatable<T>", rec);
    }

    [Fact]
    public async Task References_FlatWithEnclosingMember()
    {
        var r = Norm(await Hierarchy(new { symbol = "Report.Count", direction = "references" }));
        Assert.Equal($"  Report.cs:{NavFixture.LineOf(NavFixture.Report, "Count++")}: Count++;  [in # method Report.Add(IShape)]", r[1]);
        Assert.Equal(2, r.Length);
    }

    [Fact]
    public async Task References_DoNotCascadeToOverrides()
    {
        var r = Norm(await Hierarchy(new { symbol = "IShape.Area", direction = "references" }));
        Assert.Equal(3, r.Length); // Render's local fn + TotalArea lambda; not Describe (ShapeBase.Area) or base.Area() (Square.Area)
        Assert.Contains(r, l => l.Contains("[in # method Report.Render()]"));
        Assert.Contains(r, l => l.Contains("[in # method ShapeExtensions.TotalArea(IEnumerable<IShape>)]"));
        var prop = Norm(await Hierarchy(new { symbol = "IShape.Name", direction = "references" }));
        Assert.Equal(2, prop.Length); // s.Name in Render; property accessor refs normalize to the property
    }

    [Fact]
    public async Task References_Paging()
    {
        var r = Norm(await Hierarchy(new { symbol = "IShape", direction = "references", max_results = 2 }));
        Assert.Equal(4, r.Length);
        Assert.Matches(@"^  \[\d+ more; call again with offset=2\]$", r[3]);
    }

    [Fact]
    public async Task SymbolSpecs_IdPositionAndErrors()
    {
        var first = await Hierarchy(new { symbol = "Helper.Format", direction = "callers" });
        var id = Regex.Match(first, @"callers of (#\d+)").Groups[1].Value;
        Assert.Equal(Norm(first), Norm(await Hierarchy(new { symbol = id, direction = "callers" })));
        Assert.Equal(Norm(first), Norm(await Hierarchy(new { symbol = $"Report.cs:{NavFixture.LineOf(NavFixture.Report, "public static string Format")}", direction = "callers" })));

        var ambiguous = await Hierarchy(new { symbol = "Area", direction = "callers" });
        Assert.StartsWith("error: 'Area' is ambiguous; call again with one of these ids:", ambiguous);
        Assert.Contains("method BigSquare.Area()  Shapes.cs:29", ambiguous);

        Assert.Contains("ambiguous", await Hierarchy(new { symbol = "Area", path = "Shapes.cs", direction = "callers" })); // all 5 are in that file
        Assert.StartsWith("callers of", Norm(await Hierarchy(new { symbol = "ShapeBase.Describe", path = "ShapeBase", direction = "callers" }))[0]); // junk path ignored
        Assert.StartsWith("callers of", Norm(await Hierarchy(new { symbol = "Helper.Format", path = "Shapes.cs", direction = "callers" }))[0]);   // wrong file: ignored, not fatal
        Assert.Contains("method Circle.Area()", await Hierarchy(new { symbol = "Area@18", path = "Shapes.cs", direction = "callers" }));
        Assert.StartsWith("error: unknown id #9999 (known: #1-#", await Hierarchy(new { symbol = "#9999", direction = "callers" }));
        Assert.StartsWith("error: missing required argument 'direction'", await new CallHierarchyTool(f.Index).CallViaRegistry(new { symbol = "Helper.Format" }));
        Assert.StartsWith("error: no source declaration named 'Nope'", await Hierarchy(new { symbol = "Nope", direction = "callers" }));
        Assert.StartsWith("error: unknown direction 'sideways'", await Hierarchy(new { symbol = "Helper.Format", direction = "sideways" }));
        Assert.StartsWith("callers of", Norm(await Hierarchy(new { symbol = "Helper.Format(double d)", direction = "callers" }))[0]); // tolerated
        Assert.StartsWith("callers of # method Helper.Format", Norm(await Hierarchy(new { symbol = "helper.format", direction = "callers" }))[0]); // case fallback
        Assert.StartsWith("callers of # method Helper.Format", Norm(await Hierarchy(new { symbol = "Helper.Format#12", direction = "callers" }))[0]); // glued id ignored
        Assert.StartsWith("callers of # method Helper.Format", Norm(await Hierarchy(new { symbol = "[Helper.Format]", direction = "callers" }))[0]);   // brackets
        Assert.Equal(Norm(first), Norm(await Hierarchy(new { symbol = $"{id} method Helper.Format(double)  Report.cs:32", direction = "callers" }))); // pasted line
    }

    [Fact]
    public async Task FindSymbol_RanksExactFirst_SupportsQualifiedAndKind()
    {
        var tool = new FindSymbolTool(f.Index);
        var sq = Norm(await tool.CallViaRegistry(new { query = "Square" }));
        Assert.StartsWith("# class Square  Shapes.cs:21", sq[0]);
        Assert.Contains(sq, l => l.StartsWith("# class BigSquare"));

        Assert.Equal(["# method Report.Add(IShape)  Report.cs:8"], Norm(await tool.CallViaRegistry(new { query = "Report.Add" })));
        var methods = Norm(await tool.CallViaRegistry(new { query = "Area", kind = "method" }));
        Assert.Equal(6, methods.Length); // 5 x Area + TotalArea (substring match), exact names first
        Assert.All(methods, l => Assert.Contains(" method ", l));
        Assert.StartsWith("# method ShapeExtensions.TotalArea", methods[^1]);
        Assert.StartsWith("(no symbols matching 'Zzz'", await tool.CallViaRegistry(new { query = "Zzz" }));
        Assert.StartsWith("error: unknown kind", await tool.CallViaRegistry(new { query = "A", kind = "banana" }));
    }

    [Fact]
    public async Task ParameterAliases_AreAccepted()
    {
        Assert.StartsWith("# class Square", Norm(await new FindSymbolTool(f.Index).CallViaRegistry(new { name = "Square" }))[0]);
        Assert.StartsWith("callers of # method Helper.Format", Norm(await Hierarchy(new { name = "Helper.Format", direction = "callers" }))[0]);
        var id = Regex.Match(await new FindSymbolTool(f.Index).CallViaRegistry(new { query = "Report.Log" }), @"#\d+").Value;
        Assert.StartsWith("// Report.cs:", await new ReadSymbolTool(f.T.Ws, f.Index).CallViaRegistry(new { symbol = id }));
        Assert.StartsWith("Report.cs:", await new SearchTool(f.T.Ws).CallViaRegistry(new { query = "Helper.Format" }));
        Assert.StartsWith("Report.cs:40: ", await new SymbolAtTool(f.Index).CallViaRegistry(new { file = "Report.cs", line = 40 }));
        Assert.StartsWith("error: missing required argument 'query'", await new FindSymbolTool(f.Index).CallViaRegistry(new { q = "x" }));
    }

    [Fact]
    public async Task SymbolAt_ListsUsesAndEnclosing()
    {
        var line = NavFixture.LineOf(NavFixture.Report, "r.Add(new Circle(1));");
        var r = Norm(await new SymbolAtTool(f.Index).CallViaRegistry(new { path = "Report.cs", line }));
        Assert.Equal($"Report.cs:{line}: r.Add(new Circle(1));", r[0]);
        Assert.Contains("  uses # method Report.Add(IShape)  Report.cs:8", r);
        Assert.Contains(r, l => l.StartsWith("  uses # class Circle"));
        Assert.Equal("  [in # method App.Run()]", r[^1]);

        var decl = Norm(await new SymbolAtTool(f.Index).CallViaRegistry(new { path = "Report.cs", line = 8 }));
        Assert.Equal("  declares # method Report.Add(IShape)  Report.cs:8", decl[1]);

        var col = Norm(await new SymbolAtTool(f.Index).CallViaRegistry(new { path = "Report.cs", line, col = 21 }));
        Assert.Equal(["  uses # class Circle  Shapes.cs:16", "  [in # method App.Run()]"], col[1..]);
    }

    [Fact]
    public async Task ReadSymbol_AcceptsId()
    {
        var found = await new FindSymbolTool(f.Index).CallViaRegistry(new { query = "Report.Log" });
        var id = Regex.Match(found, @"#\d+").Value;
        var r = await new ReadSymbolTool(f.T.Ws, f.Index).CallViaRegistry(new { name = id });
        Assert.Equal($"// Report.cs:{NavFixture.LineOf(NavFixture.Report, "void Log(")}-{NavFixture.LineOf(NavFixture.Report, "void Log(")} method Report.Log\n    private static void Log(string msg) => Console.WriteLine(msg);\n", r);
    }

    [Fact]
    public void Search_EnclosingMember()
    {
        var symbols = CSharpSymbols.Parse(NavFixture.Report);
        Assert.Equal("Report.Render", SearchTool.Enclosing(symbols, NavFixture.LineOf(NavFixture.Report, "Helper.Format(s.Area())")));
        Assert.Equal("Report", SearchTool.Enclosing(symbols, NavFixture.LineOf(NavFixture.Report, "public class Report")));
        Assert.Null(SearchTool.Enclosing(symbols, 1));
    }

    [Fact]
    public async Task Search_AppendsEnclosingMember()
    {
        var r = await new SearchTool(f.T.Ws).Call(new { pattern = "Helper.Format" });
        Assert.Equal($"Report.cs:{NavFixture.LineOf(NavFixture.Report, "string Line(")}: string Line(IShape s) => s.Name + \" \" + Helper.Format(s.Area());  [in Report.Render]\n", r);
    }

    [Fact]
    public async Task LoadNote_ReportedOnce_AdHocMode()
    {
        using var t = new TestWorkspace();
        t.Write("A.cs", "class A { }");
        using var index = new CodeIndex(t.Ws, useMsBuild: false);
        var tool = new FindSymbolTool(index);
        var first = await tool.Call(new { query = "A" });
        Assert.StartsWith("[code index: ad-hoc (MSBuild disabled; references to NuGet packages will not resolve), 1 files", first);
        Assert.DoesNotContain("[code index", await tool.Call(new { query = "A" }));
    }
}

/// <summary>Index freshness after edits, and the real MSBuild path. Each test owns its workspace.</summary>
public sealed class CodeIndexSyncTests
{
    [Fact]
    public async Task EditThroughReplace_IsSeenWithoutReload_AndIdsSurvive()
    {
        using var t = new TestWorkspace();
        t.Write("Shapes.cs", NavFixture.Shapes);
        t.Write("Report.cs", NavFixture.Report);
        using var index = new CodeIndex(t.Ws, useMsBuild: false);
        var hierarchy = new CallHierarchyTool(index);

        var before = await hierarchy.Call(new { symbol = "Report.Log", direction = "callers" });
        var id = Regex.Match(before, @"callers of (#\d+)").Groups[1].Value;
        Assert.Contains("Report.Add(IShape)", before);

        await new ReplaceTool(t.Ws).Call(new { path = "Report.cs", old_text = "        Log(\"added\");\n", new_text = "" });
        var after = await hierarchy.Call(new { symbol = id, direction = "callers" });
        Assert.DoesNotContain("[code index", after); // incremental, no reload
        Assert.Contains("(none: no callers found", after);
    }

    [Fact]
    public async Task Callees_ReportUnresolvedCalls()
    {
        using var t = new TestWorkspace();
        t.Write("A.cs", "public class A\n{\n    public void M()\n    {\n        N();\n        Missing.Call(1);\n        new Nope();\n    }\n    void N() { }\n}\n");
        using var index = new CodeIndex(t.Ws, useMsBuild: false);
        var r = await new CallHierarchyTool(index).Call(new { symbol = "A.M", direction = "callees" });
        Assert.Contains("method A.N()  A.cs:9", r);
        Assert.Contains("[2 unresolved (does not compile): Missing.Call (line 6), new Nope() (line 7)]", r);
    }

    [Fact]
    public async Task NewFile_TriggersReload_AndIdsSurvive()
    {
        using var t = new TestWorkspace();
        t.Write("Report.cs", NavFixture.Report);
        t.Write("Shapes.cs", NavFixture.Shapes);
        using var index = new CodeIndex(t.Ws, useMsBuild: false);
        var hierarchy = new CallHierarchyTool(index);
        var id = Regex.Match(await hierarchy.Call(new { symbol = "Helper.Format", direction = "callers" }), @"callers of (#\d+)").Groups[1].Value;

        t.Write("More.cs", "namespace Demo; public static class More { public static string X() => Helper.Format(1); }");
        var after = await hierarchy.Call(new { symbol = id, direction = "callers" });
        Assert.StartsWith("[code index: ad-hoc", after);
        Assert.Contains("method More.X()  calls at More.cs:1", after);
    }

    [Fact]
    public async Task MsBuild_LoadsProject_RestoresIfNeeded()
    {
        using var t = new TestWorkspace();
        t.Write("Demo.csproj", NavFixture.Csproj);
        t.Write("Shapes.cs", NavFixture.Shapes);
        t.Write("Report.cs", NavFixture.Report);
        using var index = new CodeIndex(t.Ws, useMsBuild: true, allowRestore: true);

        var r = await new CallHierarchyTool(index).Call(new { symbol = "Helper.Format", direction = "callers" });
        Assert.Matches(@"^\[code index: msbuild: \. \(1 project\), \d+ files", r); // incl. generated obj/*.g.cs
        Assert.Contains("method Report.Render()  calls at Report.cs:", r);
        Assert.True(File.Exists(Path.Combine(t.Root, "obj", "project.assets.json")));
    }

    [Fact]
    public async Task MsBuild_FallsBackToAdHoc_WhenProjectIsBroken()
    {
        using var t = new TestWorkspace();
        t.Write("Broken.csproj", "<Project><this is not xml");
        t.Write("A.cs", "public class A { public void M() { N(); } public void N() { } }");
        using var index = new CodeIndex(t.Ws, useMsBuild: true, allowRestore: false);
        var r = await new CallHierarchyTool(index).Call(new { symbol = "A.N", direction = "callers" });
        Assert.StartsWith("[code index: ad-hoc (", r);
        Assert.Contains("method A.M()  calls at A.cs:1", r);
    }
}
