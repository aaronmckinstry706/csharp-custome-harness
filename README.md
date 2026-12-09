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
  Semantic/CodeIndex.cs    Roslyn solution (MSBuildWorkspace, ad-hoc fallback), kept in sync with disk
  Semantic/Symbols.cs      #id table, symbol display/normalization, symbol-spec resolution
  Semantic/Navigator.cs    callers / callees / implementations / base / references
  Semantic/NavigationTools.cs  find_symbol, symbol_at, call_hierarchy (+ tree rendering)
  Tools/Workspace.cs       sandbox root: path resolution, ignored dirs, globs, BOM/CRLF-preserving IO
  Tools/ToolArgs.cs        lenient arg parsing (numbers/bools sent as strings, nulls)
  Tools/*Tool.cs           tools below
  Program.cs               CLI / REPL
tests/OllamaHarness.Tests/ xUnit: every tool, plus the agent loop against a fake Ollama server
```

## Tools
| Tool | Args | Returns |
|---|---|---|
| `list_files` | `path=".", recursive=false, glob?, max_results=100` | dirs end with `/`; recursive = root-relative file paths; a glob with a `/` (`src/**/*.cs`) recurses |
| `search` | `pattern, path=".", glob?, ignore_case=false, max_results=20` | `path:line: text  [in Type.Member]` (the `[in …]` part is C# only, from the syntax tree; an invalid regex is searched as literal text) |
| `outline` | `path` (.cs) | `start-end kind signature`, nested types indented, no bodies (Roslyn syntax tree); functions among top-level statements are listed under them |
| `read_symbol` | `name` (`#12`, `Run`, `Agent.Run`, `Run@42`, or any name as results print it), `path` (optional for a `#id` or, with navigation on, a name unique in the project) | source of the matching declaration(s), without line numbers |
| `read_file` | `path, start_line?, max_lines?` | line-numbered text, capped at 64 KB (a single longer line is cut) |
| `replace` | `path, old_text, new_text` | `old_text` must match exactly once (see below); returns the edited region |
| `find_symbol` | `query` (`Calc`, `Calc.Add`, partial names), `kind?`, `max_results=20` | `#id kind Type.Member(params)  path:line`, exact matches first |
| `symbol_at` | `path, line, col?` | symbols declared/used on that line, with #ids, plus `[in #id enclosing member]` |
| `call_hierarchy` | `symbol, direction=callers, depth=1 (max 3), include_external=false, path?, offset=0, max_results=20` | one level of the tree per call; expand a node by passing its `#id` (see below) |
| `build` | `project?` | `dotnet build` errors/warnings as `path:line:col: error CODE: msg`, de-duplicated, capped at 10/5. Without a project at the root it builds the only project below it, or lists the candidates |

`replace` fallbacks for small models:
- Line-number prefixes copied from `read_file` output are stripped, but only when the text as given isn't in the file (tab-separated data looks the same).
- With 0 exact matches, it retries ignoring indentation and whitespace runs; the match must be unique, and `new_text` is re-indented to fit.
- If that fails, the error shows the closest lines.
- With more than 1 match, the error lists the line numbers.

CRLF line endings and the BOM are preserved; only CRLF/LF count as line breaks (form feeds, U+2028 etc. are kept as-is). Files that aren't valid UTF-8 are not edited.

### Call hierarchy
Like Visual Studio's Call Hierarchy window, but you expand it by passing an id: each result line has a `#id`, and calling
`call_hierarchy` again with that id expands the node. Only the new level enters the context, and old levels get elided like any other tool result.
`symbol` accepts `#12`, `Type.Member` (`Name@line` / `path` to disambiguate; a parameter list picks an overload), or `path.cs:line[:col]`.
Names round-trip as results print them: `IRepo<T>.Get(int)`, `Counter.this[int]`, `Money.operator -(Money)`, `Money.implicit operator decimal`, `Primary.Primary(int)`, `Explicit.IDisposable.Dispose()`.
Source-generated code (no file on disk) is treated like external code. Local functions are folded into their containing member, so a function among top-level statements is reached via `Program.<top-level statements>`.
An ambiguous name is an error that lists candidate ids.

