using OllamaHarness.Agent;
using OllamaHarness.Ollama;
using OllamaHarness.Tools;

// Usage:
//   ollama-harness [--model M] [--host URL] [--root DIR] [--system TEXT] [--no-think] [--stats] [-p PROMPT]
// No -p => interactive REPL (/reset, /exit).

var model = Environment.GetEnvironmentVariable("OLLAMA_MODEL") ?? "qwen2.5:0.5b";
var host = Environment.GetEnvironmentVariable("OLLAMA_HOST") ?? "http://127.0.0.1:11434";
var root = Directory.GetCurrentDirectory();
string? prompt = null;
string? system =
    "You are a helpful assistant with access to tools. When the user asks about a file's contents, " +
    "call the read_file tool instead of guessing. Answer concisely.";
var showThinking = true;
var showStats = false;

for (var i = 0; i < args.Length; i++)
{
    string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} requires a value");
    switch (args[i])
    {
        case "--model" or "-m": model = Next(); break;
        case "--host": host = Next(); break;
        case "--root": root = Path.GetFullPath(Next()); break;
        case "--system": system = Next(); break;
        case "--no-system": system = null; break;
        case "--no-think": showThinking = false; break;
        case "--stats": showStats = true; break;
        case "-p" or "--prompt": prompt = Next(); break;
        case "-h" or "--help":
            Console.WriteLine("ollama-harness [--model M] [--host URL] [--root DIR] [--system TEXT|--no-system] [--no-think] [--stats] [-p PROMPT]");
            return 0;
        default:
            Console.Error.WriteLine($"unknown argument: {args[i]}");
            return 2;
    }
}

// OLLAMA_HOST may be "host:port" without scheme (ollama CLI convention).
if (!host.Contains("://")) host = "http://" + host;
if (!host.EndsWith('/')) host += "/";

// Ctrl+C cancels the in-flight turn; in the REPL a fresh token is created afterwards.
var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

using var client = new OllamaClient(new Uri(host));
var tools = new ToolRegistry().Register(new ReadFileTool(root));
var agent = new ChatAgent(client, tools, model, Console.Out)
{
    SystemPrompt = system,
    ShowThinking = showThinking,
    ShowStats = showStats,
};

async Task<bool> Turn(string input)
{
    try
    {
        await agent.RunTurnAsync(input, cts.Token);
        return true;
    }
    catch (OperationCanceledException) when (cts.IsCancellationRequested)
    {
        Console.Error.WriteLine("\n[cancelled]");
        return false;
    }
    catch (OllamaException ex)
    {
        Console.Error.WriteLine($"\n[error] {ex.Message}");
        return false;
    }
}

if (prompt is not null) return await Turn(prompt) ? 0 : 1;

Console.WriteLine($"model={model} host={host} root={root}  (/reset, /exit)");
while (true)
{
    Console.Write("> ");
    var line = Console.ReadLine();
    if (line is null || line.Trim() is "/exit" or "/quit") break;
    if (string.IsNullOrWhiteSpace(line)) continue;
    if (line.Trim() == "/reset") { agent.Reset(); Console.WriteLine("[history cleared]"); continue; }

    if (!await Turn(line) && cts.IsCancellationRequested)
    {
        cts.Dispose();
        cts = new CancellationTokenSource();
    }
}
return 0;
