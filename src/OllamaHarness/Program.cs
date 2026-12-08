using OllamaHarness.Agent;
using OllamaHarness.Ollama;
using OllamaHarness.Tools;

// Usage:
//   ollama-harness [--model M] [--host URL] [--root DIR] [--system TEXT|--no-system] [--no-think] [--stats]
//                  [--num-ctx N] [--keep-tool-results N] [--no-build] [-p PROMPT]
// No -p => interactive REPL (/reset, /exit).

var model = Environment.GetEnvironmentVariable("OLLAMA_MODEL") ?? "qwen2.5:0.5b";
var host = Environment.GetEnvironmentVariable("OLLAMA_HOST") ?? "http://127.0.0.1:11434";
var root = Directory.GetCurrentDirectory();
string? prompt = null;
string? system =
    "You are a coding assistant working in a C# repository. Use tools instead of guessing. " +
    "Find code with search or list_files, view a file's structure with outline, read one member with read_symbol, " +
    "and read_file only for small files or line ranges. Edit with replace: old_text must be copied exactly " +
    "from read_symbol or read_file output (never invented); keep it to the few lines that change. " +
    "If a tool returns an error, read it and retry with corrected arguments. " +
    "After editing code, run build and fix any errors. Answer concisely.";
var showThinking = true;
var showStats = false;
var numCtx = 8192;
var keepToolResults = 3;
var enableBuild = true;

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
        case "--num-ctx": numCtx = int.Parse(Next()); break;
        case "--keep-tool-results": keepToolResults = int.Parse(Next()); break;
        case "--no-build": enableBuild = false; break;
        case "-p" or "--prompt": prompt = Next(); break;
        case "-h" or "--help":
            Console.WriteLine("ollama-harness [--model M] [--host URL] [--root DIR] [--system TEXT|--no-system] [--no-think] [--stats]\n" +
                              "               [--num-ctx N (8192)] [--keep-tool-results N (3)] [--no-build] [-p PROMPT]");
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
var ws = new Workspace(root);
var tools = new ToolRegistry()
    .Register(new ListFilesTool(ws))
    .Register(new SearchTool(ws))
    .Register(new OutlineTool(ws))
    .Register(new ReadSymbolTool(ws))
    .Register(new ReadFileTool(ws))
    .Register(new ReplaceTool(ws));
if (enableBuild) tools.Register(new BuildTool(ws)); // runs MSBuild from the workspace = code execution
var agent = new ChatAgent(client, tools, model, Console.Out)
{
    SystemPrompt = system,
    ShowThinking = showThinking,
    ShowStats = showStats,
    NumCtx = numCtx,
    KeepRecentToolResults = keepToolResults,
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

Console.WriteLine($"model={model} host={host} root={root} num_ctx={numCtx}  (/reset, /exit)");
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
