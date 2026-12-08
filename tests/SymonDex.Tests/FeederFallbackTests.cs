using SymonDex.Core;
using SymonDex.Roslyn;
using SymonDex.TreeSitter;

namespace SymonDex.Tests;

[Collection(SampleRepoCollection.Name)]
public sealed class FeederFallbackTests(RestoredSampleRepoFixture fixture)
{
    private static Indexer CreateIndexer() => new([new RoslynFeeder(), new TreeSitterFeeder()]);

    [Fact]
    public void Csharp_files_return_to_roslyn_once_a_compile_error_is_fixed()
    {
        var root = fixture.CreateIsolatedCopy();
        try
        {
            using var db = IndexDatabase.OpenOrCreate(root);
            var indexer = CreateIndexer();
            indexer.EnsureFresh(root, db);
            Assert.All(CSharpFiles(db), f => Assert.Equal("roslyn", f.Feeder));

            var broken = Path.Combine(root, "csharp", "SampleLib", "Broken.cs");
            File.WriteAllText(broken, "namespace SampleLib;\npublic class Broken { int M() => missing; }\n");
            var degraded = indexer.EnsureFresh(root, db);
            Assert.Contains(degraded.Warnings, w => w.Contains("compile error", StringComparison.Ordinal));
            Assert.Equal("tree-sitter", db.GetAllFiles()["csharp/SampleLib/Broken.cs"].Feeder);

            // Still broken: another edit must keep working, and must not touch rows of files it did not change.
            File.AppendAllText(broken, "// still broken\n");
            Assert.Contains(indexer.EnsureFresh(root, db).Warnings, w => w.Contains("compile error", StringComparison.Ordinal));

            File.WriteAllText(broken, "namespace SampleLib;\npublic class Broken { }\n");
            var recovered = indexer.EnsureFresh(root, db);

            Assert.Empty(recovered.Warnings);
            Assert.All(CSharpFiles(db), f => Assert.Equal("roslyn", f.Feeder));
            Assert.NotEmpty(db.RefsFor("SampleLib.IPaymentProcessor", kindFilter: null, 50));
            Assert.Contains(
                db.Outline("csharp/SampleLib/IPaymentProcessor.cs"),
                s => s.FqName == "SampleLib.IPaymentProcessor");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Csharp_file_outside_every_project_is_indexed_by_tree_sitter()
    {
        var root = fixture.CreateIsolatedCopy();
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "tools"));
            File.WriteAllText(Path.Combine(root, "tools", "Orphan.cs"), "class OrphanTool { void Run() { } }\n");
            using var db = IndexDatabase.OpenOrCreate(root);

            var result = CreateIndexer().EnsureFresh(root, db);

            Assert.Empty(result.Warnings);
            Assert.Contains(db.Find("OrphanTool", kind: null, 50), s => s.FilePath == "tools/Orphan.cs");
            Assert.Equal("tree-sitter", db.GetAllFiles()["tools/Orphan.cs"].Feeder);
            Assert.Equal("roslyn", db.GetAllFiles()["csharp/SampleLib/PaymentProcessor.cs"].Feeder);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Files_differing_only_by_case_do_not_crash_the_roslyn_feed()
    {
        var root = fixture.CreateIsolatedCopy();
        try
        {
            // Outside the project: MSBuild's own globbing would reject the pair as duplicates.
            var tools = Path.Combine(root, "tools");
            Directory.CreateDirectory(tools);
            File.WriteAllText(Path.Combine(tools, "Foo.cs"), "public class UpperFoo { }\n");
            File.WriteAllText(Path.Combine(tools, "foo.cs"), "public class LowerFoo { }\n");
            if (File.ReadAllText(Path.Combine(tools, "Foo.cs")).Contains("LowerFoo", StringComparison.Ordinal))
            {
                return; // case-insensitive file system: only one file exists
            }

            using var db = IndexDatabase.OpenOrCreate(root);

            var result = CreateIndexer().EnsureFresh(root, db);

            Assert.True(result.Warnings.Count == 0, string.Join("; ", result.Warnings));
            Assert.Contains(db.Outline("tools/Foo.cs"), s => s.Name == "UpperFoo");
            Assert.Contains(db.Outline("tools/foo.cs"), s => s.Name == "LowerFoo");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Warm_workspace_notices_a_deleted_file()
    {
        var root = fixture.CreateIsolatedCopy();
        try
        {
            using var db = IndexDatabase.OpenOrCreate(root);
            using var roslyn = new RoslynFeeder { KeepWorkspaceWarm = true };
            var indexer = new Indexer([roslyn, new TreeSitterFeeder()]);
            Assert.Empty(indexer.EnsureFresh(root, db).Warnings);

            // CheckoutService and PaymentProcessor no longer compile without the interface. A
            // workspace that still holds the deleted document would not see that.
            File.Delete(Path.Combine(root, "csharp", "SampleLib", "IPaymentProcessor.cs"));
            var result = indexer.EnsureFresh(root, db);

            Assert.Contains(result.Warnings, w => w.Contains("compile error", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static List<FileRecord> CSharpFiles(IndexDatabase db) =>
        db.GetAllFiles().Values.Where(f => f.Lang == Languages.CSharp).ToList();
}
