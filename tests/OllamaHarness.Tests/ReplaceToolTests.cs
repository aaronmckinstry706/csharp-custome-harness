using System.Text;
using OllamaHarness.Tools;

namespace OllamaHarness.Tests;

public sealed class ReplaceToolTests : IDisposable
{
    private const string Code = """
        class C
        {
            void A()
            {
                var x = 1;
                Log(x);
            }

            void B()
            {
                var x = 1;
                Log(x);
            }
        }

        """;

    private readonly TestWorkspace _t = new();
    private readonly ReplaceTool _tool;

    public ReplaceToolTests()
    {
        _tool = new ReplaceTool(_t.Ws);
        _t.Write("C.cs", Code.ReplaceLineEndings("\n"));
    }

    public void Dispose() => _t.Dispose();

    [Fact]
    public async Task ExactUniqueMatch_ReplacesAndReturnsContext()
    {
        var r = await _tool.Call(new { path = "C.cs", old_text = "void B()", new_text = "void Bee()" });
        Assert.StartsWith("ok: edited C.cs\n", r);
        Assert.Contains("9\t    void Bee()\n", r);
        Assert.Contains("    void Bee()\n", _t.Read("C.cs"));
    }

    [Fact]
    public async Task MultipleMatches_ErrorListsLines_FileUnchanged()
    {
        var r = await _tool.CallViaRegistry(new { path = "C.cs", old_text = "var x = 1;", new_text = "var x = 2;" });
        Assert.Equal("error: old_text matches 2 times (lines 5, 11); include more surrounding lines to make it unique", r);
        Assert.Equal(Code.ReplaceLineEndings("\n"), _t.Read("C.cs"));
    }

    [Fact]
    public async Task WhitespaceMismatch_FuzzyMatchesAndReindents()
    {
        // Model dropped the indentation and used a single space.
        var r = await _tool.Call(new
        {
            path = "C.cs",
            old_text = "void B()\n{\n    var x  = 1;",
            new_text = "void B()\n{\n    var x = 42;",
        });
        Assert.Contains("matched ignoring whitespace", r);
        Assert.Contains("    void B()\n    {\n        var x = 42;\n        Log(x);\n", _t.Read("C.cs"));
    }

    [Fact]
    public async Task NotFound_ShowsClosestLines()
    {
        var r = await _tool.CallViaRegistry(new { path = "C.cs", old_text = "void Bx()", new_text = "void Y()" });
        Assert.StartsWith("error: old_text not found in C.cs. Closest text is at line ", r);
    }

    [Fact]
    public async Task LineNumberPrefixes_AreStripped()
    {
        await _tool.Call(new { path = "C.cs", old_text = " 9\t    void B()\n10\t    {", new_text = " 9\t    void Z()\n10\t    {" });
        Assert.Contains("    void Z()\n    {\n", _t.Read("C.cs"));
    }

    [Fact]
    public async Task EmptyNewText_Deletes()
    {
        var r = await _tool.Call(new { path = "C.cs", old_text = "class C\n", new_text = "" });
        Assert.StartsWith("ok:", r);
        Assert.StartsWith("{", _t.Read("C.cs"));
    }

    [Fact]
    public async Task PreservesCrlfAndBom()
    {
        var full = Path.Combine(_t.Root, "W.cs");
        File.WriteAllText(full, "a\r\nb\r\nc\r\n", new UTF8Encoding(true));
        await _tool.Call(new { path = "W.cs", old_text = "a\nb", new_text = "a\nB" });
        var bytes = File.ReadAllBytes(full);
        Assert.Equal(Encoding.UTF8.Preamble.ToArray(), bytes[..3]);
        Assert.Equal("a\r\nB\r\nc\r\n", Encoding.UTF8.GetString(bytes[3..]));
    }

    [Theory]
    [InlineData("1\tfoo\n2\tbar", "foo\nbar")]
    [InlineData("1\tfoo\nbar", "1\tfoo\nbar")] // not every line prefixed -> untouched
    [InlineData("var a = 1;", "var a = 1;")]
    public void StripLineNumbers(string input, string expected) =>
        Assert.Equal(expected, ReplaceTool.StripLineNumbers(input));
}
