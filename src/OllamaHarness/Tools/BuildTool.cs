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
            var sev = m.Groups["sev"].Value;
            var line = $"{loc}: {sev} {m.Groups["code"].Value}: {m.Groups["msg"].Value.Trim()}";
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
    [GeneratedRegex(@"^(?<loc>.*?):\s*(?<sev>error|warning)\s+(?<code>[A-Za-z]+\d+)\s*:\s*(?<msg>.*?)(?:\s+\[[^\]]+\])?$")]
    private static partial Regex Diagnostic();

    [GeneratedRegex(@"^(?<file>.+)\((?<line>\d+),(?<col>\d+)(?:,\d+,\d+)?\)$")]
    private static partial Regex FileLocation();
}
