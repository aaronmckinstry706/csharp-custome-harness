using System.Text;
using System.Text.Json;
using OllamaHarness.Ollama;
using OllamaHarness.Tools;

namespace OllamaHarness.Agent;

/// <summary>
/// Conversation + tool loop:
///   user msg -> stream assistant -> if tool_calls: run each, append role=tool results, re-query -> ... -> final text.
/// </summary>
public sealed class ChatAgent(OllamaClient client, ToolRegistry tools, string model, TextWriter output)
{
    private readonly List<ChatMessage> _history = [];

    public int MaxToolRounds { get; init; } = 10;
    public bool ShowThinking { get; init; } = true;
    public bool ShowStats { get; init; }
    public string? SystemPrompt { get; init; }
    public Dictionary<string, object>? ModelOptions { get; init; }

    public IReadOnlyList<ChatMessage> History => _history;

    public void Reset() => _history.Clear();

    /// <summary>Runs one user turn. On any exception, history is rolled back to its pre-turn state.</summary>
    public async Task RunTurnAsync(string userInput, CancellationToken ct)
    {
        var mark = _history.Count;
        try
        {
            await RunTurnCoreAsync(userInput, ct);
        }
        catch
        {
            _history.RemoveRange(mark, _history.Count - mark);
            throw;
        }
    }

    private async Task RunTurnCoreAsync(string userInput, CancellationToken ct)
    {
        if (_history.Count == 0 && SystemPrompt is not null) _history.Add(ChatMessage.System(SystemPrompt));
        _history.Add(ChatMessage.User(userInput));

        for (var round = 0; ; round++)
        {
            var assistant = await StreamAssistantAsync(ct);
            _history.Add(assistant);

            if (assistant.ToolCalls is not { Count: > 0 } calls) return;

            if (round >= MaxToolRounds)
            {
                WriteDim($"[tool round limit ({MaxToolRounds}) reached; stopping]\n");
                return;
            }

            foreach (var call in calls)
            {
                WriteDim($"[tool] {call.Function.Name}({call.Function.Arguments.GetRawText()})\n");
                var result = await tools.InvokeAsync(call, ct);
                WriteDim($"[tool] -> {Preview(result)}\n");
                _history.Add(ChatMessage.Tool(call.Function.Name, result));
            }
        }
    }

    /// <summary>Streams one assistant response to output; returns the accumulated message.</summary>
    private async Task<ChatMessage> StreamAssistantAsync(CancellationToken ct)
    {
        var request = new ChatRequest
        {
            Model = model,
            Messages = _history,
            Tools = tools.Definitions,
            Stream = true,
            Options = ModelOptions,
        };

        var content = new StringBuilder();
        var thinking = new StringBuilder();
        var toolCalls = new List<ToolCall>();
        var inThinking = false;
        ChatChunk? last = null;

        await foreach (var chunk in client.ChatStreamAsync(request, ct))
        {
            last = chunk;
            var msg = chunk.Message;
            if (msg is null) continue;

            if (!string.IsNullOrEmpty(msg.Thinking))
            {
                thinking.Append(msg.Thinking);
                if (ShowThinking)
                {
                    if (!inThinking) { WriteDim("[thinking] "); inThinking = true; }
                    WriteDim(msg.Thinking);
                }
            }

            if (!string.IsNullOrEmpty(msg.Content))
            {
                if (inThinking) { output.WriteLine(); inThinking = false; }
                content.Append(msg.Content);
                output.Write(msg.Content);
                await output.FlushAsync(ct);
            }

            // Tool calls may arrive in any chunk (usually one complete call per chunk); accumulate.
            if (msg.ToolCalls is { Count: > 0 }) toolCalls.AddRange(msg.ToolCalls);
        }

        if (inThinking || content.Length > 0) output.WriteLine();

        if (ShowStats && last is { Done: true })
        {
            var tps = last.EvalDuration is > 0 ? last.EvalCount / (last.EvalDuration / 1e9) : null;
            WriteDim($"[stats] prompt={last.PromptEvalCount} eval={last.EvalCount} tok/s={tps:F1} reason={last.DoneReason}\n");
        }

        return new ChatMessage
        {
            Role = "assistant",
            Content = content.ToString(),
            Thinking = thinking.Length > 0 ? thinking.ToString() : null,
            ToolCalls = toolCalls.Count > 0 ? toolCalls : null,
        };
    }

    private void WriteDim(string s)
    {
        if (ReferenceEquals(output, Console.Out) && !Console.IsOutputRedirected)
        {
            var prev = Console.ForegroundColor;
            Console.ForegroundColor = ConsoleColor.DarkGray;
            output.Write(s);
            Console.ForegroundColor = prev;
        }
        else output.Write(s);
    }

    private static string Preview(string s)
    {
        var oneLine = s.ReplaceLineEndings(" ⏎ ");
        return oneLine.Length <= 120 ? oneLine : $"{oneLine[..120]}… ({s.Length} chars)";
    }
}
