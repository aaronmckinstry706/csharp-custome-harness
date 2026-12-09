using OllamaHarness.Agent;
using OllamaHarness.Ollama;
using OllamaHarness.Semantic;
using OllamaHarness.Tools;

// Usage:
//   ollama-harness [--model M] [--host URL] [--root DIR] [--system TEXT|--no-system] [--no-think] [--stats]
//                  [--num-ctx N] [--keep-tool-results N] [--no-build] [--no-nav] [-p PROMPT]
// No -p => interactive REPL (/reset, /exit).

var model = Environment.GetEnvironmentVariable("OLLAMA_MODEL") ?? "qwen2.5:0.5b";
var host = Environment.GetEnvironmentVariable("OLLAMA_HOST") ?? "http://127.0.0.1:11434";
var root = Directory.GetCurrentDirectory();
string? prompt = null;
var directCalls = new List<(string Tool, string Json)>();
string? system =
    "You are a coding assistant working in a C# repository. Use tools instead of guessing. " +
    "Find code with search, find_symbol or list_files; view a file's structure with outline; read one member with read_symbol; " +
    "read_file only for small files or line ranges. To trace code, use call_hierarchy (callers, callees, implementations, " +
    "base, references) and expand results by passing their #id; search results show [in Type.Member], which can be passed as the symbol. " +
    "Edit with replace: old_text must be copied exactly " +
    "from read_symbol or read_file output (never invented); keep it to the few lines that change. " +
    "If a tool returns an error, read it and retry with corrected arguments. " +
    "After editing code, run build and fix any errors. Answer concisely.";
var showThinking = true;
var showStats = false;
var numCtx = 8192;
var keepToolResults = 3;
var enableBuild = true;
var enableNav = true;

for (var i = 0; i < args.Length; i++)
{
    var flag = args[i];
    string? Next() => i + 1 < args.Length ? args[++i] : null;
    int? NextInt(int min) => int.TryParse(Next(), out var n) && n >= min ? n : null;
    switch (args[i])
    {
        case "--model" or "-m": model = Next() ?? Usage<string>($"{flag} requires a value"); break;
        case "--host": host = Next() ?? Usage<string>($"{flag} requires a value"); break;
        case "--root": root = Path.GetFullPath(Next() ?? Usage<string>($"{flag} requires a value")); break;
        case "--system": system = Next() ?? Usage<string>($"{flag} requires a value"); break;
        case "--no-system": system = null; break;
        case "--no-think": showThinking = false; break;
        case "--stats": showStats = true; break;
        case "--num-ctx": numCtx = NextInt(min: 256) ?? Usage<int>($"{flag} requires an integer >= 256"); break;
        case "--keep-tool-results": keepToolResults = NextInt(min: 0) ?? Usage<int>($"{flag} requires an integer >= 0"); break;
        case "--no-build": enableBuild = false; break;
        case "--no-nav": enableNav = false; break;
        case "-p" or "--prompt": prompt = Next() ?? Usage<string>($"{flag} requires a value"); break;
        case "--call":
            directCalls.Add((Next() ?? Usage<string>("--call requires TOOL and JSON"), Next() ?? Usage<string>("--call requires TOOL and JSON")));
            break;
        case "-h" or "--help":
            Console.WriteLine("ollama-harness [--model M] [--host URL] [--root DIR] [--system TEXT|--no-system] [--no-think] [--stats]\n" +
                              "               [--num-ctx N (8192)] [--keep-tool-results N (3)] [--no-build] [--no-nav] [-p PROMPT]\n" +
                              "--no-build also stops MSBuild project loading (navigation falls back to an ad-hoc compilation).\n" +
                              "--no-nav drops find_symbol/symbol_at/call_hierarchy (fewer tool schemas for very small models).\n" +
                              "--call TOOL JSON runs a tool directly without a model (repeatable), e.g. --call find_symbol '{\"query\":\"Run\"}'");
            return 0;
        default:
            Usage<string>($"unknown argument: {flag}");
            break;
    }
}
if (!Directory.Exists(root)) Usage<string>($"--root directory not found: {root}");

static T Usage<T>(string message)
{
    Console.Error.WriteLine($"{message} (see --help)");
    Environment.Exit(2);
    return default!;
}

// OLLAMA_HOST may be "host:port" without scheme (ollama CLI convention).
if (!host.Contains("://")) host = "http://" + host;
if (!host.EndsWith('/')) host += "/";

// Ctrl+C cancels the running turn (or --call); with nothing running it exits as usual.
CancellationTokenSource? running = null;
Console.CancelKeyPress += (_, e) =>
{
    if (running is { } r) { e.Cancel = true; r.Cancel(); }
};

using var client = new OllamaClient(new Uri(host));
var ws = new Workspace(root);
// MSBuild project loading and `build` both execute MSBuild logic from the workspace; --no-build disables both.
using var codeIndex = enableNav ? new CodeIndex(ws, useMsBuild: enableBuild, allowRestore: enableBuild) : null;
var tools = new ToolRegistry()
    .Register(new ListFilesTool(ws))
    .Register(new SearchTool(ws))
    .Register(new OutlineTool(ws))
    .Register(new ReadSymbolTool(ws, codeIndex))
    .Register(new ReadFileTool(ws))
    .Register(new ReplaceTool(ws));
if (enableBuild) tools.Register(new BuildTool(ws));
if (codeIndex is not null)
{
    tools.Register(new FindSymbolTool(codeIndex))
         .Register(new SymbolAtTool(codeIndex))
         .Register(new CallHierarchyTool(codeIndex));
    codeIndex.StartWarmup(); // load the solution while the user types / the model thinks
}
if (directCalls.Count > 0)
{
    using var callCts = running = new CancellationTokenSource();
    var failed = false;
    foreach (var (tool, json) in directCalls)
    {
        System.Text.Json.JsonElement callArgs;
        try { callArgs = System.Text.Json.JsonDocument.Parse(json).RootElement.Clone(); }
        catch (System.Text.Json.JsonException ex)
        {
            Console.Error.WriteLine($"$ {tool} {json}\ninvalid JSON: {ex.Message}");
            failed = true;
            continue;
        }
        var call = new ToolCall { Function = new ToolCallFunction { Name = tool, Arguments = callArgs } };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = await tools.InvokeAsync(call, callCts.Token);
        Console.WriteLine($"$ {tool} {json}   ({sw.ElapsedMilliseconds} ms, {result.Length} chars)\n{result}");
    }
    return failed ? 2 : 0;
}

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
    // A fresh token per turn: a Ctrl+C at the prompt or after a cancelled turn can't leak into the next one.
    using var turnCts = running = new CancellationTokenSource();
    try
    {
        await agent.RunTurnAsync(input, turnCts.Token);
        return true;
    }
    catch (OperationCanceledException) when (turnCts.IsCancellationRequested)
    {
        Console.Error.WriteLine("\n[cancelled]");
        return false;
    }
    catch (OllamaException ex)
    {
        Console.Error.WriteLine($"\n[error] {ex.Message}");
        return false;
    }
    finally { running = null; }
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

    await Turn(line);
}
return 0;
