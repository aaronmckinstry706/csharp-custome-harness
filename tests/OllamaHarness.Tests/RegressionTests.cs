using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OllamaHarness.Agent;
using OllamaHarness.Ollama;
using OllamaHarness.Semantic;
using OllamaHarness.Tools;

namespace OllamaHarness.Tests;

/// <summary>Regressions from the bug hunt: file tools, CLI-facing plumbing, agent loop.</summary>
public sealed class FileRegressionTests
{
    [Fact]
    public async Task Symlinks_ParentDirOrFileLeadingOutside_AreDenied_InsideOnesWork()
    {
        if (OperatingSystem.IsWindows()) return; // symlinks need privileges there
        using var outside = new TestWorkspace();
        outside.Write("secret.txt", "TOPSECRET");
        using var t = new TestWorkspace();
        t.Write("a.txt", "inside");
        Directory.CreateSymbolicLink(Path.Combine(t.Root, "linkdir"), outside.Root);
        File.CreateSymbolicLink(Path.Combine(t.Root, "leak.txt"), Path.Combine(outside.Root, "secret.txt"));
        File.CreateSymbolicLink(Path.Combine(t.Root, "ok.txt"), Path.Combine(t.Root, "a.txt"));

        var read = new ReadFileTool(t.Ws);
        Assert.Contains("access denied", await read.CallViaRegistry(new { path = "linkdir/secret.txt" }));
        Assert.Contains("access denied", await read.CallViaRegistry(new { path = "leak.txt" }));
        Assert.Contains("inside", await read.CallViaRegistry(new { path = "ok.txt" }));

        var search = await new SearchTool(t.Ws).CallViaRegistry(new { pattern = "TOPSECRET|inside" });
        Assert.DoesNotContain("TOPSECRET", search);
        Assert.Contains("ok.txt:1: inside", search);

        var list = await new ListFilesTool(t.Ws).CallViaRegistry(new { recursive = true });
        Assert.DoesNotContain("leak.txt", list);
        Assert.DoesNotContain("linkdir", await new ListFilesTool(t.Ws).CallViaRegistry(new { }));
    }

    [Fact]
    public async Task ReadFile_LineLongerThanCap_IsCut_AndPointsPastIt()
    {
        using var t = new TestWorkspace();
        t.Write("huge.txt", new string('x', 5000) + "\nsecond\n");
        var r = await new ReadFileTool(t.Ws, maxBytes: 1000).CallViaRegistry(new { path = "huge.txt" });
        Assert.Contains("[line 1 cut at 800 of 5000 chars]", r);
        Assert.Contains("start_line=2", r);
        Assert.Contains("second", await new ReadFileTool(t.Ws, maxBytes: 1000).CallViaRegistry(new { path = "huge.txt", start_line = 2 }));
    }

    [Fact]
    public async Task Replace_TabSeparatedData_IsNotTreatedAsLineNumbers()
    {
        using var t = new TestWorkspace();
        t.Write("d.tsv", "1\tfoo\n2\tbar\n");
        var r = await new ReplaceTool(t.Ws).CallViaRegistry(new { path = "d.tsv", old_text = "2\tbar", new_text = "9\tbar" });
        Assert.StartsWith("ok", r);
        Assert.Equal("1\tfoo\n9\tbar\n", t.Read("d.tsv"));
        Assert.DoesNotContain("3\t", r); // no phantom line after the trailing newline
    }

    [Fact]
    public async Task Replace_PastedLineNumbers_StillStripped_WhenOnlyThatMatches()
    {
        using var t = new TestWorkspace();
        t.Write("a.cs", "int a = 1;\nint b = 2;\n");
        Assert.StartsWith("ok", await new ReplaceTool(t.Ws).CallViaRegistry(new { path = "a.cs", old_text = "2\tint b = 2;", new_text = "2\tint b = 3;" }));
        Assert.Equal("int a = 1;\nint b = 3;\n", t.Read("a.cs"));
        Assert.Contains("more than whitespace/line numbers", await new ReplaceTool(t.Ws).CallViaRegistry(new { path = "a.cs", old_text = "1\t", new_text = "x" }));
    }