| direction (aliases) | meaning |
|---|---|
| `callers` (incoming, called_by) | members that call it, with call-site lines; calls through an interface/base declaration are marked `(via IShape.Area())`; for a class/struct, callers of its constructors |
| `callees` (outgoing, calls) | what its body calls: methods, constructors, non-auto properties, events, user-defined operators/conversions, method groups. Lambdas/local functions count as the enclosing member. Virtual/interface calls show `(dispatches to Circle.Area(), Square.Area())`. Calls that don't compile are listed as `unresolved`. |
| `implementations` (overrides, derived, implementers) | direct implementers / overriders / derived types (depth>1 walks further down) |
| `base` (overridden, implements, bases) | what it overrides / implements; for a type, its base type and interfaces |
| `references` (refs, usages) | flat list `path:line: text  [in #id member]`, paged; does not cascade to overrides |

```
callees of #1 method Report.Render()  Report.cs:15
  #2 prop IShape.Name  Shapes.cs:6  (dispatches to ShapeBase.Name, Square.Name)
  #3 method Helper.Format(double)  Report.cs:32
  #4 method IShape.Area()  Shapes.cs:5  (dispatches to Circle.Area(), Square.Area(), BigSquare.Area())
  #6 operator Money.implicit operator Money(decimal)  Shapes.cs:40
  [4 external hidden: Enumerable.ToList, Enumerable.Select, string.Join, Func<TResult>.Invoke; include_external=true to show]
```
Output limits: external (framework/NuGet) symbols are hidden by default; auto-properties are omitted from callees; nested levels show at most 10 children each;
the whole tree is capped at about 80 lines; results are in a fixed order (sorted by location) so repeated calls produce identical text and Ollama's prompt cache stays valid.

**Code index:** loaded on first use; the CLI also starts loading it in the background at startup.
- With a `.sln`/`.slnx` at the root (else every `.csproj` under it), the projects are loaded with MSBuild (`MSBuildWorkspace`), so NuGet references, project references, generated code and multi-targeting are handled. `dotnet restore` runs first if `obj/project.assets.json` is missing.
- Otherwise, or if the MSBuild load fails, it falls back to an ad-hoc compilation: all `.cs` files plus the framework assemblies and the SDK's implicit usings. Calls into NuGet packages then don't resolve.
- Keeping it current: before every call it checks file timestamps. An edited `.cs` file is updated in place (`WithDocumentText`). An added or removed `.cs` file, or a changed project/props file, triggers a full reload.
- `#ids` map to `DocumentationCommentId`s (signatures), so they survive both edits and reloads.
- The first tool result after a (re)load starts with a `[code index: …]` note saying which mode was used.

Measured on a generated 67k-line, 400-file project: load 1.4 s (MSBuild) or 0.3 s (ad-hoc), plus ~2–3 s for the first compilation; after that 20–150 ms per query
(150 ms includes the file-timestamp check after an edit); ~250–300 MB peak memory.

Skipped by all file tools: `.git bin obj node_modules packages .vs .idea .vscode TestResults` (.gitignore is not parsed).
A rooted path outside the root (e.g. `/src/A.cs`) is read as root-relative. `..` escapes are refused, and so is any path that leads outside the root through a symlink anywhere along it (the file or a parent directory); such symlinked files are also skipped by `search`/`list_files`.

**Security:** `build` and MSBuild project loading both run MSBuild logic from the workspace, and `replace` can edit `.csproj` files, so together they amount to arbitrary code execution inside the workspace.
`--no-build` disables both (navigation then uses the ad-hoc compilation). `--no-nav` removes the three navigation tools (10 → 7 tool schemas, for very small models).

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
dotnet run --project src/OllamaHarness            # REPL: /reset, /exit; Ctrl+C cancels the running turn, or exits at the prompt
dotnet test
```
Flags: `--model M` (env `OLLAMA_MODEL`, default `qwen2.5:0.5b`), `--host URL` (env `OLLAMA_HOST`), `--root DIR`,
`--num-ctx N`, `--keep-tool-results N`, `--no-build`, `--no-nav`, `--system TEXT` / `--no-system`, `--no-think`, `--stats`, `-p PROMPT`,
`--call TOOL JSON` (run a tool directly without a model; repeatable; for debugging tools), e.g.
`ollama-harness --call call_hierarchy '{"symbol":"Calc.Add","direction":"callers"}'`.

## Adding a tool
Implement `ITool`: a name, a one-line description, a JSON-schema `ParametersSchema`, and `InvokeAsync(JsonElement args, ct)`.
Use `ToolArgs` for lenient argument parsing and `Workspace` for paths. Throw `ToolException` for expected failures; the message is sent back to the model.
