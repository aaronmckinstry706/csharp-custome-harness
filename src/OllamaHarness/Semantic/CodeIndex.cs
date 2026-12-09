using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;
using OllamaHarness.Tools;
using FileSandbox = OllamaHarness.Tools.Workspace;
using RoslynWorkspace = Microsoft.CodeAnalysis.Workspace;

namespace OllamaHarness.Semantic;

/// <summary>
/// Lazily-loaded Roslyn solution for the sandbox root, kept in sync with files on disk.
///   Load: root .sln/.slnx (first, ordinal) -> else every .csproj under root -> MSBuildWorkspace (out-of-proc BuildHost).
///         No project files, load failure or zero C# documents -> ad-hoc single project of all .cs files + framework refs.
///   Sync (every call): .cs edited -> Solution.WithDocumentText (incremental); .cs added/removed or project/props
///         files changed -> full reload.
/// Also owns the #id table that tools hand to the model.
/// </summary>
public sealed class CodeIndex(FileSandbox ws, bool useMsBuild = true, bool allowRestore = false) : IDisposable
{
    private static readonly string[] ProjectGlobs = [".sln", ".slnx", ".csproj", ".props", ".targets"];

    private readonly SemaphoreSlim _gate = new(1, 1);
    private RoslynWorkspace? _host;
    private Solution? _solution;
    private Dictionary<string, FileStamp> _stamps = new();
    private Dictionary<string, List<DocumentId>> _docsByPath = new(StringComparer.Ordinal);
    private string? _note;

    public FileSandbox Files => ws;
    public SymbolIds Ids { get; } = new();
    /// <summary>"msbuild: X.slnx (2 projects)" or "ad-hoc (no project files)".</summary>
    public string Mode { get; private set; } = "not loaded";

    private readonly record struct FileStamp(DateTime WriteUtc, long Length);

