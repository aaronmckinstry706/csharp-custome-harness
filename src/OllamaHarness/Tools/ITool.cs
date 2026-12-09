using System.Text.Json;
using OllamaHarness.Ollama;

namespace OllamaHarness.Tools;

public interface ITool
{
    string Name { get; }
    string Description { get; }
    /// <summary>JSON Schema for the arguments object.</summary>
    JsonElement ParametersSchema { get; }

    /// <summary>True if a successful call changes workspace files (so earlier failures may no longer fail).</summary>
    bool Mutates => false;

    /// <summary>Execute the tool. Return value is sent back to the model verbatim as the tool message content.</summary>
    Task<string> InvokeAsync(JsonElement arguments, CancellationToken ct);
}

/// <summary>Thrown by tools for expected failures; message is reported to the model so it can recover.</summary>
public sealed class ToolException(string message) : Exception(message);

public sealed class ToolRegistry
{
    private readonly Dictionary<string, ITool> _tools = new(StringComparer.Ordinal);

    public ToolRegistry Register(ITool tool)
    {
        _tools.Add(tool.Name, tool);
        return this;
    }

    public IReadOnlyList<ToolDefinition> Definitions =>
        _tools.Values.Select(t => new ToolDefinition
        {
            Function = new ToolFunctionDefinition
            {
                Name = t.Name,
                Description = t.Description,
                Parameters = t.ParametersSchema,
            },
        }).ToList();

    public bool Mutates(string name) => _tools.TryGetValue(name, out var t) && t.Mutates;

    /// <summary>Never throws (except on cancellation): errors become a string result the model can see.</summary>
    public async Task<string> InvokeAsync(ToolCall call, CancellationToken ct)
    {
        if (!_tools.TryGetValue(call.Function.Name, out var tool))
            return $"error: unknown tool '{call.Function.Name}'. Available: {string.Join(", ", _tools.Keys)}";

        try
        {
            return await tool.InvokeAsync(call.Function.Arguments, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (ToolException ex) { return $"error: {ex.Message}"; }
        catch (Exception ex) { return $"error: {ex.GetType().Name}: {ex.Message}"; }
    }
}
