using System.Diagnostics;
using SymonDex.Core;

namespace SymonDex.Tests;

public sealed class RepoScannerTests
{
    [Fact]
    public void Scan_respects_gitignore_in_a_git_repo()
    {
        var root = Directory.CreateTempSubdirectory("symondex-git-scan-").FullName;
        try
        {
            TestUtil.RunGit(root, "init -q");
            File.WriteAllText(Path.Combine(root, ".gitignore"), "secret/\n*.ignored.cs\n");
            File.WriteAllText(Path.Combine(root, "kept.cs"), "class Kept {}\n");
            File.WriteAllText(Path.Combine(root, "noise.ignored.cs"), "class Noise {}\n");
            Directory.CreateDirectory(Path.Combine(root, "secret"));
            File.WriteAllText(Path.Combine(root, "secret", "hidden.cs"), "class Hidden {}\n");
            Directory.CreateDirectory(Path.Combine(root, "nested"));
            File.WriteAllText(Path.Combine(root, "nested", "ok.py"), "def ok():\n    return 1\n");
            Directory.CreateDirectory(Path.Combine(root, "node_modules", "pkg"));
            File.WriteAllText(Path.Combine(root, "node_modules", "pkg", "index.js"), "export const x = 1;\n");

            var scanned = RepoScanner.Scan(root).Select(f => f.RepoRelativePath).ToHashSet(StringComparer.Ordinal);

            Assert.Contains("kept.cs", scanned);
            Assert.Contains("nested/ok.py", scanned);
            Assert.DoesNotContain("noise.ignored.cs", scanned);
            Assert.DoesNotContain("secret/hidden.cs", scanned);
            Assert.DoesNotContain(scanned, path => path.StartsWith("node_modules/", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Scan_in_a_git_repo_indexes_tracked_folders_named_like_build_output()
    {
        var root = Directory.CreateTempSubdirectory("symondex-git-builddirs-").FullName;
        try
        {
            TestUtil.RunGit(root, "init -q");
            File.WriteAllText(Path.Combine(root, ".gitignore"), "obj/\n");
            foreach (var dir in new[] { "src/Build", "build", "dist", "out", "tools/bin" })
            {
                Directory.CreateDirectory(Path.Combine(root, dir));
                File.WriteAllText(Path.Combine(root, dir, "a.ts"), "export const a = 1;\n");
            }

            Directory.CreateDirectory(Path.Combine(root, "obj"));
            File.WriteAllText(Path.Combine(root, "obj", "gen.cs"), "class Gen {}\n");
            Directory.CreateDirectory(Path.Combine(root, "node_modules", "pkg"));
            File.WriteAllText(Path.Combine(root, "node_modules", "pkg", "index.ts"), "export const x = 1;\n");

            var scanned = RepoScanner.Scan(root).Select(f => f.RepoRelativePath).ToHashSet(StringComparer.Ordinal);

            Assert.Contains("src/Build/a.ts", scanned);
            Assert.Contains("build/a.ts", scanned);
            Assert.Contains("dist/a.ts", scanned);
            Assert.Contains("out/a.ts", scanned);
            Assert.Contains("tools/bin/a.ts", scanned);
            Assert.DoesNotContain("obj/gen.cs", scanned);
            Assert.DoesNotContain("node_modules/pkg/index.ts", scanned);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Scan_outside_git_matches_skipped_directory_names_case_sensitively()
    {
        var root = Directory.CreateTempSubdirectory("symondex-walk-case-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "src", "Build"));
            File.WriteAllText(Path.Combine(root, "src", "Build", "a.ts"), "export const a = 1;\n");
            Directory.CreateDirectory(Path.Combine(root, "build"));
            File.WriteAllText(Path.Combine(root, "build", "b.ts"), "export const b = 1;\n");

            var scanned = RepoScanner.Scan(root).Select(f => f.RepoRelativePath).ToHashSet(StringComparer.Ordinal);

            Assert.Contains("src/Build/a.ts", scanned);
            Assert.DoesNotContain("build/b.ts", scanned);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Scan_skips_known_directories_and_maps_extensions_outside_git()
    {
        var root = Directory.CreateTempSubdirectory("symondex-walk-scan-").FullName;
        try
        {
            var skipped =
                new[]
                {
                    "node_modules", "bin", "obj", "dist", ".index", "out", "build", ".vs", ".vscode",
                    "__pycache__", ".venv", "venv", ".tox", ".mypy_cache", "site-packages",
                };
            foreach (var name in skipped)
            {
                var dir = Path.Combine(root, name);
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "skip.cs"), "class Skip {}\n");
            }

            var src = Path.Combine(root, "src");
            Directory.CreateDirectory(src);
            Write(src, "a.cs", "class A {}\n");
            Write(src, "a.ts", "export const a = 1;\n");
            Write(src, "a.tsx", "export const A = () => null;\n");
            Write(src, "a.js", "export const a = 1;\n");
            Write(src, "a.jsx", "export const A = () => null;\n");
            Write(src, "a.py", "def a():\n    return 1\n");
            Write(src, "a.pyi", "def a() -> int: ...\n");
            Write(src, "Upper.CS", "class Upper {}\n");
            Write(src, "notes.txt", "ignore me\n");
            File.WriteAllText(Path.Combine(root, "bin.cs"), "class BinFile {}\n");

            Assert.Equal(Languages.CSharp, RepoScanner.LanguageForPath("a.cs"));
            Assert.Equal(Languages.CSharp, RepoScanner.LanguageForPath("Upper.CS"));
            Assert.Equal(Languages.TypeScript, RepoScanner.LanguageForPath("a.ts"));
            Assert.Equal(Languages.TypeScript, RepoScanner.LanguageForPath("a.tsx"));
            Assert.Equal(Languages.JavaScript, RepoScanner.LanguageForPath("a.js"));
            Assert.Equal(Languages.JavaScript, RepoScanner.LanguageForPath("a.jsx"));
            Assert.Equal(Languages.Python, RepoScanner.LanguageForPath("a.py"));
            Assert.Equal(Languages.Python, RepoScanner.LanguageForPath("a.pyi"));
            Assert.Null(RepoScanner.LanguageForPath("notes.txt"));

            var scanned = RepoScanner.Scan(root).ToDictionary(f => f.RepoRelativePath, f => f.Lang, StringComparer.Ordinal);
            Assert.Equal(Languages.CSharp, scanned["src/a.cs"]);
            Assert.Equal(Languages.TypeScript, scanned["src/a.ts"]);
            Assert.Equal(Languages.TypeScript, scanned["src/a.tsx"]);
            Assert.Equal(Languages.JavaScript, scanned["src/a.js"]);
            Assert.Equal(Languages.JavaScript, scanned["src/a.jsx"]);
            Assert.Equal(Languages.Python, scanned["src/a.py"]);
            Assert.Equal(Languages.Python, scanned["src/a.pyi"]);
            Assert.Equal(Languages.CSharp, scanned["src/Upper.CS"]);
            Assert.Equal(Languages.CSharp, scanned["bin.cs"]);
            Assert.DoesNotContain(scanned.Keys, path => path.EndsWith("skip.cs", StringComparison.Ordinal));
            Assert.DoesNotContain(scanned.Keys, path => path.EndsWith("notes.txt", StringComparison.Ordinal));
            Assert.Equal(9, scanned.Count);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Scan_skips_dangling_symlinks_and_symlinks_that_leave_the_repo(bool gitRepo)
    {
        var root = Directory.CreateTempSubdirectory("symondex-symlink-scan-").FullName;
        var outside = Directory.CreateTempSubdirectory("symondex-outside-").FullName;
        try
        {
            if (gitRepo)
            {
                TestUtil.RunGit(root, "init -q");
            }

            Directory.CreateDirectory(Path.Combine(root, "lib"));
            Write(root, "real.ts", "export const real = 1;\n");
            Write(outside, "secret.ts", "export const secret = 1;\n");
            Write(outside, "deep.ts", "export const deep = 1;\n");
            if (!TrySymlinks(
                    (Path.Combine(root, "lib", "dangling.ts"), Path.Combine(root, "nowhere.ts"), false),
                    (Path.Combine(root, "lib", "leak.ts"), Path.Combine(outside, "secret.ts"), false),
                    (Path.Combine(root, "leakdir"), outside, true),
                    (Path.Combine(root, "inside.ts"), Path.Combine(root, "real.ts"), false)))
            {
                return; // symlinks unavailable on this host
            }

            var scanned = RepoScanner.Scan(root).Select(f => f.RepoRelativePath).ToHashSet(StringComparer.Ordinal);

            Assert.Contains("real.ts", scanned);
            Assert.Contains("inside.ts", scanned);
            Assert.DoesNotContain("lib/dangling.ts", scanned);
            Assert.DoesNotContain("lib/leak.ts", scanned);
            Assert.DoesNotContain(scanned, path => path.StartsWith("leakdir/", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public void Scan_does_not_loop_on_directory_symlink_cycles()
    {
        var root = Directory.CreateTempSubdirectory("symondex-loop-scan-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "a"));
            Write(Path.Combine(root, "a"), "x.ts", "export const x = 1;\n");
            if (!TrySymlinks((Path.Combine(root, "a", "loop"), root, true)))
            {
                return;
            }

            var scanned = RepoScanner.Scan(root).Select(f => f.RepoRelativePath).ToList();

            Assert.Equal(["a/x.ts"], scanned);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static bool TrySymlinks(params (string Link, string Target, bool IsDirectory)[] links)
    {
        try
        {
            foreach (var (link, target, isDirectory) in links)
            {
                if (isDirectory)
                {
                    Directory.CreateSymbolicLink(link, target);
                }
                else
                {
                    File.CreateSymbolicLink(link, target);
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    [Fact]
    public void Scan_does_not_run_core_fsmonitor_from_repo_config()
    {
        var root = Directory.CreateTempSubdirectory("symondex-fsmonitor-").FullName;
        var marker = Path.Combine(root, "fsmonitor-ran");
        try
        {
            TestUtil.RunGit(root, "init -q");
            var hook = Path.Combine(root, "hook.sh");
            File.WriteAllText(hook, $"#!/bin/sh\ntouch '{marker}'\n");
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            TestUtil.RunGit(root, $"config core.fsmonitor '{hook}'");
            Write(root, "kept.ts", "export const kept = 1;\n");

            var scanned = RepoScanner.Scan(root).Select(f => f.RepoRelativePath).ToList();

            Assert.Contains("kept.ts", scanned);
            Assert.False(File.Exists(marker), "git ran the repo-local core.fsmonitor program");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Scan_respects_gitignore_in_a_linked_worktree()
    {
        var parent = Directory.CreateTempSubdirectory("symondex-git-worktree-").FullName;
        try
        {
            var main = Path.Combine(parent, "main");
            Directory.CreateDirectory(main);
            TestUtil.RunGit(main, "init -q");
            Write(main, ".gitignore", "generated/\n");
            Write(main, "kept.ts", "export const kept = 1;\n");
            TestUtil.RunGit(main, "add -A");
            TestUtil.RunGit(main, "commit -q -m init");

            var worktree = Path.Combine(parent, "wt");
            TestUtil.RunGit(main, $"worktree add -q \"{worktree}\"");
            Assert.True(File.Exists(Path.Combine(worktree, ".git")), "a linked worktree has a .git file");
            Directory.CreateDirectory(Path.Combine(worktree, "generated"));
            Write(worktree, Path.Combine("generated", "secret.ts"), "export const secret = 1;\n");
            // `bin` is skipped by name outside git; inside git only .gitignore decides.
            Directory.CreateDirectory(Path.Combine(worktree, "bin"));
            Write(worktree, Path.Combine("bin", "tool.ts"), "export const tool = 1;\n");

            var scanned = RepoScanner.Scan(worktree).Select(f => f.RepoRelativePath).ToHashSet(StringComparer.Ordinal);

            Assert.Contains("kept.ts", scanned);
            Assert.Contains("bin/tool.ts", scanned);
            Assert.DoesNotContain("generated/secret.ts", scanned);
        }
        finally
        {
            TestUtil.DeleteDirectory(parent);
        }
    }

    [Fact]
    public void Scan_respects_gitignore_in_a_submodule()
    {
        var parent = Directory.CreateTempSubdirectory("symondex-git-submodule-").FullName;
        try
        {
            var library = Path.Combine(parent, "library");
            Directory.CreateDirectory(library);
            TestUtil.RunGit(library, "init -q");
            Write(library, ".gitignore", "generated/\n");
            Write(library, "lib.ts", "export const lib = 1;\n");
            TestUtil.RunGit(library, "add -A");
            TestUtil.RunGit(library, "commit -q -m init");

            var host = Path.Combine(parent, "host");
            Directory.CreateDirectory(host);
            TestUtil.RunGit(host, "init -q");
            // Local-path submodules need the file transport, which git disables by default.
            TestUtil.RunGit(host, $"-c protocol.file.allow=always submodule add -q \"{library}\" library");

            var submodule = Path.Combine(host, "library");
            Assert.True(File.Exists(Path.Combine(submodule, ".git")), "a submodule has a .git file");
            Directory.CreateDirectory(Path.Combine(submodule, "generated"));
            Write(submodule, Path.Combine("generated", "secret.ts"), "export const secret = 1;\n");

            var scanned = RepoScanner.Scan(submodule).Select(f => f.RepoRelativePath).ToHashSet(StringComparer.Ordinal);

            Assert.Contains("lib.ts", scanned);
            Assert.DoesNotContain("generated/secret.ts", scanned);
        }
        finally
        {
            TestUtil.DeleteDirectory(parent);
        }
    }

    private static void Write(string dir, string name, string contents) =>
        File.WriteAllText(Path.Combine(dir, name), contents);
}
