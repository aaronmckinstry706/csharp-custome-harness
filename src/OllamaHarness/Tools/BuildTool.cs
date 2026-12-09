using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OllamaHarness.Tools;

/// <summary>
/// Runs `dotnet build` in the workspace and returns only parsed, de-duplicated diagnostics
/// (raw MSBuild output is thousands of tokens; this is usually &lt;300).
/// NOTE: building executes MSBuild logic from the workspace's project files, i.e. it is code execution.
/// </summary>
public sealed partial class BuildTool(Workspace ws, TimeSpan? timeout = null, int maxErrors = 10, int maxWarnings = 5) : ITool
{
    private static readonly HashSet<string> ProjectExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".csproj", ".fsproj", ".vbproj", ".proj", ".sln", ".slnx", ".slnf" };

    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromMinutes(5);

    public string Name => "build";

    public string Description =>
        "Compile with dotnet build and return errors/warnings as path:line:col. Run after editing code.";

    public JsonElement ParametersSchema { get; } = ToolArgs.Schema("""
        {
          "type": "object",
          "properties": {
            "project": { "type": "string", "description": "Optional .csproj/.sln/.slnx or directory. Default: working directory." }
          }
        }
        """);

    public async Task<string> InvokeAsync(JsonElement args, CancellationToken ct)
    {
        var project = ToolArgs.GetString(args, "project");
        var target = project is null ? ws.Root : ws.Resolve(project);
        var note = "";
        // Small models pass source files or made-up paths here; build the workspace instead of failing.
        if (target != ws.Root && !Directory.Exists(target) && !(File.Exists(target) && ProjectExtensions.Contains(Path.GetExtension(target))))
        {
            note = $"[note: '{project}' is not a project/solution; built the working directory instead]\n";
            target = ws.Root;
        }
        if (Directory.Exists(target)) target = PickProjectIn(target, ref note);

        var psi = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = ws.Root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in new[] { "build", target, "-nologo", "-v", "q", "-clp:NoSummary", "-p:GenerateFullPaths=true" })
            psi.ArgumentList.Add(a);
        psi.Environment["DOTNET_NOLOGO"] = "1";
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";

        using var proc = Process.Start(psi) ?? throw new ToolException("failed to start dotnet");
        var stdout = proc.StandardOutput.ReadToEndAsync(ct);
        var stderr = proc.StandardError.ReadToEndAsync(ct);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_timeout);
        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            proc.Kill(entireProcessTree: true);
            if (ct.IsCancellationRequested) throw;
            throw new ToolException($"build timed out after {_timeout.TotalSeconds:0}s");
        }

        var output = await stdout + "\n" + await stderr;
        return note + Summarize(output, proc.ExitCode);
    }

    /// <summary>
    /// `dotnet build DIR` needs exactly one project/solution directly in DIR. Pick the solution if there is one;
    /// with none in DIR, use the only one below it; otherwise ask the model to choose.
    /// </summary>
    private string PickProjectIn(string dir, ref string note)
    {
        static bool IsProject(string f) => ProjectExtensions.Contains(Path.GetExtension(f));
        static bool IsSolution(string f) => Path.GetExtension(f).StartsWith(".sln", StringComparison.OrdinalIgnoreCase);

        var here = Directory.GetFiles(dir).Where(IsProject).Order(StringComparer.Ordinal).ToList();
        if (here.Count == 1) return dir;
        if (here.Count > 1)
            return here.Count(IsSolution) == 1 ? here.Single(IsSolution)
                : throw new ToolException($"several projects in {ws.Relative(dir)}; pass one as project: {string.Join(", ", here.Select(ws.Relative))}");

        var below = ws.EnumerateFiles(dir, recursive: true).Where(IsProject).Take(9).ToList();
        if (below.Count == 0) throw new ToolException($"no project or solution file in {ws.Relative(dir)} or below");
        if (below.Count > 1)
            throw new ToolException($"no project in {ws.Relative(dir)} itself; pass one as project: {string.Join(", ", below.Take(8).Select(ws.Relative))}{(below.Count > 8 ? ", …" : "")}");
        note += $"[note: built {ws.Relative(below[0])}, the only project]\n";
        return below[0];
    }

    internal string Summarize(string output, int exitCode)
    {
        var seen = new HashSet<string>();
        var errors = new List<string>();
        var warnings = new List<string>();

        foreach (var raw in output.Split('\n'))
        {
            var m = Diagnostic().Match(raw.TrimEnd('\r'));
            if (!m.Success) continue;

            var loc = m.Groups["loc"].Value.Trim();
            var fm = FileLocation().Match(loc);
            if (fm.Success)
            {
                var file = fm.Groups["file"].Value;
                if (Path.IsPathRooted(file)) file = ws.Relative(file);
                loc = $"{file}:{fm.Groups["line"].Value}:{fm.Groups["col"].Value}";
            }
            else if (Path.IsPathRooted(loc) && ws.Relative(loc) is var rel && !rel.StartsWith("..", StringComparison.Ordinal))
                loc = rel; // positionless (e.g. NuGet errors on a .csproj)
            var sev = m.Groups["sev"].Value;
            var code = m.Groups["code"].Success ? " " + m.Groups["code"].Value : "";
            var line = $"{loc}: {sev}{code}: {m.Groups["msg"].Value.Trim()}";
            if (!seen.Add(line)) continue; // multi-target builds repeat diagnostics
            (sev == "error" ? errors : warnings).Add(line);
        }

        var sb = new StringBuilder();
        var ok = exitCode == 0;
        sb.Append(ok ? "build succeeded" : "build FAILED")
          .Append($": {errors.Count} error(s), {warnings.Count} warning(s)\n");
        foreach (var e in errors.Take(maxErrors)) sb.Append(e).Append('\n');
        if (errors.Count > maxErrors) sb.Append($"[{errors.Count - maxErrors} more errors; fix these first]\n");
        foreach (var w in warnings.Take(maxWarnings)) sb.Append(w).Append('\n');
        if (warnings.Count > maxWarnings) sb.Append($"[{warnings.Count - maxWarnings} more warnings]\n");

        if (!ok && errors.Count == 0) // failure we couldn't parse: show the tail
        {
            var tail = output.Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0).TakeLast(20);
            sb.Append("output tail:\n").Append(string.Join('\n', tail)).Append('\n');
        }
        return sb.ToString();
    }

    // "<loc>: error CS1002: ; expected [/path/proj.csproj]"  (loc may be "file(line,col)" or e.g. "MSBUILD")
    [GeneratedRegex(@"^(?<loc>.*?):\s*(?<sev>error|warning)(?:\s+(?<code>[A-Za-z]+\d+))?\s*:\s*(?<msg>.*?)(?:\s+\[[^\]]+\])?$")]
    private static partial Regex Diagnostic();

    [GeneratedRegex(@"^(?<file>.+)\((?<line>\d+),(?<col>\d+)(?:,\d+,\d+)?\)$")]
    private static partial Regex FileLocation();
}
