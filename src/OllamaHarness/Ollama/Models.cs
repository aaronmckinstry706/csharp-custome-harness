using System.Text.Json;
using System.Text.Json.Serialization;

namespace OllamaHarness.Ollama;

// Wire types for POST /api/chat. Property names map to snake_case via OllamaJson.Options.

public sealed class ChatRequest
{
    public required string Model { get; init; }
    public required IReadOnlyList<ChatMessage> Messages { get; init; }
    public IReadOnlyList<ToolDefinition>? Tools { get; init; }
    public bool Stream { get; init; } = true;
    /// <summary>Ollama "options" (temperature, num_ctx, ...). Passed through verbatim.</summary>
    public Dictionary<string, object>? Options { get; init; }
    public string? KeepAlive { get; init; }
}

public sealed class ChatMessage
{
    /// <summary>system | user | assistant | tool</summary>
    public required string Role { get; init; }
    public string Content { get; init; } = "";
    public string? Thinking { get; init; }
    public List<ToolCall>? ToolCalls { get; init; }
    /// <summary>Set on role=tool messages: name of the tool whose result this is.</summary>
    public string? ToolName { get; init; }

    /// <summary>
    /// Harness-only (never serialized): short stand-in for this message's content, used when old tool
    /// results are elided to save context. Null = not elidable (or already elided).
    /// </summary>
    [JsonIgnore]
    public string? ElidedForm { get; init; }

    public static ChatMessage System(string content) => new() { Role = "system", Content = content };
    public static ChatMessage User(string content) => new() { Role = "user", Content = content };
    public static ChatMessage Tool(string name, string content, string? elidedForm = null) =>
        new() { Role = "tool", ToolName = name, Content = content, ElidedForm = elidedForm };
}

public sealed class ToolCall
{
    public required ToolCallFunction Function { get; init; }
}

public sealed class ToolCallFunction
{
    public required string Name { get; init; }
    /// <summary>Ollama sends arguments as a JSON object (not a string, unlike OpenAI).</summary>
    public JsonElement Arguments { get; init; }
    public int? Index { get; init; }
}

public sealed class ToolDefinition
{
    public string Type { get; init; } = "function";
    public required ToolFunctionDefinition Function { get; init; }
}

public sealed class ToolFunctionDefinition
{
    public required string Name { get; init; }
    public required string Description { get; init; }
    /// <summary>JSON Schema object describing the arguments.</summary>
    public required JsonElement Parameters { get; init; }
}

/// <summary>One NDJSON line of a streamed /api/chat response.</summary>
public sealed class ChatChunk
{
    public string? Model { get; init; }
    public ChatMessage? Message { get; init; }
    public bool Done { get; init; }
    public string? DoneReason { get; init; }
    public string? Error { get; init; }

    // Final-chunk stats (nanoseconds / token counts).
    public long? TotalDuration { get; init; }
    public long? LoadDuration { get; init; }
    public int? PromptEvalCount { get; init; }
    public long? PromptEvalDuration { get; init; }
    public int? EvalCount { get; init; }
    public long? EvalDuration { get; init; }
}

public static class OllamaJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}
