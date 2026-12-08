using SymonDex.Core.Feeding;

namespace SymonDex.Core;

public sealed record IndexRunResult(int ReindexedFileCount, IReadOnlyList<string> Warnings);

/// <summary>
/// Ties freshness checking to feeders: hashes candidate files, diffs against the database,
/// and re-runs only the feeders needed to cover added/changed/deleted files.
/// </summary>
public sealed class Indexer(IReadOnlyList<ISymbolFeeder> feeders)
{
    private static readonly HashSet<string> EmptyIdentities = new(StringComparer.Ordinal);

    internal readonly record struct HashedFile(ScannedFile File, string Hash);

    public IndexRunResult EnsureFresh(string repoRoot, IndexDatabase db, string? solutionPath = null)
    {
        var warnings = new List<string>();
        var hashed = HashFiles(RepoScanner.Scan(repoRoot), warnings);
        var hashedByPath = hashed.ToDictionary(h => h.File.RepoRelativePath, StringComparer.Ordinal);

        var existing = db.GetAllFiles();

        var changed = new List<ScannedFile>();
        foreach (var h in hashed)
        {
            if (!existing.TryGetValue(h.File.RepoRelativePath, out var existingRecord) || existingRecord.Hash != h.Hash)
            {
                changed.Add(h.File);
            }
        }

        // A file that could not be read this run is absent from hashedByPath, so it is dropped
        // from the index like a deleted one rather than left with rows for stale content.
        var deletedPaths = existing.Keys.Where(p => !hashedByPath.ContainsKey(p)).ToList();

        var reindexedCount = 0;
        var identities = changed.Count > 0 || deletedPaths.Count > 0
            ? db.GetSymbolIdentities()
            : null;

        var externalRefsStale = false;
        db.InTransaction(() =>
        {
            foreach (var path in deletedPaths)
            {
                if (identities is not null
                    && identities.TryGetValue(path, out var keys)
                    && keys.Count > 0
                    && existing.TryGetValue(path, out var record)
                    && record.Lang == Languages.CSharp)
                {
                    externalRefsStale = true;
                }

                db.DeleteFile(path);
                reindexedCount++;
            }
        });

        var deleted = deletedPaths.ToHashSet(StringComparer.Ordinal);
        var live = new Dictionary<string, FileRecord>(FilePathComparer.Comparer);
        foreach (var (path, record) in existing)
        {
            if (!deleted.Contains(path))
            {
                live[path] = record;
            }
        }

        var fedLanguages = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in changed.GroupBy(f => f.Lang))
        {
            fedLanguages.Add(group.Key);
            reindexedCount += FeedLanguage(
                repoRoot,
                db,
                solutionPath,
                warnings,
                hashedByPath,
                identities,
                live,
                group.Key,
                group.ToList(),
                externalRefsStale && group.Key == Languages.CSharp);
        }

        if (externalRefsStale && !fedLanguages.Contains(Languages.CSharp))
        {
            FeedLanguage(
                repoRoot,
                db,
                solutionPath,
                warnings,
                hashedByPath,
                identities,
                live,
                Languages.CSharp,
                [],
                externalRefsStale: true);
        }

