# Ollama C# harness

C# (.NET 10) agent harness for Ollama `/api/chat`: streams tokens to the console and runs a tool-call loop.
It is tuned for small local models: tools return coordinates and short snippets instead of whole files, and the
harness manages the context window.

## Layout
```
src/OllamaHarness/
  Ollama/Models.cs         wire types (snake_case JSON)
  Ollama/OllamaClient.cs   POST /api/chat, stream=true, NDJSON -> IAsyncEnumerable<ChatChunk>
  Agent/ChatAgent.cs       history + tool loop + context management (num_ctx, elision)
  Tools/Workspace.cs       sandbox root: path resolution, ignored dirs, globs, BOM/CRLF-preserving IO
  Tools/ToolArgs.cs        lenient arg parsing (numbers/bools sent as strings, nulls)
  Tools/*Tool.cs           tools below
  Program.cs               CLI / REPL
tests/OllamaHarness.Tests/ xUnit: every tool, plus the agent loop against a fake Ollama server
```

## Tools
| Tool | Args | Returns |
|---|---|---|
| `list_files` | `path=".", recursive=false, glob?, max_results=100` | dirs end with `/`; recursive = root-relative file paths |
| `search` | `pattern, path=".", glob?, ignore_case=false, max_results=20` | `path:line: text` (an invalid regex is searched as literal text) |
| `outline` | `path` (.cs) | `start-end kind signature`, nested types indented, no bodies (Roslyn syntax tree) |
| `read_symbol` | `path, name` (`Run`, `Agent.Run`, `Run@42`) | source of the matching declaration(s), without line numbers |
| `read_file` | `path, start_line?, max_lines?` | line-numbered text, capped at 64 KB |
| `replace` | `path, old_text, new_text` | `old_text` must match exactly once (see below); returns the edited region |
| `build` | `project?` | `dotnet build` errors/warnings as `path:line:col: error CODE: msg`, de-duplicated, capped at 10/5 |

`replace` fallbacks for small models:
- Line-number prefixes copied from `read_file` output are stripped.
- With 0 exact matches, it retries ignoring indentation and whitespace runs; the match must be unique, and `new_text` is re-indented to fit.
- If that fails, the error shows the closest lines.
- With more than 1 match, the error lists the line numbers.

CRLF line endings and the BOM are preserved.

Skipped by all file tools: `.git bin obj node_modules packages .vs .idea .vscode TestResults` (.gitignore is not parsed).
A rooted path outside the root (e.g. `/src/A.cs`) is read as root-relative. `..` escapes and symlink escapes are refused.

**Security:** `build` runs MSBuild from the workspace, and `replace` can edit `.csproj` files, so together they amount to arbitrary code execution inside the workspace. Disable `build` with `--no-build`.

## Context management
- `num_ctx` is sent on every request (default 8192). Without it, Ollama uses its default context size and silently drops the oldest tokens (system prompt and tool schemas first).
- Context size is estimated as the exact `prompt_eval_count + eval_count` from the last response, plus about 4 chars/token for messages added since.
- When the estimate passes 70% of `num_ctx`, every tool result except the newest N (default 3) is replaced by a stub like
  `[elided to save context: read_file({"path":"x"}) returned 2345 chars; call again if needed]`.
  This happens in one batch, because editing early history invalidates Ollama's prompt cache.
- Above 90% after elision, the harness prints a warning.

## Run
```bash
ollama pull qwen2.5:3b
dotnet run --project src/OllamaHarness -- -p "Fix the bug in Calc.Add and build"
dotnet run --project src/OllamaHarness            # REPL: /reset, /exit; Ctrl+C cancels the turn
dotnet test
```
Flags: `--model M` (env `OLLAMA_MODEL`, default `qwen2.5:0.5b`), `--host URL` (env `OLLAMA_HOST`), `--root DIR`,
`--num-ctx N`, `--keep-tool-results N`, `--no-build`, `--system TEXT` / `--no-system`, `--no-think`, `--stats`, `-p PROMPT`.

## Adding a tool
Implement `ITool`: a name, a one-line description, a JSON-schema `ParametersSchema`, and `InvokeAsync(JsonElement args, ct)`.
Use `ToolArgs` for lenient argument parsing and `Workspace` for paths. Throw `ToolException` for expected failures; the message is sent back to the model.
