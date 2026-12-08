using OllamaHarness.Tools;

namespace OllamaHarness.Tests;

public sealed class BuildToolTests : IDisposable
{
    private readonly TestWorkspace _t = new();
    public void Dispose() => _t.Dispose();

    [Fact]
    public void Summarize_ParsesDedupesAndRelativizes()
    {
        var tool = new BuildTool(_t.Ws, maxErrors: 1);
        var root = _t.Root;
        var output = $"""
            {root}/src/A.cs(3,5): error CS1002: ; expected [{root}/p.csproj::TargetFramework=net8.0]
            {root}/src/A.cs(3,5): error CS1002: ; expected [{root}/p.csproj::TargetFramework=net10.0]
            {root}/src/B.cs(10,1): error CS0103: The name 'x' does not exist in the current context [{root}/p.csproj]
            {root}/src/C.cs(1,1,1,5): warning CS0168: The variable 'e' is declared but never used [{root}/p.csproj]
            MSBUILD : error MSB1009: Project file does not exist.
            some noise line
            """;
        var r = tool.Summarize(output, exitCode: 1);
        Assert.Equal("""
            build FAILED: 3 error(s), 1 warning(s)
            src/A.cs:3:5: error CS1002: ; expected
            [2 more errors; fix these first]
            src/C.cs:1:1: warning CS0168: The variable 'e' is declared but never used

            """.ReplaceLineEndings("\n"), r);
    }

    [Fact]
    public async Task RealBuild_ReportsCompilerErrorThenSucceeds()
    {
        _t.Write("p.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Library</OutputType></PropertyGroup>
            </Project>
            """);
        _t.Write("A.cs", "class A { void M() { int x = 1 } }\n");
        var tool = new BuildTool(_t.Ws);

        var failed = await tool.Call(new { });
        Assert.StartsWith("build FAILED: 1 error(s)", failed);
        Assert.Contains("A.cs:1:32: error CS1002: ; expected", failed);

        _t.Write("A.cs", "class A { void M() { } }\n");
        Assert.StartsWith("build succeeded: 0 error(s)", await tool.Call(new { project = "p.csproj" }));

        var fallback = await tool.Call(new { project = "A.cs" }); // not a project -> builds root
        Assert.StartsWith("[note: 'A.cs' is not a project/solution; built the working directory instead]\nbuild succeeded", fallback);
    }
}
