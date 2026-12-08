using OllamaHarness.Tools;

namespace OllamaHarness.Tests;

public sealed class CSharpToolTests : IDisposable
{
    private const string Source = """
        using System;

        Console.WriteLine("hi");
        Console.WriteLine("bye");

        namespace Demo;

        /// <summary>Doc.</summary>
        [Serializable]
        public sealed class Agent : IDisposable
        {
            private int _a, _b = 2;
            public const string Name = "x";

            public Agent(int a) { _a = a; }

            public int Count { get; set; }

            public string Run() => "r";

            public string Run(int times)
            {
                return string.Concat(Enumerable.Repeat("r", times));
            }

            public void Dispose() { }

            private sealed class Inner
            {
                public void Run() { }
            }
        }

        public record Point(int X, int Y);

        public enum Color { Red, Green }
        """;

    private readonly TestWorkspace _t = new();

    public CSharpToolTests() => _t.Write("Agent.cs", Source);
    public void Dispose() => _t.Dispose();

    [Fact]
    public async Task Outline_ShowsNestedDeclarationsWithLineRanges()
    {
        var r = await new OutlineTool(_t.Ws).Call(new { path = "Agent.cs" });
        Assert.Equal("""
            3-4 top-level statements
            6-36 namespace Demo
            10-32 public sealed class Agent : IDisposable
              12 field private int _a, _b
              13 const public const string Name
              15 ctor public Agent(int a)
              17 prop public int Count
              19 method public string Run()
              21-24 method public string Run(int times)
              26 method public void Dispose()
              28-31 private sealed class Inner
                30 method public void Run()
            34 public record Point(int X, int Y)
            36 public enum Color

            """.ReplaceLineEndings("\n"), r);
    }

    [Fact]
    public async Task Outline_RejectsNonCSharp()
    {
        _t.Write("x.txt", "");
        Assert.StartsWith("error: only C#", await new OutlineTool(_t.Ws).CallViaRegistry(new { path = "x.txt" }));
    }

    [Fact]
    public async Task ReadSymbol_ReturnsAllOverloadsAndNested_WithoutLineNumbers()
    {
        var r = await new ReadSymbolTool(_t.Ws).Call(new { path = "Agent.cs", name = "Run" });
        Assert.Contains("// Agent.cs:19-19 method Agent.Run\n    public string Run() => \"r\";\n", r);
        Assert.Contains("// Agent.cs:21-24 method Agent.Run\n    public string Run(int times)\n    {\n", r);
        Assert.Contains("// Agent.cs:30-30 method Agent.Inner.Run\n", r);
    }

    [Fact]
    public async Task ReadSymbol_QualifiedAndAtLine()
    {
        var tool = new ReadSymbolTool(_t.Ws);
        var nested = await tool.Call(new { path = "Agent.cs", name = "Inner.Run" });
        Assert.StartsWith("// Agent.cs:30-30 method Agent.Inner.Run\n", nested);
        Assert.DoesNotContain("21-24", nested);

        var overload = await tool.Call(new { path = "Agent.cs", name = "Agent.Run@22" });
        Assert.StartsWith("// Agent.cs:21-24", overload);
        Assert.DoesNotContain("19-19", overload);
    }

    [Fact]
    public async Task ReadSymbol_TypeIncludesAttributes_AndToleratesParens()
    {
        var tool = new ReadSymbolTool(_t.Ws);
        var type = await tool.Call(new { path = "Agent.cs", name = "Color" });
        Assert.Equal("// Agent.cs:36-36 enum Color\npublic enum Color { Red, Green }\n", type);

        var ctor = await tool.Call(new { path = "Agent.cs", name = "Agent(int a)" });
        Assert.Contains("ctor Agent.Agent", ctor);
    }

    [Fact]
    public async Task ReadSymbol_NotFound_ListsNames()
    {
        var r = await new ReadSymbolTool(_t.Ws).Call(new { path = "Agent.cs", name = "Nope" });
        Assert.StartsWith("error: no declaration named 'Nope'", r);
        Assert.Contains("Agent, _a, _b, Name, Count, Run", r);
    }
}
