# Changelog

All notable changes to this project are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [2.0.0] - 2026-12-10

### Added

- TypeScript and JavaScript: `enum` (kind `enum`), `abstract class` (kind `class`, so `refs` on an abstract base lists its subclasses), and module-level `const`/`let`/`var` bindings of an arrow function, function expression, or generator that are not exported (kind `function`). A function bound inside another function is still not indexed.
- `.mjs` and `.cjs` are indexed as JavaScript, `.mts` and `.cts` as TypeScript.
- C# `delegate` declarations, kind `delegate`, under Roslyn and the tree-sitter fallback. The tree-sitter fallback also indexes `record` and `record class` (kind `class`) and `record struct` (kind `struct`), as Roslyn already did.
- `outline` of a file with no symbols says why on stderr (and in the MCP `message`): the file is indexed but declares nothing, as with a C# file of top-level statements, or it is not in the index.

### Changed

- The project is renamed SymonDex. The NuGet package id, tool command, and assembly are `symondex` (was `symdex`); the MCP server is `symondex` and its tools are `symondex_outline`, `symondex_find`, `symondex_refs`, and `symondex_callers` (were `symdex_*`); the skill is `symondex`; release assets are `symondex-skill-<rid>.zip` and `symondex.<version>.nupkg`; stderr lines start with `symondex:`; the native library is `symondex_treesitter`; projects and namespaces are `SymonDex.*`. To move over, uninstall the `symdex` tool, install `symondex`, and update MCP client configs and any copied `skill/` folder. The index is unchanged (`.index/code.db`, same schema), so an existing index is reused as is.
- The repository moved to github.com/WMuhl/symondex; links in the README, package metadata, and docs point there (the old URLs redirect).
- CI runs the macOS leg of the build-and-test matrix, here and in the release workflow, on `macos-15-intel` instead of `macos-latest`, because arm64 hosted runners were repeatedly not acquired.

### Fixed

- `symondex mcp` no longer hangs on the first tool call in a git repository on Windows. The child `git` and `dotnet` processes inherited the server's stdin, which is the MCP client's pipe, and `git` blocked on it. Both now get their own stdin, closed at start.
- `.gitignore` is respected in a linked git worktree. There `.git` is a file, not a directory, so the scanner did not run `git ls-files` and indexed ignored and untracked output.
- A local build, `dotnet pack` without `-p:Version`, `symondex --version`, and the MCP `serverInfo.version` reported `0.1.0` instead of the released version. The version number now lives only in `VersionPrefix` in `Directory.Build.props` (2.0.0). The release workflow fails when the tag is not `v<VersionPrefix>` or `v<VersionPrefix>-<suffix>` and passes only the suffix, and a test keeps `VersionPrefix` equal to the newest release heading in this file.
- The MCP "no symbol matched" message names the `symondex_find` tool instead of the CLI command `symondex find`.
- The signature of an arrow function with destructured parameters, such as a React component `export const Button = ({ label }: Props) => {`, was cut at the first `{` (`export const Button = (`). It now runs up to the function body.

Files indexed before this version keep their old symbols until they change; `symondex rebuild` picks up the new declarations everywhere.

## [1.1.0] - 2026-12-02

### Added

- TypeScript and JavaScript call sites and identifier references (calls, `new`, optional calls, type names, JSX element names). `extends` and `implements` are stored as `implementation`.
- Python indexing for `.py` and `.pyi` through the vendored tree-sitter-python grammar (v0.25.0), including cross-file call sites matched by name.
- `grammars/GRAMMARS.md` and `src/Symdex.TreeSitter/scripts/vendor-grammar.ps1` / `vendor-grammar.sh`, which re-copy a grammar tag and print the commit and file list to record.
- `symdex mcp`, an MCP server on stdio, with client notes in `docs/mcp.md`. The server reports its assembly version. Tool calls refresh the index before answering.
- Packaging as a .NET global tool, package id `symdex`, with the tree-sitter library under `runtimes/<rid>/native/` for `win-x64`, `linux-x64`, `linux-arm64`, `osx-x64`, and `osx-arm64`.
- Release assets for those RIDs: a framework-dependent `symdex-skill-<rid>.zip` (publish output plus the `skill/` folder) and the `.nupkg`. The workflow pushes the package to nuget.org when `NUGET_API_KEY` is set.
- `skill/scripts/ensure-index.ps1` for Windows, beside the existing shell script.
- CI on Linux, Windows, and macOS, a package smoke job, and Dependabot for NuGet and GitHub Actions.
- Tests for `find`, `--limit`, and `--json`; repo-scanner ignore rules; incremental reindex; the Roslyn-to-tree-sitter fallback; the Python fixture; and the MCP server.

### Changed

- Target framework is `net10.0`. `global.json` pins the 10.0.100 SDK with `rollForward: latestFeature`. Release 1.0.0 targeted `net8.0` and SDK 8.0.423.
- `refs` and `callers` accept a C# name without its return type, with or without parameters (`IPaymentProcessor.Charge`, `PaymentProcessor.Charge(decimal)`), matched on a `.` boundary. A query that matches nothing prints a `symdex find` hint to stderr.
- When the repo root has no `.sln`, `.slnx`, or `.csproj`, the Roslyn feeder searches up to three levels down for a `.sln` or `.slnx` and names the one it chose on stderr.
- Multi-target C# projects are indexed once, using the highest target framework.
- The index schema is version 3, with unique indexes on symbols and refs and a `files.feeder` column naming the feeder that produced a file's rows. An existing `.index/code.db` is dropped and rebuilt the first time this version opens it.
- CLI parsing uses System.CommandLine 2.0.14. Release 1.0.0 used the 2.0 beta. Flags, text output, and the ambiguous-symbol exit code are unchanged.
- Release zips are framework-dependent and are not single-file. Release 1.0.0 published self-contained single-file zips for `linux-x64`, `osx-arm64`, and `win-x64`. Single-file publish leaves `Assembly.Location` empty, and the Roslyn feeder then cannot locate the SDK. See [docs/design-decisions.md](docs/design-decisions.md).