    /// <summary>Current solution (loading or syncing first).</summary>
    public async Task<Solution> GetSolutionAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_solution is null) await LoadAsync(ct);
            else await SyncAsync(ct);
            return _solution!;
        }
        finally { _gate.Release(); }
    }

    /// <summary>One-time load message for the first tool result after a (re)load; null afterwards.</summary>
    public string? TakeNote() => Interlocked.Exchange(ref _note, null);

    /// <summary>Background load so the first navigation call doesn't pay for it. Errors surface on first use.</summary>
    public void StartWarmup() => _ = Task.Run(async () =>
    {
        try { await GetSolutionAsync(CancellationToken.None); } catch { /* reported on first real call */ }
    });

    public IReadOnlyList<Document> DocumentsForPath(Solution solution, string fullPath) =>
        _docsByPath.TryGetValue(fullPath, out var ids)
            ? ids.Select(solution.GetDocument).OfType<Document>().ToList()
            : [];

    // ---- load ----

    private async Task LoadAsync(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        _host?.Dispose();
        _host = null;
        _stamps = Snapshot();
        // Ids are kept: their keys are signatures, re-resolved against the new solution on use.

        var diagnostics = new List<string>();
        string? fallbackReason;
        try
        {
            // MSBuild evaluation runs design-time targets from the workspace's project files (code execution).
            fallbackReason = useMsBuild ? await TryLoadMsBuildAsync(diagnostics, ct) : "MSBuild disabled";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            fallbackReason = $"MSBuild load failed: {ex.GetType().Name}: {ex.Message}";
        }

        if (fallbackReason is not null) LoadAdHoc(fallbackReason);
        IndexDocuments();

        var docs = _docsByPath.Count;
        var warn = diagnostics.Count > 0 ? $"; {diagnostics.Count} load warning(s), first: {Truncate(diagnostics[0], 160)}" : "";
        _note = $"[code index: {Mode}, {docs} files, {sw.Elapsed.TotalSeconds:0.0}s{warn}]";
    }

    /// <summary>Returns null on success, else the reason to fall back to ad-hoc.</summary>
    private async Task<string?> TryLoadMsBuildAsync(List<string> diagnostics, CancellationToken ct)
    {
        var rootFiles = Directory.GetFiles(ws.Root).Order(StringComparer.Ordinal).ToList();
        var sln = rootFiles.FirstOrDefault(f => f.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))
                  ?? rootFiles.FirstOrDefault(f => f.EndsWith(".sln", StringComparison.OrdinalIgnoreCase));
        var projects = sln is null
            ? ws.EnumerateFiles(ws.Root, recursive: true).Where(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)).ToList()
            : [];
        if (sln is null && projects.Count == 0) return "no project files";

        if (allowRestore && NeedsRestore()) await RestoreAsync(sln ?? ws.Root, diagnostics, ct);

        var msb = MSBuildWorkspace.Create();
        _host = msb;
        msb.RegisterWorkspaceFailedHandler(e =>
        {
            if (e.Diagnostic.Kind == WorkspaceDiagnosticKind.Failure) diagnostics.Add(e.Diagnostic.Message);
        });

        if (sln is not null)
        {
            await msb.OpenSolutionAsync(sln, cancellationToken: ct);
        }
        else
        {
            foreach (var p in projects)
            {
                if (msb.CurrentSolution.Projects.Any(x => string.Equals(x.FilePath, p, StringComparison.Ordinal))) continue;
                await msb.OpenProjectAsync(p, cancellationToken: ct);
            }
        }

        var solution = msb.CurrentSolution;
        var csProjects = solution.Projects.Where(p => p.Language == LanguageNames.CSharp).ToList();
        if (csProjects.Sum(p => p.DocumentIds.Count) == 0)
            return $"MSBuild loaded no C# documents{(diagnostics.Count > 0 ? ": " + Truncate(diagnostics[0], 200) : "")}";

        _solution = solution;
        var distinct = csProjects.Select(p => p.FilePath).Distinct().Count();
        Mode = $"msbuild: {ws.Relative(sln ?? ws.Root)} ({distinct} project{(distinct == 1 ? "" : "s")}" +
               (csProjects.Count > distinct ? $", {csProjects.Count} target frameworks" : "") + ")";
        return null;
    }

    private bool NeedsRestore() =>
        ws.EnumerateFiles(ws.Root, recursive: true)
          .Where(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
          .Any(p => !File.Exists(Path.Combine(Path.GetDirectoryName(p)!, "obj", "project.assets.json")));

    private async Task RestoreAsync(string target, List<string> diagnostics, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = ws.Root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in new[] { "restore", target, "-v", "q", "-nologo" }) psi.ArgumentList.Add(a);
        psi.Environment["DOTNET_NOLOGO"] = "1";
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEndAsync(ct);
        _ = proc.StandardError.ReadToEndAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        try { await proc.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { proc.Kill(true); if (ct.IsCancellationRequested) throw; }
        if (proc.ExitCode != 0) diagnostics.Add("dotnet restore failed: " + Truncate((await stdout).Trim(), 200));
    }

    private void LoadAdHoc(string reason)
    {
        _host?.Dispose();
        var adhoc = new AdhocWorkspace();
        _host = adhoc;

        var parse = new CSharpParseOptions(LanguageVersion.Preview);
        var docs = new List<DocumentInfo>();
        var projectId = ProjectId.CreateNewId("adhoc");
        foreach (var f in ws.EnumerateFiles(ws.Root, recursive: true).Where(IsCs))
            docs.Add(DocumentInfo.Create(DocumentId.CreateNewId(projectId), Path.GetFileName(f),
                loader: TextLoader.From(TextAndVersion.Create(ReadText(f), VersionStamp.Create(), f)), filePath: f));
        // Implicit usings of Microsoft.NET.Sdk, so ordinary SDK-style code binds.
        docs.Add(DocumentInfo.Create(DocumentId.CreateNewId(projectId), "AdHocGlobalUsings.g.cs",
            loader: TextLoader.From(TextAndVersion.Create(SourceText.From(GlobalUsings), VersionStamp.Create()))));

        var info = ProjectInfo.Create(projectId, VersionStamp.Create(), "adhoc", "adhoc", LanguageNames.CSharp,
            compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable),
            parseOptions: parse,
            documents: docs,
            metadataReferences: FrameworkReferences());
        _solution = adhoc.AddProject(info).Solution;
        Mode = $"ad-hoc ({reason}; references to NuGet packages will not resolve)";
    }

    private const string GlobalUsings = """
        global using System;
        global using System.Collections.Generic;
        global using System.IO;
        global using System.Linq;
        global using System.Net.Http;
        global using System.Threading;
        global using System.Threading.Tasks;
        """;

    private static List<MetadataReference> FrameworkReferences()
    {
        var runtimeDir = RuntimeEnvironment.GetRuntimeDirectory();
        var tpa = (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? "").Split(Path.PathSeparator);
        return tpa.Where(p => p.StartsWith(runtimeDir, StringComparison.Ordinal) && p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                  .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
                  .ToList();
    }

    private void IndexDocuments()
    {
        _docsByPath = new Dictionary<string, List<DocumentId>>(StringComparer.Ordinal);
        foreach (var doc in _solution!.Projects.SelectMany(p => p.Documents))
        {
            if (doc.FilePath is null) continue;
            var full = Path.GetFullPath(doc.FilePath);
            if (!_docsByPath.TryGetValue(full, out var list)) _docsByPath[full] = list = [];
            list.Add(doc.Id);
        }
    }

    // ---- sync ----

    private Dictionary<string, FileStamp> Snapshot()
    {
        var result = new Dictionary<string, FileStamp>(StringComparer.Ordinal);
        foreach (var f in ws.EnumerateFiles(ws.Root, recursive: true))
        {
            if (!IsCs(f) && !ProjectGlobs.Any(e => f.EndsWith(e, StringComparison.OrdinalIgnoreCase))) continue;
            var fi = new FileInfo(f);
            result[f] = new FileStamp(fi.LastWriteTimeUtc, fi.Length);
        }
        return result;
    }

    private async Task SyncAsync(CancellationToken ct)
    {
        var now = Snapshot();
        var structural = now.Count != _stamps.Count
            || now.Keys.Any(k => !_stamps.ContainsKey(k))
            || now.Any(kv => !IsCs(kv.Key) && _stamps[kv.Key] != kv.Value);
        if (structural)
        {
            await LoadAsync(ct);
            return;
        }

        var solution = _solution!;
        foreach (var (path, stamp) in now)
        {
            if (_stamps[path] == stamp) continue;
            if (!_docsByPath.TryGetValue(path, out var ids)) continue; // e.g. excluded from the project
            var text = ReadText(path);
            foreach (var id in ids) solution = solution.WithDocumentText(id, text);
        }
        _solution = solution;
        _stamps = now;
    }

    private static bool IsCs(string f) => f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);

    private static SourceText ReadText(string path)
    {
        using var fs = File.OpenRead(path);
        return SourceText.From(fs); // detects BOM/encoding
    }

    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n] + "…";

    public void Dispose()
    {
        _host?.Dispose();
        _gate.Dispose();
    }
}
