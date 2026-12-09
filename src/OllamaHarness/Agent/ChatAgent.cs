using System.Text;
using System.Text.Json;
using OllamaHarness.Ollama;
using OllamaHarness.Tools;

namespace OllamaHarness.Agent;

/// <summary>
/// Conversation + tool loop:
///   user msg -> stream assistant -> if tool_calls: run each, append role=tool results, re-query -> ... -> final text.
///
/// Context management: num_ctx is sent explicitly (Ollama otherwise uses a small default and silently drops the
/// oldest tokens: system prompt and tool schemas go first). When the estimated prompt passes
/// ElideThreshold * NumCtx, all but the KeepRecentToolResults newest tool results are replaced by one-line stubs.
/// Elision happens in one batch per crossing because editing early history invalidates Ollama's prefix (KV) cache.
/// </summary>
public sealed class ChatAgent(OllamaClient client, ToolRegistry tools, string model, TextWriter output)
{
    private readonly List<ChatMessage> _history = [];

    // Exact token count reported by Ollama for _history[0.._countedUpTo) (prompt_eval_count includes cached tokens).
    private int? _countedTokens;
    private int _countedUpTo;

    public int MaxToolRounds { get; init; } = 10;
    /// <summary>Stop the turn after this many blocked repeats of identical failing calls.</summary>
    public int MaxBlockedRepeats { get; init; } = 3;
    public bool ShowThinking { get; init; } = true;
    public bool ShowStats { get; init; }
    public string? SystemPrompt { get; init; }
    /// <summary>Extra Ollama options (temperature, ...). num_ctx is set from NumCtx.</summary>
    public Dictionary<string, object>? ModelOptions { get; init; }

    public int NumCtx { get; init; } = 8192;
    public double ElideThreshold { get; init; } = 0.7;
    public int KeepRecentToolResults { get; init; } = 3;

    public IReadOnlyList<ChatMessage> History => _history;

