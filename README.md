# Ollama C# harness

Minimal C# (.NET 10, zero NuGet deps) agent harness for Ollama `/api/chat`: streams tokens to the console, runs a tool-call loop.

## Layout
```
src/OllamaHarness/
  Ollama/Models.cs        wire types (snake_case JSON)
  Ollama/OllamaClient.cs  POST /api/chat, stream=true, NDJSON -> IAsyncEnumerable<ChatChunk>
  Tools/ITool.cs          ITool + ToolRegistry (errors returned to model as "error: ...")
  Tools/ReadFileTool.cs   read_file(path, start_line?, max_lines?) sandboxed to --root
  Agent/ChatAgent.cs      history + loop: stream -> tool_calls? -> run -> role=tool msgs -> repeat
  Program.cs              CLI / REPL
```

## Run
```bash
ollama pull qwen2.5:0.5b            # any tool-capable model works
dotnet run --project src/OllamaHarness -- -p "What does README.md say?"
dotnet run --project src/OllamaHarness                       # REPL: /reset, /exit; Ctrl+C cancels turn
```
Flags: `--model M` (env `OLLAMA_MODEL`, default `qwen2.5:0.5b`), `--host URL` (env `OLLAMA_HOST`, default `http://127.0.0.1:11434`),
`--root DIR` (read_file sandbox, default cwd), `--system TEXT` / `--no-system`, `--no-think`, `--stats`.

## Adding a tool
Implement `ITool` (name, description, JSON-schema `ParametersSchema`, `InvokeAsync(JsonElement args, ct)`), then `registry.Register(new MyTool())`.
Throw `ToolException` for expected failures; message goes back to the model.
