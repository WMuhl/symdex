using SymonDex.Cli.Commands;
using SymonDex.Core;
using SymonDex.Core.Feeding;
using SymonDex.TreeSitter;

namespace SymonDex.Tests;

/// <summary>Indexer behaviour when files or feeders misbehave: unreadable files, failed feeds,
/// interrupted writes.</summary>
public sealed class IndexerResilienceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("symondex-resilience-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void Unreadable_file_is_skipped_with_one_warning_line()
    {
        File.WriteAllText(Path.Combine(_root, "ok.ts"), "export const ok = 1;\n");
        var gone = new ScannedFile("gone.ts", Path.Combine(_root, "gone.ts"), Languages.TypeScript);
        var ok = new ScannedFile("ok.ts", Path.Combine(_root, "ok.ts"), Languages.TypeScript);
        var warnings = new List<string>();

        var hashed = Indexer.HashFiles([gone, ok], warnings);

        Assert.Equal("ok.ts", Assert.Single(hashed).File.RepoRelativePath);
        var warning = Assert.Single(warnings);
        Assert.StartsWith("symondex: skipping 'gone.ts': ", warning);
        Assert.DoesNotContain('\n', warning);
    }

    [Fact]
    public void Dangling_symlink_does_not_break_a_command()
    {
        Directory.CreateDirectory(Path.Combine(_root, "lib"));
        File.WriteAllText(Path.Combine(_root, "lib", "real.ts"), "export function realThing() {}\n");
        try
        {
            File.CreateSymbolicLink(Path.Combine(_root, "lib", "dangling.ts"), "/nonexistent/target.ts");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return; // symlinks unavailable on this host
        }

        var result = ConsoleCapture.Run(() => FindCommand.Run(_root, json: false, limit: 50, "realThing", kind: null, solution: null));

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("realThing", result.Stdout);
        Assert.DoesNotContain("symondex:", result.Stderr);
    }

    [Fact]
    public void Feeder_io_failure_warns_and_the_files_are_retried_next_run()
    {
        File.WriteAllText(Path.Combine(_root, "a.ts"), "export const a = 1;\n");
        using var db = IndexDatabase.OpenOrCreate(_root);
        var failing = new StubFeeder("stub", _ => throw new IOException("disk went away"));

        var first = new Indexer([failing]).EnsureFresh(_root, db);

        Assert.Contains(first.Warnings, w => w.StartsWith("symondex:", StringComparison.Ordinal) && w.Contains("disk went away"));
        Assert.Empty(db.GetAllFiles());

        var second = new Indexer([new TreeSitterFeeder()]).EnsureFresh(_root, db);
        Assert.Equal(1, second.ReindexedFileCount);
        Assert.Contains(db.Outline("a.ts"), s => s.Name == "a");
    }

    [Fact]
    public void Files_are_not_marked_indexed_when_every_feeder_fails()
    {
        File.WriteAllText(Path.Combine(_root, "a.ts"), "export const a = 1;\n");
        using var db = IndexDatabase.OpenOrCreate(_root);
        var broken = new StubFeeder("stub", _ => new FeederResult(false, "symondex: native library missing", new Dictionary<string, FileFeedResult>()));

        var first = new Indexer([broken]).EnsureFresh(_root, db);

        Assert.Equal(0, first.ReindexedFileCount);
        Assert.Contains("symondex: native library missing", first.Warnings);
        Assert.Empty(db.GetAllFiles());

        // Once a feeder works the file is indexed; it was never recorded as done.
        var second = new Indexer([new TreeSitterFeeder()]).EnsureFresh(_root, db);
        Assert.Equal(1, second.ReindexedFileCount);
        Assert.Contains(db.Outline("a.ts"), s => s.Name == "a");
    }

    [Fact]
    public void Failed_feed_of_a_changed_file_keeps_the_old_rows_and_hash_for_a_retry()
    {
        var path = Path.Combine(_root, "a.ts");
        File.WriteAllText(path, "export const before = 1;\n");
        using var db = IndexDatabase.OpenOrCreate(_root);
        new Indexer([new TreeSitterFeeder()]).EnsureFresh(_root, db);
        var oldHash = db.GetAllFiles()["a.ts"].Hash;

        File.WriteAllText(path, "export const after = 1;\n");
        var broken = new StubFeeder("stub", _ => new FeederResult(false, "symondex: nope", new Dictionary<string, FileFeedResult>()));
        new Indexer([broken]).EnsureFresh(_root, db);

        Assert.Equal(oldHash, db.GetAllFiles()["a.ts"].Hash);
        Assert.Contains(db.Outline("a.ts"), s => s.Name == "before");

        var retried = new Indexer([new TreeSitterFeeder()]).EnsureFresh(_root, db);
        Assert.Equal(1, retried.ReindexedFileCount);
        Assert.Contains(db.Outline("a.ts"), s => s.Name == "after");
        Assert.DoesNotContain(db.Outline("a.ts"), s => s.Name == "before");
    }

    [Fact]
    public void A_write_failing_midway_rolls_back_the_whole_language_group()
    {
        File.WriteAllText(Path.Combine(_root, "a.ts"), "export const a = 1;\n");
        File.WriteAllText(Path.Combine(_root, "b.ts"), "export const b = 1;\n");
        using var db = IndexDatabase.OpenOrCreate(_root);
        var feeder = new StubFeeder("stub", request =>
        {
            var results = request.ChangedFiles.ToDictionary(
                f => f.RepoRelativePath,
                f => new FileFeedResult(
                    // A null name cannot be stored; the first file is written, the second throws.
                    [new SymbolRow(f.RepoRelativePath == "a.ts" ? "A" : null!, null, SymbolKinds.Export, null, null, 1, 1, null)],
                    []));
            return new FeederResult(true, null, results);
        });

        Assert.ThrowsAny<Exception>(() => new Indexer([feeder]).EnsureFresh(_root, db));

        Assert.Empty(db.GetAllFiles());
        Assert.Empty(db.Outline("a.ts"));

        // The connection is still usable and the next run starts clean.
        var recovered = new Indexer([new TreeSitterFeeder()]).EnsureFresh(_root, db);
        Assert.Equal(2, recovered.ReindexedFileCount);
    }

    private sealed class StubFeeder(string name, Func<FeedRequest, FeederResult> feed) : ISymbolFeeder
    {
        public string Name => name;

        public bool CanHandle(string language) => true;

        public FeederResult Feed(FeedRequest request) => feed(request);
    }
}
