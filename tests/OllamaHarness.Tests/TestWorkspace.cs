using System.Text.Json;
using OllamaHarness.Tools;

namespace OllamaHarness.Tests;

/// <summary>Temp directory sandbox; deleted on dispose.</summary>
public sealed class TestWorkspace : IDisposable
{
    public string Root { get; } = Directory.CreateTempSubdirectory("harness-test-").FullName;
    public Workspace Ws { get; }

    public TestWorkspace() => Ws = new Workspace(Root);

    public string Write(string rel, string content)
    {
        var full = Path.Combine(Root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        return full;
    }

    public string Read(string rel) => File.ReadAllText(Path.Combine(Root, rel));

    public void Dispose()
    {
        try { Directory.Delete(Root, recursive: true); } catch (IOException) { }
    }
}

public static class ToolExt
{
    public static Task<string> Call(this ITool tool, object args) =>
        tool.InvokeAsync(JsonSerializer.SerializeToElement(args), CancellationToken.None);

    /// <summary>Invoke through the registry so ToolExceptions become "error: ..." strings, as the model sees them.</summary>
    public static Task<string> CallViaRegistry(this ITool tool, object args) =>
        new ToolRegistry().Register(tool).InvokeAsync(
            new Ollama.ToolCall { Function = new Ollama.ToolCallFunction { Name = tool.Name, Arguments = JsonSerializer.SerializeToElement(args) } },
            CancellationToken.None);
}
