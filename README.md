# SymonDex

[![CI](https://github.com/WMuhl/symondex/actions/workflows/ci.yml/badge.svg)](https://github.com/WMuhl/symondex/actions/workflows/ci.yml)
[![Release](https://img.shields.io/github/v/release/WMuhl/symondex)](https://github.com/WMuhl/symondex/releases/latest)
[![License: MIT](https://img.shields.io/github/license/WMuhl/symondex)](LICENSE)

SymonDex (`symondex`) is a local code index for coding agents. It stores symbols and reference sites for one repository in a SQLite file, and answers where a name is defined or used. The agent can then open a line range instead of grepping and reading whole files, which is less context to put in a prompt. The index stays in `.index/code.db` on the machine that has the checkout. symondex has no telemetry and does not upload source or the index.

SymonDex was called symdex up to release 1.1.0. Moving from symdex:

- Tool: `dotnet tool uninstall -g symdex`, then install `symondex`. The command is now `symondex`.
- MCP: point the client config at `symondex mcp` and rename the server entry to `symondex`. The tools are `symondex_outline`, `symondex_find`, `symondex_refs`, and `symondex_callers`.
- Skill: replace the old `skill/` folder; the skill is named `symondex`.
- Index: nothing to do. The database is still `.index/code.db` with the same schema, so an existing index keeps working.

## Quick start

The package id is `symondex`. It is not on nuget.org yet: [the release workflow](.github/workflows/release.yml) pushes there only when the `NUGET_API_KEY` secret is set.

**Global tool, once that push has happened:**

```bash
dotnet tool install -g symondex
```

**From a downloaded `.nupkg`.** Releases attach `symondex.<version>.nupkg`. Put the file in a directory and install from that directory (this form works before the package is on nuget.org):

```bash
dotnet tool install -g symondex --add-source <directory-containing-the-nupkg> --version <version>
```

**From a release zip.** The same workflow builds `symondex-skill-<rid>.zip` for `linux-x64`, `linux-arm64`, `osx-x64`, `osx-arm64`, and `win-x64`. Each zip is a framework-dependent publish (not a single file) plus the `skill/` folder, with the tree-sitter library next to the executable. Unzip it and run `symondex` (`symondex.exe` on Windows). The .NET 10 runtime is enough to start that binary. Semantic C# indexing still needs the SDK in the table below.

**From this checkout** (the `--` keeps `dotnet run` from treating the symondex arguments as its own):

```bash
dotnet run --project src/SymonDex.Cli -- find <name> --repo <path-to-repo>
```

Building needs the .NET 10 SDK and a C compiler. See [Building](#building).

Then, in the repository you want to index:

```bash
symondex find <name>
```

The first command creates `.index/code.db` and prints `reindexed N files` on stderr. Later commands reuse the file and reindex only what changed. Add `.index/` to that repository's `.gitignore`.

C# results that name a specific method or an implementing type need a project Roslyn can open. See the table below.

## Use it with your agent

### MCP

`symondex mcp` is an MCP server on stdio. Client setup for Cursor, Claude Code, VS Code, and Codex is in [docs/mcp.md](docs/mcp.md).

Claude Code:

```bash
claude mcp add symondex -- symondex mcp
```

Cursor, in `.cursor/mcp.json`:

```json
{
  "mcpServers": {
    "symondex": {
      "command": "symondex",
      "args": ["mcp"]
    }
  }
}
```

### Skill

[skill/SKILL.md](skill/SKILL.md) tells an agent to call the CLI before grepping. `skill/scripts/ensure-index.sh` and `skill/scripts/ensure-index.ps1` run one `find` so the index exists. Release zips place `skill/` next to the `symondex` binary, which is the first place those scripts look.

## Supported languages

| Language | Extensions | Engine | What `refs` / `callers` mean | Requirements |
| --- | --- | --- | --- | --- |
| C# | `.cs` | Roslyn (semantic). Tree-sitter if the project cannot be opened or has compile errors. | Roslyn binds the symbol. `refs` lists references and implementations. `callers` lists calls and other references to that symbol. Fully-qualified names look like `SampleLib.IPaymentProcessor` and `System.Decimal SampleLib.IPaymentProcessor.Charge(System.Decimal)`. A short name that matches more than one of those exits 2. The tree-sitter fallback stores no fully-qualified name, and its C# query records `using` directives, not call sites. | One `.sln`/`.slnx` at the repo root, or a single `.csproj` there. If the root has neither, symondex uses the one `.sln`/`.slnx` it finds up to three directories down and names it on stderr. Pass `--solution` to choose another. The .NET SDK that `dotnet --version` prints in that repo must be installed. A project with package references has to be restored first (`dotnet restore`); an unrestored `PackageReference` fails the workspace load and that run uses tree-sitter. An SDK project with no package references can load without restore. |
| TypeScript | `.ts`, `.mts`, `.cts`, `.tsx` | tree-sitter. `.ts`, `.mts`, and `.cts` use the typescript grammar. `.tsx` uses the tsx grammar. | Name match, including across files: calls (`foo()`, `obj.foo()`, `new Foo()`, `obj?.foo()`), imports, type names, JSX element names, and other identifiers. `extends` and `implements` are kind `implementation`. Two definitions of the same name share one key. In the sample repo, `refs helper` is the import on `ts/math.ts:1` and the call inside `add`. | The tree-sitter library shipped with the tool or built with symondex. |
| JavaScript | `.js`, `.mjs`, `.cjs`, `.jsx` | tree-sitter. `.js`, `.mjs`, and `.cjs` use the typescript grammar. `.jsx` uses the tsx grammar. A separate JavaScript grammar is not vendored. | Same as TypeScript. | Same as TypeScript. |
| Python | `.py`, `.pyi` | tree-sitter | Name match, including across files: calls, imports, and other identifiers with that text. Two definitions of the same name share one key. Module-level assignments are stored as kind `export` (the sample's `PI`). | Same as TypeScript. |

Any compile error in a C# project, or a workspace that does not load, indexes the changed `.cs` files with tree-sitter for that run and writes a `symondex:` warning on stderr.

## Commands

`outline`, `find`, `refs`, and `callers` take `--repo <path>` (default: the current directory), `--json` (one JSON object per line), `--limit <n>` (default 50, clamped to 1 through 200), and `--solution <path>` (passed through to the C# feeder). `rebuild` takes `--repo`, `--json`, and `--solution`. `symondex --help` lists them. `refs` and `callers` exit 2 when the name is ambiguous. An unknown name prints nothing on stdout, a one-line `symondex: no symbol matched` hint on stderr, and exits 0.

The examples are real output from `tests/fixtures/sample-repo` (C# and TypeScript, restored with `dotnet restore`) and `tests/fixtures/python-sample`. Paths in the output are relative to that fixture. Stderr is omitted; the first command also prints `reindexed N files` there.

`outline` lists the symbols declared in one file. Signatures do not include bodies.

```bash
symondex outline csharp/SampleLib/PaymentProcessor.cs
```

```text
class PaymentProcessor class PaymentProcessor :4-11
method Charge public decimal Charge(decimal amount) :7-10
```

`find` searches names and fully-qualified names by substring, and the same fields plus doc comments through a full-text prefix. `--kind` keeps one kind: `class`, `interface`, `struct`, `enum`, `delegate`, `method`, `property`, `field`, `function`, `export`, or `type`. A C# `record` is a `class` and a `record struct` a `struct`.

```bash
symondex find IPaymentProcessor --kind interface
```

```text
interface SampleLib.IPaymentProcessor interface IPaymentProcessor csharp/SampleLib/IPaymentProcessor.cs:4-8
```

`symondex find payments` returns that same interface, because its summary is "Processes payments." Without `--kind`, `find IPaymentProcessor` also returns the field and constructor on `CheckoutService` whose fully-qualified names contain that text, and `IPaymentProcessor.Charge`.

`refs` lists reference sites for one symbol.

```bash
symondex refs IPaymentProcessor
```

```text
SampleLib.IPaymentProcessor
reference csharp/SampleLib/CheckoutService.cs:6
reference csharp/SampleLib/CheckoutService.cs:9
implementation csharp/SampleLib/PaymentProcessor.cs:4
reference csharp/SampleLib/PaymentProcessor.cs:4
```

`callers` is the same lookup limited to kinds `call` and `reference`. Pass the fully-qualified name when the short name matches more than one symbol. The short name `Charge` exits 2 and prints both candidates on stderr:

```text
ambiguous symbol 'Charge', candidates:
  System.Decimal SampleLib.IPaymentProcessor.Charge(System.Decimal)
  System.Decimal SampleLib.PaymentProcessor.Charge(System.Decimal)
```

```bash
symondex callers "System.Decimal SampleLib.IPaymentProcessor.Charge(System.Decimal)"
```

```text
System.Decimal SampleLib.IPaymentProcessor.Charge(System.Decimal)
call csharp/SampleLib/CheckoutService.cs:17
```

With `--json`, that `refs` query is:

```text
{"symbol":"SampleLib.IPaymentProcessor"}
{"kind":"reference","filePath":"csharp/SampleLib/CheckoutService.cs","line":6}
{"kind":"reference","filePath":"csharp/SampleLib/CheckoutService.cs","line":9}
{"kind":"implementation","filePath":"csharp/SampleLib/PaymentProcessor.cs","line":4}
{"kind":"reference","filePath":"csharp/SampleLib/PaymentProcessor.cs","line":4}
```

An ambiguous `--json` query prints one object on stdout (`ambiguous`, `query`, `candidates`) and still exits 2. Past `--limit`, a text query adds a line `... +K more (narrow the query)`; JSON adds `{"truncated":true,"more":K}`.

In the Python fixture, `callers` follows the name across files. The import is a `reference`; the calls are `call`:

```bash
symondex callers helper
```

```text
helper
reference app.py:1
call app.py:5
call calc.py:16
```

In the TypeScript sample the same command is the import and the call inside `add`:

```bash
symondex callers helper
```

```text
helper
reference ts/math.ts:1
call ts/math.ts:5
```

`rebuild` deletes the database and indexes every candidate file again. On the C# sample that prints `rebuilt index: 5 files indexed`. Ordinary queries do not need it.

`mcp` serves the same queries over MCP. It takes `--repo` and `--solution` and does not take a symbol on the command line. See [docs/mcp.md](docs/mcp.md).

## How it works

Each repository gets its own SQLite database at `.index/code.db` (tables `files`, `symbols`, `refs`, and an FTS index `symbols_fts`). Every command hashes the files it would index, compares the hashes to the `files` table, and reindexes only added, changed, and deleted files before it answers.

Discovery uses `git ls-files` when the directory is inside a git work tree, so gitignored files are left out; there, only `.git`, `.index`, and `node_modules` are skipped by name, and a tracked folder such as `src/Build/` is indexed. Outside git, common output directories (`bin`, `obj`, `dist`, `out`, `build`, `node_modules`, Python virtualenv and cache folders, and others) are skipped by exact, case-sensitive name. Files larger than 1 MB are skipped either way.

C# is offered to Roslyn first. Roslyn loads the whole solution, which is what cross-file references need, and writes rows only for the files that changed. If that load fails, or any project in the solution has a compile error, those `.cs` files are parsed with tree-sitter instead. TypeScript, JavaScript, and Python are tree-sitter only. The grammars are vendored; provenance is in [src/SymonDex.TreeSitter/grammars/GRAMMARS.md](src/SymonDex.TreeSitter/grammars/GRAMMARS.md).

If several `.sln`/`.slnx` files sit at the repo root (or, with none at the root, more than one within three directories down), pass `--solution`. The same applies when there is no solution and more than one `.csproj` at the root.

## Compared with other indexes

**universal-ctags** writes a tags file of definitions for many languages, with no NuGet restore and no language server. symondex covers C#, TypeScript, JavaScript, and Python. On a restored C# project it can name the implementing type and the call site; ctags stays the wider list of definitions.

**LSP-based agent tools** (for example Serena) ask a language server, so they can use that compiler's model and often edit or hover as well. They need the server installed and the project loaded for the session. symondex answers `outline`, `find`, `refs`, and `callers` from a SQLite file. The process exits after a CLI query, or stays up only while an MCP client holds `symondex mcp`.

**Sourcegraph and SCIP indexers** are built for search across many repositories, usually as a service. SCIP is an interchange format for precise facts. symondex stores one repo in `.index/code.db` on the local disk. It does not read or write SCIP.

**ripgrep** (and grep) finds text in every language, including strings and comments. symondex returns symbol records for the extensions in the table. A string literal, or a language symondex does not parse, is still a grep query.

## Benchmarks

22 scripted questions ("where is X defined", "who calls Y", "what is in file Z") across three pinned
repos: Humanizer (C#, Roslyn), zod (TypeScript), and requests (Python). The "agent" is a fixed rule,
not a model, and tokens are estimated as bytes/4. Results from the
[2026-11-03 run](bench/results/2026-11-03.json):

| Measure | symondex | grep, then open the first 5 files hit | grep output only |
| --- | --- | --- | --- |
| Context bytes, all 22 questions | 47,660 | 2,357,421 (symondex is 2%) | 197,290 (symondex is 24%) |
| Questions where symondex used fewer bytes | | 20 of 22 | 10 of 22 |
| Mean precision of reported locations | 0.85 (0.82 counting the empty answer as 0) | 0.36 | 0.36 |
| Mean recall | 0.95 | 1.00 (by construction, see below) | 1.00 |

How to read this:

- The symondex column includes the bytes of the line spans an agent would then open (up to 20 spans,
  12 lines each). The grep columns bound the baseline from both sides: an agent that opens whole files
  to understand hits pays the middle column; one that answers from `file:line` hits alone pays the
  right-hand one, but gets roughly two false hits for every real one (string literals, comments,
  docs, unrelated same-name symbols).
- Where grep output alone is already small and precise, symondex is comparable or larger. Outlines of
  small files also cost more than reading the file.
- Grep's recall is 1.00 because every expected line was chosen to contain the grepped string; it is
  not a measured advantage. symondex missed one question entirely (callers of `ToFullWords`: that run
  loaded only the library project and the calls live in the tests).
- Byte counts were taken on Windows (CRLF output and checkouts), which adds 1 to 3% versus Linux/macOS.
  Conclusions do not change.

Methodology, scoring rules, latency, and per-question rows are in [bench/README.md](bench/README.md).

## Building

Install the .NET 10 SDK. `global.json` requests 10.0.100 and rolls forward to the latest 10.0 feature band. The tree-sitter library is compiled with MSVC on Windows (Visual Studio Build Tools, including the C++ tools) and with `cc`, `clang`, or `gcc` on Linux and macOS. If no compiler is found, the build still succeeds and tree-sitter languages come back empty. [CONTRIBUTING.md](CONTRIBUTING.md) has the per-OS setup.

```bash
dotnet build symondex.sln
dotnet test symondex.sln
```

## Design decisions

The choices that look accidental, including which SDK Roslyn loads and why the published tool is not a single file, are written up in [docs/design-decisions.md](docs/design-decisions.md).

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md). Behavior changes are described in [CHANGELOG.md](CHANGELOG.md). Vulnerability reports go through [SECURITY.md](SECURITY.md). The code of conduct is [CODE_OF_CONDUCT.md](CODE_OF_CONDUCT.md).

## License

MIT. See [LICENSE](LICENSE). The vendored tree-sitter runtime and grammars are MIT; the versions are recorded in [src/SymonDex.TreeSitter/grammars/GRAMMARS.md](src/SymonDex.TreeSitter/grammars/GRAMMARS.md).