    public void Reset()
    {
        _history.Clear();
        _countedTokens = null;
        _countedUpTo = 0;
    }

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
            (_countedTokens, _countedUpTo) = (null, 0); // fall back to the char estimate
            throw;
        }
    }

    private async Task RunTurnCoreAsync(string userInput, CancellationToken ct)
    {
        if (_history.Count == 0 && SystemPrompt is not null) _history.Add(ChatMessage.System(SystemPrompt));
        _history.Add(ChatMessage.User(userInput));

        // Identical failing calls (name + canonical args) -> times failed this turn. Cleared when a mutating tool
        // (replace) succeeds, since the same call may then behave differently (e.g. build after an edit).
        var failed = new Dictionary<string, int>(StringComparer.Ordinal);
        var blocked = 0;

        for (var round = 0; ; round++)
        {
            ManageContext();
            var assistant = await StreamAssistantAsync(ct);
            _history.Add(assistant);
            _countedUpTo = _history.Count; // counts from the final chunk cover prompt + this response

            if (assistant.ToolCalls is not { Count: > 0 } calls) return;

            if (round >= MaxToolRounds)
            {
                WriteDim($"[tool round limit ({MaxToolRounds}) reached; stopping]\n");
                // Answer every call anyway: an assistant tool call without a result breaks the next turn's history.
                foreach (var call in calls)
                    _history.Add(ChatMessage.Tool(call.Function.Name, $"error: not run; the tool round limit ({MaxToolRounds}) was reached"));
                return;
            }

            foreach (var call in calls)
            {
                var argsJson = call.Function.Arguments.ValueKind == JsonValueKind.Undefined ? "{}" : call.Function.Arguments.GetRawText();
                WriteDim($"[tool] {call.Function.Name}({argsJson})\n");

                string result;
                var key = call.Function.Name + " " + CanonicalJson(call.Function.Arguments);
                if (failed.TryGetValue(key, out var times))
                {
                    // Nothing changed since it failed, so running it again would fail the same way.
                    failed[key] = times + 1;
                    blocked++;
                    result = $"error: this exact call already failed {times} time(s) in this turn and nothing has changed since, " +
                             "so it was not run again. Change the arguments, use a different tool, or answer with what you have.";
                }
                else
                {
                    result = await tools.InvokeAsync(call, ct);
                    if (result.StartsWith("error", StringComparison.Ordinal)) failed[key] = 1;
                    else if (tools.Mutates(call.Function.Name)) failed.Clear();
                }
                WriteDim($"[tool] -> {Preview(result)}\n");
                var stub = $"[elided to save context: {call.Function.Name}({Truncate(argsJson, 150)}) returned {result.Length} chars; call again if needed]";
                _history.Add(ChatMessage.Tool(call.Function.Name, result, result.Length > stub.Length ? stub : null));
            }

            if (blocked >= MaxBlockedRepeats)
            {
                WriteDim($"[stopping turn: the model repeated failing tool calls {blocked} times]\n");
                return;
            }
        }
    }

    /// <summary>JSON with object keys sorted recursively, so argument order doesn't defeat repeat detection.</summary>
    internal static string CanonicalJson(JsonElement e)
    {
        if (e.ValueKind == JsonValueKind.Undefined) return "{}";
        var sb = new StringBuilder();
        Write(e);
        return sb.ToString();

        void Write(JsonElement v)
        {
            switch (v.ValueKind)
            {
                case JsonValueKind.Object:
                    sb.Append('{');
                    var first = true;
                    foreach (var p in v.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        sb.Append(JsonSerializer.Serialize(p.Name)).Append(':');
                        Write(p.Value);
                    }
                    sb.Append('}');
                    break;
                case JsonValueKind.Array:
                    sb.Append('[');
                    var i = 0;
                    foreach (var item in v.EnumerateArray())
                    {
                        if (i++ > 0) sb.Append(',');
                        Write(item);
                    }
                    sb.Append(']');
                    break;
                default:
                    sb.Append(v.GetRawText());
                    break;
            }
        }
    }

    // ---- context management ----

    /// <summary>Estimated prompt tokens for the next request: exact count where known + ~4 chars/token for the rest.</summary>
    public int EstimateTokens()
    {
        var from = _countedTokens is null ? 0 : _countedUpTo;
        var chars = 0;
        for (var i = from; i < _history.Count; i++) chars += MessageChars(_history[i]);
        if (_countedTokens is null) chars += ToolSchemaChars();
        return (_countedTokens ?? 0) + chars / 4 + (_history.Count - from) * 4; // +4/msg for role/template tokens
    }

    private void ManageContext()
    {
        var est = EstimateTokens();
        if (est <= ElideThreshold * NumCtx) return;

        var elided = ElideOldToolResults();
        if (elided > 0)
        {
            var after = EstimateTokens();
            WriteDim($"[context ~{est}/{NumCtx} tokens: elided {elided} old tool result(s) -> ~{after}]\n");
            est = after;
        }
        if (est > 0.9 * NumCtx)
            WriteDim($"[warning: context ~{est}/{NumCtx} tokens; Ollama will drop the oldest tokens. Use /reset or raise --num-ctx]\n");
    }

    /// <summary>Replace all but the newest KeepRecentToolResults tool results with their stubs. Returns count elided.</summary>
    public int ElideOldToolResults()
    {
        var toolIdx = Enumerable.Range(0, _history.Count).Where(i => _history[i].Role == "tool").ToList();
        var elided = 0;
        foreach (var i in toolIdx.Take(Math.Max(0, toolIdx.Count - KeepRecentToolResults)))
        {
            var m = _history[i];
            if (m.ElidedForm is null) continue;
            _history[i] = ChatMessage.Tool(m.ToolName!, m.ElidedForm);
            elided++;
            if (i < _countedUpTo) _countedTokens = null; // exact count no longer valid; fall back to estimate
        }
        return elided;
    }

    private static int MessageChars(ChatMessage m) =>
        m.Content.Length + (m.Thinking?.Length ?? 0) +
        (m.ToolCalls?.Sum(c => c.Function.Name.Length + (c.Function.Arguments.ValueKind == JsonValueKind.Undefined ? 0 : c.Function.Arguments.GetRawText().Length)) ?? 0);

    private int? _schemaChars;
    private int ToolSchemaChars() =>
        _schemaChars ??= JsonSerializer.Serialize(tools.Definitions, OllamaJson.Options).Length;

    // ---- streaming ----

    /// <summary>Streams one assistant response to output; returns the accumulated message.</summary>
    private async Task<ChatMessage> StreamAssistantAsync(CancellationToken ct)
    {
        var options = new Dictionary<string, object>(ModelOptions ?? []) { ["num_ctx"] = NumCtx };
        var request = new ChatRequest
        {
            Model = model,
            Messages = _history,
            Tools = tools.Definitions,
            Stream = true,
            Options = options,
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

        if (last is { Done: true, PromptEvalCount: { } p })
            _countedTokens = p + (last.EvalCount ?? 0);
        else
            _countedTokens = null;

        if (ShowStats && last is { Done: true })
        {
            var tps = last.EvalDuration is > 0 ? last.EvalCount / (last.EvalDuration / 1e9) : null;
            WriteDim($"[stats] ctx={_countedTokens}/{NumCtx} prompt={last.PromptEvalCount} eval={last.EvalCount} tok/s={tps:F1} reason={last.DoneReason}\n");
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

    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n] + "…";

    private static string Preview(string s) => Truncate(s.ReplaceLineEndings(" ⏎ "), 120);
}
