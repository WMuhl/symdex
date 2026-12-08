using SymonDex.Core;

namespace SymonDex.Cli.Commands;

internal static class OutlineCommand
{
    public static int Run(string repo, bool json, int limit, string file, string? solution)
    {
        var repoRoot = Path.GetFullPath(repo);
        using var db = IndexerFactory.EnsureFreshAndOpen(repoRoot, solution);

        var relativePath = PathUtil.ToRepoRelative(repoRoot, file);
        var symbols = db.Outline(relativePath);

        OutputWriter.WriteRecords(
            symbols,
            limit,
            json,
            s => $"{s.Kind} {s.Name} {s.Signature} :{s.StartLine}-{s.EndLine}",
            s => new { s.Kind, s.Name, s.Signature, s.StartLine, s.EndLine });

        if (symbols.Count == 0)
        {
            Console.Error.WriteLine($"symondex: {EmptyOutlineReason(db, relativePath)}");
        }

        return 0;
    }

    /// <summary>Why an outline came back empty: the file is indexed but declares nothing symondex
    /// lists (for example a C# file of top-level statements), or it is not in the index at all.</summary>
    public static string EmptyOutlineReason(IndexDatabase db, string relativePath) =>
        db.HasFile(relativePath)
            ? $"'{relativePath}' is indexed but declares no symbols. Top-level statements and other code outside a type or function are not outlined."
            : $"'{relativePath}' is not in the index. Pass the repo-relative or absolute path of a supported source file that git does not ignore.";
}