    [Fact]
    public async Task Replace_InvalidUtf8_IsRefused_FileUntouched()
    {
        using var t = new TestWorkspace();
        var full = Path.Combine(t.Root, "latin1.txt");
        byte[] bytes = [.. "caf"u8, 0xE9, (byte)'\n', .. "x = 1\n"u8];
        File.WriteAllBytes(full, bytes);
        var r = await new ReplaceTool(t.Ws).CallViaRegistry(new { path = "latin1.txt", old_text = "x = 1", new_text = "x = 2" });
        Assert.Contains("not valid UTF-8", r);
        Assert.Equal(bytes, File.ReadAllBytes(full));
    }

    [Fact]
    public async Task Replace_KeepsFormFeedsAndUnicodeLineSeparators_LineNumbersAgree()
    {
        using var t = new TestWorkspace();
        const string original = "a\fb\nvar s = \"x\u2028y\";\nlast\n";
        t.Write("f.txt", original);
        Assert.Contains("3\tlast", await new ReadFileTool(t.Ws).CallViaRegistry(new { path = "f.txt" }));
        Assert.Contains("f.txt:3: last", await new SearchTool(t.Ws).CallViaRegistry(new { pattern = "last" }));
        Assert.StartsWith("ok", await new ReplaceTool(t.Ws).CallViaRegistry(new { path = "f.txt", old_text = "last", new_text = "LAST" }));
        Assert.Equal(original.Replace("last", "LAST"), t.Read("f.txt"));
    }

    [Fact]
    public async Task ListFiles_GlobWithDirectory_ImpliesRecursive()
    {
        using var t = new TestWorkspace();
        t.Write("src/App/A.cs", "");
        t.Write("other/B.cs", "");
        Assert.Equal("src/App/A.cs\n", await new ListFilesTool(t.Ws).CallViaRegistry(new { glob = "src/**/*.cs" }));
    }

    [Fact]
    public async Task Outline_And_ReadSymbol_ShowTopLevelFunctions_SearchKeepsTopLevelContext()
    {
        using var t = new TestWorkspace();
        t.Write("Program.cs", "Console.WriteLine(Fib(5));\nstatic int Fib(int n) => n < 2 ? n : Fib(n - 1);\n");
        Assert.Equal("1-2 top-level statements\n  2 function static int Fib(int n)\n", await new OutlineTool(t.Ws).CallViaRegistry(new { path = "Program.cs" }));
        Assert.Contains("static int Fib(int n) =>", await new ReadSymbolTool(t.Ws).CallViaRegistry(new { path = "Program.cs", name = "Fib" }));
        Assert.Contains("[in top-level statements]", await new SearchTool(t.Ws).CallViaRegistry(new { pattern = "Fib\\(n - 1" }));
    }

    [Fact]
    public void BuildSummary_KeepsCodelessWarnings_RelativizesPositionlessPaths()
    {
        using var t = new TestWorkspace();
        var csproj = Path.Combine(t.Root, "App", "App.csproj");
        var output = $"""
            {csproj}(3,42): warning : custom warn [{csproj}]
            {csproj} : error NU1102: Unable to find package X [{csproj}]
            """;
        var r = new BuildTool(t.Ws).Summarize(output, exitCode: 1);
        Assert.Contains("App/App.csproj:3:42: warning: custom warn", r);
        Assert.Contains("App/App.csproj: error NU1102: Unable to find package X", r);
        Assert.DoesNotContain(t.Root, r);
    }
}

public sealed class PlumbingRegressionTests
{
    private static ToolCall Call(string name, JsonElement args) => new() { Function = new ToolCallFunction { Name = name, Arguments = args } };

    [Fact]
    public async Task ToolRegistry_ArgumentsAsJsonString_AreParsed_NonObjectsRejected()
    {
        using var t = new TestWorkspace();
        t.Write("a.txt", "hello");
        var reg = new ToolRegistry().Register(new ReadFileTool(t.Ws));
        var asString = JsonSerializer.SerializeToElement("{\"path\":\"a.txt\",\"max_lines\":1.0}");
        Assert.Contains("hello", await reg.InvokeAsync(Call("read_file", asString), CancellationToken.None));
        Assert.Equal("error: arguments must be a JSON object, got array",
            await reg.InvokeAsync(Call("read_file", JsonSerializer.SerializeToElement(new[] { 1 })), CancellationToken.None));
    }

    private sealed class FixedResponse(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/x-ndjson") });
    }