### Fixed

- The Linux/macOS native build defines `_POSIX_C_SOURCE`/`_DEFAULT_SOURCE` (and `_DARWIN_C_SOURCE` on macOS), as upstream tree-sitter does. Under plain `-std=c11`, `fdopen` was implicitly declared as returning `int` and `le16toh`/`be16toh` were left as undefined symbols in the shipped library; GCC 14 rejects the build outright. Linux links with `--no-undefined` so an unresolved symbol fails the build.
- Directories named `build`, `out`, `dist`, `bin`, or `obj` are no longer skipped at any depth inside a git work tree: `git ls-files` already leaves out gitignored output, so only `.git`, `.index`, and `node_modules` are skipped by name there. Outside git the heuristic list still applies, now matched case-sensitively, so `src/Build/` is indexed.
- The tree-sitter feeder no longer takes quadratic time in the number of symbols per file. A 1 MB generated file with about 52,000 functions took 170 s to index and now takes under 1 s. Container lookup is a sweep instead of a scan over all symbols, and leading doc comments are found from precomputed line offsets instead of re-decoding the file before every symbol.
- One unreadable or broken file no longer fails every command. A dangling symlink is skipped by the scanner, and a file that cannot be hashed is skipped with one `symdex:` warning line.
- Directory symlinks are not followed, so a symlink loop no longer crashes the non-git walk. A file symlink is indexed only when it resolves to a file inside the repository root.
- `git ls-files` runs with `core.fsmonitor=false`, and stderr of the child `git` and `dotnet` processes is read while stdout is, so neither can block on a full pipe.
- Files are no longer recorded as indexed when every feeder failed (for example a missing native library). They are retried on the next run.
- Indexing writes each language group in one SQLite transaction, so an interrupted run cannot leave a file marked indexed without its symbols. A large first index is several times faster.
- C# files that a compile error pushed to tree-sitter return to Roslyn once the project compiles again, on the next run that has a changed C# file. Before, only edited files did.
- C# files outside every project of the loaded solution are indexed by tree-sitter instead of being stored with no symbols.
- `Foo.cs` and `foo.cs` in one feed no longer crash the Roslyn feeder on a case-sensitive file system.
- The MCP server reloads its warm workspace when a document's file was deleted, or `Directory.Build.props`, `Directory.Build.targets`, `Directory.Packages.props`, or `obj/project.assets.json` changed.
- `--repo` with a path that does not exist exits 1 with `symdex: error: repository path '<path>' does not exist` instead of creating the directory. This applies to `symdex mcp` too.
- The `... +K more` count and the JSON `more` field are exact when more than 200 rows match. They were capped near 150 at the default limit.
- Roslyn opens a project with the SDK `dotnet --version` resolves in that repository. It previously registered the host process's MSBuild, so a repo restored by another SDK compiled with no reference assemblies and fell back to tree-sitter.
- `refs` and `callers` prefer an exact fully-qualified name. A query that matches an `fqname` no longer also matches a different symbol that has that string as its short name.
- Reindexing a changed C# file keeps its references to symbols declared in other files. They were deleted and not written back until a full rebuild.
- Multi-target C# projects no longer store each reference once per target framework.
- `find` treats `%`, `_`, and `\` as literal characters.
- `refs` returns no rows when the symbol key is missing. Binding a null key used to throw from Microsoft.Data.Sqlite.
- The Windows native build waits on `cl.exe` only. Waiting on the process tree stalled the build while MSVC's `vctip.exe` telemetry child was still running.
- `dotnet pack` on a distro-specific SDK (for example `ubuntu.24.04-x64`) puts the host tree-sitter library under the portable RID (`runtimes/linux-x64/native/`), where the tool and the smoke test look for it.
- Release: every tag runs the full CI test matrix before anything is built or published; the osx-x64 leg runs on `macos-15-intel` and osx-arm64 on `macos-15` (the `macos-13` and `macos-14` images are retired); release zips report the tag version, not `0.1.0`; tags with a `-` suffix are published as prereleases; a missing `NUGET_API_KEY` is a visible workflow warning.
- Benchmark harness: clones with `core.autocrlf=false`, refuses to delete a non-empty `-WorkRoot` it did not create, and runs on PowerShell 7 on Linux and macOS.

## [1.0.0] - 2026-07-25

### Added

- Per-repo SQLite index (`.index/code.db`) with an inline freshness check on every command.
- Roslyn feeder for C# (symbols, references, implementations) and a tree-sitter feeder for TypeScript, JavaScript, and C# when Roslyn cannot load the project.
- CLI commands `outline`, `find`, `refs`, `callers`, and `rebuild`, including `--repo`, `--json`, `--limit`, and `--solution`.
- Agent skill under `skill/`.
- Sample-repo tests, a build/test workflow, and a tag-triggered release workflow that published self-contained single-file zips.
- MIT license.

[Unreleased]: https://github.com/WMuhl/symondex/compare/v2.0.0...HEAD
[2.0.0]: https://github.com/WMuhl/symondex/compare/v1.1.0...v2.0.0
[1.1.0]: https://github.com/WMuhl/symondex/releases/tag/v1.1.0
