using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;
using SymonDex.Core;
using SymonDex.Core.Feeding;

namespace SymonDex.Roslyn;

/// <summary>
/// Holds one MSBuild workspace for repeated feeds of the same solution. Changed documents
/// are re-read from disk onto the open solution; the solution is reopened when the project
/// graph changes or a changed file is not already a document.
/// </summary>
internal sealed class RoslynWorkspaceSession : IDisposable
{
    private readonly Dictionary<string, DateTime> _stamps = new(FilePathComparer.Comparer);
    private MSBuildWorkspace? _workspace;
    private Solution? _solution;
    private string? _solutionPath;

    public FeederResult Feed(FeedRequest request)
    {
        var solutionPath = SolutionResolver.Resolve(request.RepoRoot, request.SolutionPath, out var resolveWarning);
        if (solutionPath is null)
        {
            return RoslynWorkspaceIndexer.Fail(resolveWarning ?? "symondex: could not resolve a .sln/.csproj.");
        }

        solutionPath = Path.GetFullPath(solutionPath);
        if (TryReuse(solutionPath, request, out var updated))
        {
            _solution = updated;
            return RoslynWorkspaceIndexer.Index(updated!, request, note: null);
        }

        return OpenFresh(request, solutionPath);
    }

    public void Dispose() => Reset();

    private FeederResult OpenFresh(FeedRequest request, string solutionPath)
    {
        Reset();
        var opened = RoslynWorkspaceIndexer.TryOpen(request);
        if (opened.Failure is not null)
        {
            return opened.Failure;
        }

        _workspace = opened.Workspace;
        _solution = opened.Solution;
        _solutionPath = solutionPath;
        Remember(solutionPath, opened.Solution!);
        return RoslynWorkspaceIndexer.Index(opened.Solution!, request, opened.Note);
    }

    private bool TryReuse(string solutionPath, FeedRequest request, out Solution? updated)
    {
        updated = null;
        if (_solution is null || _solutionPath is null || _workspace is null)
        {
            return false;
        }

        if (!string.Equals(_solutionPath, solutionPath, FilePathComparer.Comparison) || !StampsMatch())
        {
            return false;
        }

        var documents = _solution.Projects
            .SelectMany(p => p.Documents)
            .Where(d => d.FilePath is not null)
            .GroupBy(d => Path.GetFullPath(d.FilePath!), FilePathComparer.Comparer)
            .ToDictionary(g => g.Key, g => g.First().Id, FilePathComparer.Comparer);

        // Only text edits can be applied to the open solution. A document whose file is gone
        // would stay in it with its old text, so a deletion needs a reload.
        if (documents.Keys.Any(path => !File.Exists(path)))
        {
            return false;
        }

        var next = _solution;
        foreach (var file in request.ChangedFiles)
        {
            // A new file, or one no project includes yet, is not in the solution: reload.
            var fullPath = Path.GetFullPath(file.AbsolutePath);
            if (!documents.TryGetValue(fullPath, out var documentId))
            {
                return false;
            }

            next = next.WithDocumentText(documentId, SourceText.From(File.ReadAllText(fullPath)));
        }

        updated = next;
        return true;
    }

    // Files whose change, creation, or removal alters the project graph or its references.
    // Missing files are stamped too (as the default timestamp), so one appearing later is noticed.
    private void Remember(string solutionPath, Solution solution)
    {
        _stamps.Clear();
        Stamp(solutionPath);
        foreach (var project in solution.Projects)
        {
            if (project.FilePath is null)
            {
                continue;
            }

            var fullPath = Path.GetFullPath(project.FilePath);
            Stamp(fullPath);

            var projectDir = Path.GetDirectoryName(fullPath)!;
            Stamp(Path.Combine(projectDir, "obj", "project.assets.json"));
            for (var dir = projectDir; dir is not null; dir = Path.GetDirectoryName(dir))
            {
                foreach (var name in SharedBuildFiles)
                {
                    Stamp(Path.Combine(dir, name));
                }
            }
        }
    }

    private static readonly string[] SharedBuildFiles =
        ["Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props"];

    private void Stamp(string path) => _stamps[path] = File.GetLastWriteTimeUtc(path);

    private bool StampsMatch()
    {
        if (_stamps.Count == 0)
        {
            return false;
        }

        // GetLastWriteTimeUtc returns a fixed value for a missing file, so a stamped file that was
        // created or deleted since compares unequal like one that was edited.
        return _stamps.All(pair => File.GetLastWriteTimeUtc(pair.Key) == pair.Value);
    }

    private void Reset()
    {
        _workspace?.Dispose();
        _workspace = null;
        _solution = null;
        _solutionPath = null;
        _stamps.Clear();
    }
}