    [Fact]
    public async Task OllamaClient_StreamWithoutDone_IsAnError()
    {
        var body = JsonSerializer.Serialize(new { message = new { role = "assistant", content = "partial" }, done = false });
        using var client = new OllamaClient(new HttpClient(new FixedResponse(body)) { BaseAddress = new Uri("http://fake/") });
        var ex = await Assert.ThrowsAsync<OllamaException>(async () =>
        {
            await foreach (var _ in client.ChatStreamAsync(new ChatRequest { Model = "m", Messages = [] })) { }
        });
        Assert.Contains("ended before the response was complete", ex.Message);
    }

    [Fact]
    public async Task RoundLimit_AnswersEveryPendingCall_SoHistoryStaysWellFormed()
    {
        var fake = new FakeOllama();
        var client = new OllamaClient(new HttpClient(fake) { BaseAddress = new Uri("http://fake/") });
        var tool = new CountingTool("t", false, n => $"ok {n}");
        var agent = new ChatAgent(client, new ToolRegistry().Register(tool), "m", new StringWriter()) { MaxToolRounds = 1 };
        fake.Responses.Enqueue(FakeOllama.ToolCall("t", new { }, 10));
        fake.Responses.Enqueue(FakeOllama.ToolCall("t", new { }, 10));

        await agent.RunTurnAsync("go", CancellationToken.None);

        Assert.Equal(1, tool.Calls);
        var last = agent.History[^1];
        Assert.Equal("tool", last.Role);
        Assert.StartsWith("error: not run; the tool round limit (1)", last.Content);
        Assert.Equal("assistant", agent.History[^2].Role);
    }
}

/// <summary>Names exactly as results print them must resolve back to the same symbol.</summary>
public sealed class SpecRoundTripFixture : IDisposable
{
    public const string Source = """
        namespace Hunt;

        public interface IRepo<T> { T Get(int id); }
        public sealed class IntRepo : IRepo<int> { public int Get(int id) => id; }
        public class Explicit : IDisposable { void IDisposable.Dispose() { } }
        public class Counter
        {
            public int Count { get; set; }
            public int this[int i] => i + Count;
            public static Counter operator +(Counter a, Counter b) => new() { Count = a.Count + b.Count };
            public static Counter operator -(Counter a) => a;
            public static Counter operator -(Counter a, Counter b) => a;
            public static implicit operator int(Counter c) => c.Count;
        }
        public static class Use
        {
            public static int Run()
            {
                IRepo<int> r = new IntRepo();
                var c = new Counter();
                c = c + c;
                return r.Get(1) + c[0] + c;
            }
        }
        """;

    public TestWorkspace T { get; } = new();
    public CodeIndex Index { get; }

    public SpecRoundTripFixture()
    {
        T.Write("Nav.cs", Source);
        Index = new CodeIndex(T.Ws, useMsBuild: false);
    }

    public void Dispose()
    {
        Index.Dispose();
        T.Dispose();
    }
}

public sealed class SpecRoundTripTests(SpecRoundTripFixture f) : IClassFixture<SpecRoundTripFixture>
{
    private async Task<string> Header(string spec)
    {
        var r = await new CallHierarchyTool(f.Index).CallViaRegistry(new { symbol = spec, direction = "callers" });
        var line = r.Split('\n').First(l => !l.StartsWith("[code index"));
        return Regex.Replace(line, @"#\d+ ", "");
    }

    [Theory]
    [InlineData("IRepo<T>.Get", "callers of method IRepo<T>.Get(int)")]
    [InlineData("IRepo<int>.Get(int)", "callers of method IRepo<T>.Get(int)")]
    [InlineData("Counter.this[int]", "callers of indexer Counter.this[int]")]
    [InlineData("Counter.operator +(Counter, Counter)", "callers of operator Counter.operator +(Counter, Counter)")]
    [InlineData("Counter.operator -(Counter)", "callers of operator Counter.operator -(Counter)")]
    [InlineData("Counter.operator -(Counter, Counter)", "callers of operator Counter.operator -(Counter, Counter)")]
    [InlineData("Counter.implicit operator int", "callers of operator Counter.implicit operator int(Counter)")]
    [InlineData("IntRepo.IntRepo()", "callers of ctor IntRepo.IntRepo()")]
    [InlineData("Explicit.IDisposable.Dispose()", "callers of method Explicit.IDisposable.Dispose()")]
    public async Task PrintedNames_ResolveBack(string spec, string expectedHeader) =>
        Assert.StartsWith(expectedHeader, await Header(spec));

