using System.Text;
using System.Text.RegularExpressions;

namespace OllamaHarness.Tools;

/// <summary>
/// Sandbox root shared by all file tools: path resolution, escape checks (incl. symlinks),
/// file enumeration that skips build/VCS dirs, text-file reading that preserves BOM + line endings.
/// </summary>
public sealed class Workspace
{
    private static readonly HashSet<string> IgnoredDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", ".idea", ".vscode", "bin", "obj", "node_modules", "packages", "TestResults",
    };

    private static readonly StringComparison PathCmp =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public string Root { get; }

    /// <summary><see cref="Root"/> with every symlink resolved; escape checks compare against this.</summary>
    private readonly string _realRoot;

    public Workspace(string root)
    {
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        _realRoot = RealPath(Root);
    }

    /// <summary>Resolve a model-supplied path (relative to root) to a full path; throws if it escapes the root.</summary>
    public string Resolve(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) path = ".";
        string full;
        if (Path.IsPathRooted(path))
        {
            full = Path.GetFullPath(path);
            // Small models treat "/" as the project root ("/src/Foo.cs"): reinterpret rooted paths
            // outside the root as root-relative. Still sandboxed: ".." escapes are checked below.
            if (!IsUnderRoot(full))
                full = Path.GetFullPath(Path.Combine(Root, path.TrimStart('/', '\\')));
        }
        else full = Path.GetFullPath(Path.Combine(Root, path));
        EnsureUnderRoot(full, path);
        // A symlink anywhere in the path (the file itself or any parent dir) must not lead outside the root.
        if (!IsUnderRealRoot(RealPath(full)))
            throw new ToolException($"access denied: '{path}' is outside the working directory");
        return full;
    }

    /// <summary>
    /// Like POSIX realpath: <paramref name="full"/> with symlinks resolved in every component.
    /// Components that don't exist are kept as-is.
    /// </summary>
    internal static string RealPath(string full, int depth = 0)
    {
        if (depth > 40) throw new ToolException("too many levels of symbolic links");
        var root = Path.GetPathRoot(full)!;
        var current = root;
        var segments = full[root.Length..].Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        foreach (var seg in segments)
        {
            var next = Path.Combine(current, seg);
            FileSystemInfo info = Directory.Exists(next) ? new DirectoryInfo(next) : new FileInfo(next);
            if (info.LinkTarget is not null)
            {
                var target = info.ResolveLinkTarget(returnFinalTarget: true);
                // The target may itself sit under symlinked dirs; dangling links resolve to where they point.
                next = target is null ? next : RealPath(target.FullName, depth + 1);
            }
            current = next;
        }
        return current;
    }

    /// <summary>False for a symlink (or a path under one) that leads outside the root.</summary>
    public bool StaysInside(string full) => IsUnderRealRoot(RealPath(full));

    private bool IsUnderRealRoot(string real) =>
        real.Equals(_realRoot, PathCmp) || real.StartsWith(_realRoot + Path.DirectorySeparatorChar, PathCmp);

    public string ResolveExistingFile(string path)
    {
        var full = Resolve(path);
        if (Directory.Exists(full)) throw new ToolException($"'{path}' is a directory");
        if (!File.Exists(full)) throw new ToolException($"file not found: '{path}'");
        return full;
    }

    public string ResolveExistingDirectory(string path)
    {
        var full = Resolve(path);
        if (File.Exists(full)) throw new ToolException($"'{path}' is a file, not a directory");
        if (!Directory.Exists(full)) throw new ToolException($"directory not found: '{path}'");
        return full;
    }

    /// <summary>Root-relative path with '/' separators ("." for the root itself).</summary>
    public string Relative(string full)
    {
        var rel = Path.GetRelativePath(Root, full);
        return rel == "." ? "." : rel.Replace('\\', '/');
    }

    public static bool IsIgnoredDir(string name) => IgnoredDirs.Contains(name);

    /// <summary>
    /// Files under <paramref name="dir"/>, ordinal-sorted, skipping ignored dirs, symlinked dirs and
    /// symlinked files that point outside the root.
    /// </summary>
    public IEnumerable<string> EnumerateFiles(string dir, bool recursive)
    {
        var stack = new Stack<string>();
        stack.Push(dir);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            string[] files, dirs;
            try
            {
                files = Directory.GetFiles(current);
                dirs = Directory.GetDirectories(current);
            }
            catch (UnauthorizedAccessException) { continue; }

            Array.Sort(files, StringComparer.Ordinal);
            foreach (var f in files)
                if (new FileInfo(f).LinkTarget is null || IsUnderRealRoot(RealPath(f)))
                    yield return f;

            if (!recursive) continue;
            Array.Sort(dirs, StringComparer.Ordinal);
            for (var i = dirs.Length - 1; i >= 0; i--) // reverse so pops come out in order
            {
                var d = new DirectoryInfo(dirs[i]);
                if (IsIgnoredDir(d.Name) || d.LinkTarget is not null) continue;
                stack.Push(dirs[i]);
            }
        }
    }

    private bool IsUnderRoot(string full) =>
        full.Equals(Root, PathCmp) || full.StartsWith(Root + Path.DirectorySeparatorChar, PathCmp);

    private void EnsureUnderRoot(string full, string original)
    {
        if (!IsUnderRoot(full))
            throw new ToolException($"access denied: '{original}' is outside the working directory");
    }

    // ---- text files ----

    /// <summary>True if the first 8 KB contain a NUL byte.</summary>
    public static bool LooksBinary(string full)
    {
        Span<byte> buf = stackalloc byte[8192];
        using var fs = File.OpenRead(full);
        var n = fs.Read(buf);
        return buf[..n].Contains((byte)0);
    }

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <param name="strict">Throw on invalid UTF-8 instead of decoding it to U+FFFD: required before writing the file back.</param>
    public static async Task<TextFile> ReadTextAsync(string full, CancellationToken ct, bool strict = false)
    {
        var bytes = await File.ReadAllBytesAsync(full, ct);
        if (Array.IndexOf(bytes, (byte)0) >= 0) throw new ToolException("file looks binary");
        var bom = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble);
        string raw;
        try { raw = (strict ? StrictUtf8 : Encoding.UTF8).GetString(bom ? bytes[3..] : bytes); }
        catch (DecoderFallbackException)
        {
            throw new ToolException("file is not valid UTF-8 (another encoding?); editing it would corrupt it");
        }
        var crlf = raw.Contains("\r\n");
        return new TextFile(NormalizeNewlines(raw), crlf, bom);
    }

    /// <summary>
    /// CRLF -> LF only. Not string.ReplaceLineEndings: it also turns form feeds, U+0085, U+2028 and U+2029 into
    /// newlines, which shifted line numbers and made every edit rewrite those characters as '\n'.
    /// </summary>
    public static string NormalizeNewlines(string s) => s.Replace("\r\n", "\n");

    public static async Task WriteTextAsync(string full, TextFile file, CancellationToken ct)
    {
        var text = file.Crlf ? file.Text.Replace("\n", "\r\n") : file.Text;
        await File.WriteAllTextAsync(full, text, new UTF8Encoding(file.Bom), ct);
    }

    // ---- globs ----

    /// <summary>
    /// Glob -> regex over root-relative '/' paths. '**/' = zero or more dirs, '*' = within a segment, '?' = one char.
    /// A pattern without '/' matches the file name in any directory (e.g. "*.cs").
    /// </summary>
    public static Regex GlobToRegex(string glob)
    {
        glob = glob.Replace('\\', '/');
        if (!glob.Contains('/')) glob = "**/" + glob;
        var sb = new StringBuilder("^");
        for (var i = 0; i < glob.Length; i++)
        {
            var c = glob[i];
            if (c == '*' && i + 1 < glob.Length && glob[i + 1] == '*')
            {
                var slash = i + 2 < glob.Length && glob[i + 2] == '/';
                sb.Append(slash ? "(?:.*/)?" : ".*");
                i += slash ? 2 : 1;
            }
            else if (c == '*') sb.Append("[^/]*");
            else if (c == '?') sb.Append("[^/]");
            else sb.Append(Regex.Escape(c.ToString()));
        }
        return new Regex(sb.Append('$').ToString(), OperatingSystem.IsWindows() ? RegexOptions.IgnoreCase : RegexOptions.None);
    }
}

/// <summary>LF-normalized text plus the original encoding details needed to write it back unchanged.</summary>
public sealed record TextFile(string Text, bool Crlf, bool Bom);
