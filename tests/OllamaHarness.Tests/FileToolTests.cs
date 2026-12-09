using OllamaHarness.Tools;

namespace OllamaHarness.Tests;

public sealed class WorkspaceTests : IDisposable
{
    private readonly TestWorkspace _t = new();
    public void Dispose() => _t.Dispose();

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("a/../../outside.txt")]
    [InlineData("/../outside.txt")]
    public void Resolve_RejectsPathsOutsideRoot(string path) =>
        Assert.Contains("access denied", Assert.Throws<ToolException>(() => _t.Ws.Resolve(path)).Message);

    [Theory]
    [InlineData("/", "")]
    [InlineData("/src/A.cs", "src/A.cs")]
    [InlineData("/etc/passwd", "etc/passwd")] // reinterpreted inside the root, never the real /etc
    public void Resolve_RootedPathOutsideRoot_IsTreatedAsRootRelative(string path, string expectedRel) =>
        Assert.Equal(Path.GetFullPath(Path.Combine(_t.Root, expectedRel)).TrimEnd('/'), _t.Ws.Resolve(path).TrimEnd('/'));

    [Fact]
    public void Resolve_AbsolutePathInsideRoot_Kept() =>
        Assert.Equal(Path.Combine(_t.Root, "x.cs"), _t.Ws.Resolve(Path.Combine(_t.Root, "x.cs")));

    [Fact]
    public void Resolve_RejectsSymlinkEscapingRoot()
    {
        if (OperatingSystem.IsWindows()) return;
        File.CreateSymbolicLink(Path.Combine(_t.Root, "link"), "/etc/hostname");
        Assert.Throws<ToolException>(() => _t.Ws.Resolve("link"));
    }

    [Theory]
    [InlineData("*.cs", "src/a/Foo.cs", true)]
    [InlineData("*.cs", "Foo.cs", true)]
    [InlineData("*.cs", "Foo.csproj", false)]
    [InlineData("src/*.cs", "src/a/Foo.cs", false)]
    [InlineData("src/**/*.cs", "src/a/Foo.cs", true)]
    [InlineData("src/**/*.cs", "src/Foo.cs", true)]
    [InlineData("**/Foo?.cs", "x/Foo1.cs", true)]
    public void GlobToRegex(string glob, string path, bool expected) =>
        Assert.Equal(expected, Workspace.GlobToRegex(glob).IsMatch(path));
}

public sealed class ListFilesToolTests : IDisposable
{
    private readonly TestWorkspace _t = new();
    private readonly ListFilesTool _tool;

    public ListFilesToolTests()
    {
        _tool = new ListFilesTool(_t.Ws);
        _t.Write("README.md", "");
        _t.Write("src/A.cs", "");
        _t.Write("src/sub/B.cs", "");
        _t.Write("src/obj/Gen.cs", "");
        _t.Write("bin/x.dll", "");
    }

    public void Dispose() => _t.Dispose();

    [Fact]
    public async Task NonRecursive_ListsDirsWithSlashAndSkipsIgnored()
    {
        var r = await _tool.Call(new { });
        Assert.Equal("src/\nREADME.md\n", r);
    }

    [Fact]
    public async Task Recursive_ListsNestedFiles_SkipsBinObj()
    {
        var r = await _tool.Call(new { recursive = true });
        Assert.Equal("README.md\nsrc/A.cs\nsrc/sub/B.cs\n", r);
    }

    [Fact]
    public async Task Recursive_WithGlobAndPath()
    {
        var r = await _tool.Call(new { path = "src", recursive = "true", glob = "*.cs" });
        Assert.Equal("src/A.cs\nsrc/sub/B.cs\n", r);
    }

    [Fact]
    public async Task MaxResults_ReportsRemainder()
    {
        var r = await _tool.Call(new { recursive = true, max_results = 1 });
        Assert.Equal("README.md\n[2 more; narrow path or glob]\n", r);
    }
}

public sealed class SearchToolTests : IDisposable
{
    private readonly TestWorkspace _t = new();
    private readonly SearchTool _tool;

    public SearchToolTests()
    {
        _tool = new SearchTool(_t.Ws);
        _t.Write("a.cs", "class A\n{\n    void Foo(int x) { }\n}\n");
        _t.Write("dir/b.cs", "// calls Foo(1)\nFoo(1);\n");
        _t.Write("obj/c.cs", "Foo(2);\n");
        _t.Write("notes.txt", "foo lowercase\n");
    }

    public void Dispose() => _t.Dispose();

    [Fact]
    public async Task Regex_ReturnsPathLineText_SkipsObj()
    {
        var r = await _tool.Call(new { pattern = @"Foo\(\d" });
        Assert.Equal("dir/b.cs:1: // calls Foo(1)\ndir/b.cs:2: Foo(1);  [in top-level statements]\n", r);
    }

    [Fact]
    public async Task InvalidRegex_FallsBackToLiteral()
    {
        var r = await _tool.Call(new { pattern = "Foo(", glob = "*.cs" });
        Assert.StartsWith("[note: invalid regex", r);
        Assert.Contains("a.cs:3: void Foo(int x) { }", r);
    }

    [Fact]
    public async Task IgnoreCase_AndMaxResults()
    {
        var r = await _tool.Call(new { pattern = "foo", ignore_case = true, max_results = 2 });
        Assert.EndsWith("[2 more matches in 3 files; narrow pattern, path or glob]\n", r);
    }

    [Fact]
    public async Task SingleFilePath()
    {
        Assert.Equal("notes.txt:1: foo lowercase\n", await _tool.Call(new { pattern = "foo", path = "notes.txt" }));
    }

    [Fact]
    public async Task NoMatches() => Assert.Equal("(no matches)", await _tool.Call(new { pattern = "zzz" }));
}

public sealed class ReadFileToolTests : IDisposable
{
    private readonly TestWorkspace _t = new();
    public void Dispose() => _t.Dispose();

    [Fact]
    public async Task Range_IsLineNumbered()
    {
        _t.Write("f.txt", "a\nb\nc\nd\n");
        var r = await new ReadFileTool(_t.Ws).Call(new { path = "f.txt", start_line = "2", max_lines = 2 });
        Assert.Equal("2\tb\n3\tc\n[showing lines 2-3 of 4]\n", r);
    }
}