        return new IndexRunResult(reindexedCount, warnings);
    }

    // A file that cannot be read (permissions, vanished since the scan) is skipped with one
    // warning line; one bad file must not take down every command.
    internal static List<HashedFile> HashFiles(IReadOnlyList<ScannedFile> scanned, List<string> warnings)
    {
        var hashed = new List<HashedFile>(scanned.Count);
        foreach (var file in scanned)
        {
            try
            {
                hashed.Add(new HashedFile(file, FileHasher.HashFile(file.AbsolutePath)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"symondex: skipping '{file.RepoRelativePath}': {FirstLine(ex.Message)}");
            }
        }

        return hashed;
    }

    private static string FirstLine(string text) =>
        text.Split('\r', '\n')[0];

    private int FeedLanguage(
        string repoRoot,
        IndexDatabase db,
        string? solutionPath,
        List<string> warnings,
        Dictionary<string, HashedFile> hashedByPath,
        Dictionary<string, HashSet<string>>? identities,
        Dictionary<string, FileRecord> live,
        string language,
        List<ScannedFile> changedFiles,
        bool externalRefsStale)
    {
        var retry = FallbackFedFiles(language, changedFiles, hashedByPath, live);
        var files = changedFiles.Concat(retry).ToList();

        var previous = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            previous[file.RepoRelativePath] = identities is not null && identities.TryGetValue(file.RepoRelativePath, out var keys)
                ? keys
                : EmptyIdentities;
        }

        var outcome = FeedWithFallback(
            repoRoot, language, files, retry.Count, solutionPath, warnings, previous, externalRefsStale);

        var fedPaths = new HashSet<string>(files.Select(f => f.RepoRelativePath), StringComparer.Ordinal);
        var count = 0;

        // One transaction for the whole language group: a crash cannot leave a file recorded as
        // indexed (hash stored) without its symbol rows.
        db.InTransaction(() =>
        {
            foreach (var file in files)
            {
                // No feeder produced rows: leave the old hash (or no row) so the next run retries.
                if (!outcome.Files.TryGetValue(file.RepoRelativePath, out var fed))
                {
                    continue;
                }

                var fileId = db.UpsertFile(
                    file.RepoRelativePath,
                    hashedByPath[file.RepoRelativePath].Hash,
                    language,
                    DateTime.UtcNow.ToString("O"),
                    fed.Feeder);
                db.ReplaceSymbolsAndRefs(fileId, fed.Result.Symbols, fed.Result.Refs);
                count++;
            }

            foreach (var (path, feedResult) in outcome.External)
            {
                if (fedPaths.Contains(path) || !live.TryGetValue(path, out var record))
                {
                    continue;
                }

                db.ReplaceRefs(record.Id, feedResult.Refs);
            }
        });

        return count;
    }

    /// <summary>
    /// Unchanged files of the language whose rows came from a fallback feeder (not the first one
    /// that handles the language). They are offered to the preferred feeder again, so a project
    /// that failed to compile once and was fixed regains full-fidelity rows. Only done when the
    /// language has a changed file: a project that stays broken costs one failed preferred-feeder
    /// attempt per edit (the attempt that edit needed anyway), never a re-parse of every file.
    /// </summary>
    private List<ScannedFile> FallbackFedFiles(
        string language,
        List<ScannedFile> changedFiles,
        Dictionary<string, HashedFile> hashedByPath,
        Dictionary<string, FileRecord> live)
    {
        var preferred = feeders.FirstOrDefault(f => f.CanHandle(language));
        if (preferred is null || changedFiles.Count == 0)
        {
            return [];
        }

        var changedSet = changedFiles.Select(f => f.RepoRelativePath).ToHashSet(StringComparer.Ordinal);
        return live.Values
            .Where(r => r.Lang == language && r.Feeder != preferred.Name && !changedSet.Contains(r.Path))
            .Select(r => hashedByPath.TryGetValue(r.Path, out var h) ? h.File : null)
            .OfType<ScannedFile>()
            .ToList();
    }

    private sealed record FedFile(FileFeedResult Result, string Feeder);

    /// <param name="Files">Rows for each requested file that some feeder handled.</param>
    /// <param name="External">Reference rows a feeder returned for files it was not asked about.</param>
    private sealed record FeedOutcome(
        Dictionary<string, FedFile> Files,
        Dictionary<string, FileFeedResult> External);

    /// <summary>
    /// Offers the files to each feeder for the language in turn. A feeder that fails, or succeeds
    /// without a result for a file, passes that file to the next one. The first feeder also gets
    /// the <paramref name="retryCount"/> trailing files (see <see cref="FallbackFedFiles"/>);
    /// later feeders never do, so a failed preferred attempt leaves those files as they were.
    /// </summary>
    private FeedOutcome FeedWithFallback(
        string repoRoot,
        string language,
        List<ScannedFile> files,
        int retryCount,
        string? solutionPath,
        List<string> warnings,
        IReadOnlyDictionary<string, HashSet<string>> previousSymbolIdentities,
        bool externalRefsStale)
    {
        var outcome = new FeedOutcome(
            new Dictionary<string, FedFile>(StringComparer.Ordinal),
            new Dictionary<string, FileFeedResult>(StringComparer.Ordinal));
        var remaining = files;
        var first = true;

        foreach (var feeder in feeders.Where(f => f.CanHandle(language)))
        {
            if (!first && remaining.Count == 0)
            {
                break;
            }

            var request = new FeedRequest(repoRoot, remaining, solutionPath, previousSymbolIdentities, externalRefsStale);
            var result = TryFeed(feeder, request);
            if (first)
            {
                remaining = remaining.Take(remaining.Count - retryCount).ToList();
                first = false;
            }

            if (result.Warning is not null)
            {
                warnings.Add(result.Warning);
            }

            if (!result.Success)
            {
                continue;
            }

            var requested = request.ChangedFiles.Select(f => f.RepoRelativePath).ToHashSet(StringComparer.Ordinal);
            foreach (var (path, feedResult) in result.ResultsByFile)
            {
                if (requested.Contains(path))
                {
                    outcome.Files[path] = new FedFile(feedResult, feeder.Name);
                }
                else
                {
                    outcome.External[path] = feedResult;
                }
            }

            remaining = remaining.Where(f => !outcome.Files.ContainsKey(f.RepoRelativePath)).ToList();
        }

        return outcome;
    }

    private static FeederResult TryFeed(ISymbolFeeder feeder, FeedRequest request)
    {
        try
        {
            return feeder.Feed(request);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A file became unreadable between hashing and parsing. Nothing is recorded for
            // this group, so the next run tries again.
            return new FeederResult(
                false,
                $"symondex: {feeder.Name} could not read a file ({FirstLine(ex.Message)}); will retry on the next run.",
                new Dictionary<string, FileFeedResult>());
        }
    }
}
