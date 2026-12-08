using System.Diagnostics;

namespace SymonDex.Core;

public sealed record ScannedFile(string RepoRelativePath, string AbsolutePath, string Lang);

/// <summary>Discovers indexable source files under a repo root, respecting .gitignore and skip rules.</summary>
public static class RepoScanner
{
    private const long MaxFileSizeBytes = 1024 * 1024; // 1 MB

    // Inside a git work tree, `git ls-files --exclude-standard` already drops gitignored build
    // output, so only these are skipped there: a tracked folder named Build/, out/ or dist/ is
    // real source as far as the repository is concerned.
    private static readonly string[] AlwaysSkippedDirNames = [".git", ".index", "node_modules"];

    // Outside git there is no ignore file to trust, so common build/tool output names are skipped
    // as a heuristic. Names match case-sensitively (src/Build/ is not build/).
    private static readonly string[] SkippedDirNames =
    [
        "node_modules", "bin", "obj", "dist", ".index", ".git", "out", "build", ".vs", ".vscode",
        "__pycache__", ".venv", "venv", ".tox", ".mypy_cache", "site-packages",
    ];

    private static readonly Dictionary<string, string> ExtensionToLanguage = new(StringComparer.OrdinalIgnoreCase)
    {
        [".cs"] = Languages.CSharp,
        [".ts"] = Languages.TypeScript,
        [".mts"] = Languages.TypeScript,
        [".cts"] = Languages.TypeScript,
        [".tsx"] = Languages.TypeScript,
        [".js"] = Languages.JavaScript,
        [".mjs"] = Languages.JavaScript,
        [".cjs"] = Languages.JavaScript,
        [".jsx"] = Languages.JavaScript,
        [".py"] = Languages.Python,
        [".pyi"] = Languages.Python,
    };

    public static IReadOnlyList<ScannedFile> Scan(string repoRoot)
    {
        var gitPaths = TryGitLsFiles(repoRoot);
        var candidatePaths = gitPaths ?? WalkDirectory(repoRoot);
        var skippedDirNames = gitPaths is null ? SkippedDirNames : AlwaysSkippedDirNames;
        var allowedRoots = AllowedRoots(repoRoot);

        var results = new List<ScannedFile>();
        foreach (var relativePath in candidatePaths)
        {
            var normalized = relativePath.Replace('\\', '/');
            if (IsInSkippedDir(normalized, skippedDirNames))
            {
                continue;
            }

            var ext = Path.GetExtension(normalized);
            if (!ExtensionToLanguage.TryGetValue(ext, out var lang))
            {
                continue;
            }

            var absolutePath = Path.Combine(repoRoot, normalized.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(absolutePath))
            {
                continue;
            }

            // File.Exists is true for a dangling symlink, and a symlink may point outside the
            // repo (an untrusted repo could use one to get a private file indexed).
            if (!IsReadableInsideRepo(absolutePath, allowedRoots, out var info))
            {
                continue;
            }

            if (info.Length > MaxFileSizeBytes)
            {
                continue;
            }

            results.Add(new ScannedFile(normalized, absolutePath, lang));
        }

        return results;
    }

    private static string[] AllowedRoots(string repoRoot)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repoRoot));
        var resolved = new DirectoryInfo(full).ResolveLinkTarget(returnFinalTarget: true)?.FullName;
        return resolved is null ? [full] : [full, Path.TrimEndingDirectorySeparator(resolved)];
    }

    // A regular file is always fine. A symlink is indexed only when it resolves to an existing
    // file under the repo root. A file that vanished or cannot be stat'ed is skipped.
    private static bool IsReadableInsideRepo(string absolutePath, string[] allowedRoots, out FileInfo info)
    {
        info = new FileInfo(absolutePath);
        try
        {
            if (info.LinkTarget is null)
            {
                return true;
            }

            var target = info.ResolveLinkTarget(returnFinalTarget: true);
            return target is { Exists: true } && allowedRoots.Any(root => IsUnder(target.FullName, root));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsUnder(string path, string root) =>
        path.StartsWith(root + Path.DirectorySeparatorChar, FilePathComparer.Comparison);

    public static string? LanguageForPath(string repoRelativePath)
    {
        var ext = Path.GetExtension(repoRelativePath);
        return ExtensionToLanguage.TryGetValue(ext, out var lang) ? lang : null;
    }

    private static bool IsInSkippedDir(string normalizedRelativePath, string[] skippedDirNames)
    {
        var segments = normalizedRelativePath.Split('/');
        // Exclude the file name itself (last segment) from the directory check.
        for (var i = 0; i < segments.Length - 1; i++)
        {
            foreach (var skipped in skippedDirNames)
            {
                if (string.Equals(segments[i], skipped, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static IReadOnlyList<string>? TryGitLsFiles(string repoRoot)
    {
        if (!IsInsideGitWorkTree(repoRoot))
        {
            return null;
        }

        try
        {
            // core.fsmonitor is a repo-local setting that names a program git runs; an untrusted
            // repo must not get to pick one.
            var psi = new ProcessStartInfo("git", "-c core.fsmonitor=false ls-files --cached --others --exclude-standard -z")
            {
                WorkingDirectory = repoRoot,
                // Under `symondex mcp` our stdin is the client's pipe. A child that inherits it
                // can block on it at startup (git on Windows does), and the tool call never returns.
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            using var process = Process.Start(psi);
            if (process is null)
            {
                return null;
            }

            process.StandardInput.Close();

            // Drain stderr concurrently so a chatty git cannot fill the pipe while we block on stdout.
            var stderr = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEnd();
            stderr.GetAwaiter().GetResult();
            process.WaitForExit();

            if (process.ExitCode != 0)
            {
                return null;
            }

            return output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }
    }

    private static bool IsInsideGitWorkTree(string repoRoot)
    {
        var dir = new DirectoryInfo(repoRoot);
        while (dir is not null)
        {
            // A linked worktree or a submodule has a `.git` file (`gitdir: ...`), not a directory.
            var dotGit = Path.Combine(dir.FullName, ".git");
            if (Directory.Exists(dotGit) || File.Exists(dotGit))
            {
                return true;
            }

            dir = dir.Parent;
        }

        return false;
    }

    private static IReadOnlyList<string> WalkDirectory(string repoRoot)
    {
        var results = new List<string>();
        WalkDirectoryRecursive(repoRoot, repoRoot, results);
        return results;
    }

    private static void WalkDirectoryRecursive(string repoRoot, string currentDir, List<string> results)
    {
        string[] dirs, files;
        try
        {
            dirs = Directory.GetDirectories(currentDir);
            files = Directory.GetFiles(currentDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return; // an unreadable directory is skipped, not fatal
        }

        foreach (var dir in dirs)
        {
            var dirName = Path.GetFileName(dir);
            // Never follow directory symlinks/junctions: they can loop or leave the repo.
            if (new DirectoryInfo(dir).Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                continue;
            }

            if (SkippedDirNames.Contains(dirName, StringComparer.Ordinal))
            {
                continue;
            }

            WalkDirectoryRecursive(repoRoot, dir, results);
        }

        foreach (var file in files)
        {
            results.Add(Path.GetRelativePath(repoRoot, file));
        }
    }
}