    [Fact]
    public async Task OperatorWithoutParameters_IsAmbiguousBetweenOverloads()
    {
        var r = await new CallHierarchyTool(f.Index).CallViaRegistry(new { symbol = "Counter.operator -", direction = "callers" });
        Assert.Contains("is ambiguous", r);
    }

    [Fact]
    public async Task ReadSymbol_AcceptsPrintedNames_AndNamesWithoutPath()
    {
        var tool = new ReadSymbolTool(f.T.Ws, f.Index);
        Assert.Contains("public int this[int i]", await tool.CallViaRegistry(new { name = "Counter.this[int]", path = "Nav.cs" }));
        Assert.Contains("void IDisposable.Dispose()", await tool.CallViaRegistry(new { name = "Explicit.IDisposable.Dispose", path = "Nav.cs" }));
        Assert.Contains("T Get(int id);", await tool.CallViaRegistry(new { name = "IRepo<T>.Get", path = "Nav.cs" }));
        Assert.Contains("public static int Run()", await tool.CallViaRegistry(new { name = "Use.Run" }));
    }

    [Fact]
    public async Task References_SameLineGrouped_CallersCountDistinctLines()
    {
        var refs = await new CallHierarchyTool(f.Index).CallViaRegistry(new { symbol = "Counter.Count", direction = "references" });
        var opLine = NavFixture.LineOf(SpecRoundTripFixture.Source, "operator +(Counter a");
        Assert.Single(refs.Split('\n'), l => l.Contains($"Nav.cs:{opLine}:"));
        Assert.Contains("(x3)", refs);

        var callers = await new CallHierarchyTool(f.Index).CallViaRegistry(new { symbol = "Counter.Count", direction = "callers" });
        Assert.Contains($"calls at Nav.cs:{opLine}\n", callers.Replace("  [in", "\n")); // no "(+2)" for the same line
    }

    [Fact]
    public async Task Paging_OffsetPastEnd_IsExplained_LineCapKeepsCountsRight()
    {
        var past = await new CallHierarchyTool(f.Index).CallViaRegistry(new { symbol = "Counter.Count", direction = "callers", offset = 50 });
        Assert.Contains("(nothing at offset=50; there are", past);

        // Cap of 2 lines: header isn't counted; 2 edges shown -> "more" counts from the 3rd edge.
        var all = await new CallHierarchyTool(f.Index).CallViaRegistry(new { symbol = "Counter.Count", direction = "callers" });
        var total = all.Split('\n').Count(l => l.StartsWith("  #"));
        var capped = await new CallHierarchyTool(f.Index, maxLines: 2).CallViaRegistry(new { symbol = "Counter.Count", direction = "callers" });
        Assert.Contains($"[{total - 2} more; call again with offset=2]", capped);
    }
}

public sealed class ReadSymbolLeniencyTests(SpecRoundTripFixture f) : IClassFixture<SpecRoundTripFixture>
{
    [Fact]
    public async Task StrayHash_AndMissingPath_AreTolerated_WhenIndexed()
    {
        var r = await new ReadSymbolTool(f.T.Ws, f.Index).CallViaRegistry(new { name = "#Use.Run", path = "Use.cs" });
        Assert.Contains("public static int Run()", r);
    }
}

public sealed class LocalFunctionSymbolAtTests
{
    [Fact]
    public async Task SymbolAt_LocalFunctionLine_DoesNotClaimToDeclareContainer()
    {
        using var t = new TestWorkspace();
        t.Write("Local.cs", """
            public class Parser
            {
                public int Parse(string s)
                {
                    int Digit(char c) => c - '0';
                    return Digit(s[0]);
                }
            }
            """);
        using var index = new CodeIndex(t.Ws, useMsBuild: false);
        var r = await new SymbolAtTool(index).CallViaRegistry(new { path = "Local.cs", line = 5 });
        Assert.DoesNotContain("declares", r);
        Assert.DoesNotContain("uses #1 method Parser.Parse", r);
        Assert.Matches(@"\[in #\d+ method Parser\.Parse\(string\)\]", r);
    }
}
