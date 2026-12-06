using System.Diagnostics;
using System.Text;
using SymonDex.Core;
using SymonDex.Core.Feeding;
using SymonDex.TreeSitter;

namespace SymonDex.Tests;

/// <summary>Pins container/doc/line semantics of the tree-sitter feeder (edge cases and scaling).</summary>
public sealed class TreeSitterFeederEdgeTests : IDisposable
{
    private readonly string _tempDir = Directory.CreateTempSubdirectory("symondex-ts-edge-").FullName;

    public void Dispose() => Directory.Delete(_tempDir, recursive: true);

    private IReadOnlyList<SymbolRow> Feed(string relativeName, byte[] bytes)
    {
        var path = Path.Combine(_tempDir, relativeName);
        File.WriteAllBytes(path, bytes);
        var lang = RepoScanner.LanguageForPath(relativeName)!;
        var result = new TreeSitterFeeder().Feed(new FeedRequest(_tempDir, [new ScannedFile(relativeName, path, lang)]));
        Assert.True(result.Success);
        return result.ResultsByFile[relativeName].Symbols;
    }

    private IReadOnlyList<SymbolRow> Feed(string relativeName, string source) =>
        Feed(relativeName, Encoding.UTF8.GetBytes(source));

    [Fact]
    public void Nested_classes_pick_innermost_container()
    {
        var s = Feed("n.cs", "namespace N;\npublic class Outer\n{\n    public class Inner\n    {\n        public void M() {}\n    }\n    public void O() {}\n}\n");
        Assert.Equal("Outer", s.Single(x => x.Name == "Inner").Container);
        Assert.Equal("Inner", s.Single(x => x.Name == "M").Container);
        Assert.Equal("Outer", s.Single(x => x.Name == "O").Container);
        Assert.Null(s.Single(x => x.Name == "Outer").Container);
    }

    [Fact]
    public void Same_line_siblings_and_ties_follow_line_based_containment()
    {
        // Line-granular containment: A and B share a line, so each counts as the other's container
        // (first in match order wins ties).
        var s = Feed("t.ts", "class A {} class B {}\nclass C { m() {} }\n");
        Assert.Equal("B", s.Single(x => x.Name == "A").Container);
        Assert.Equal("A", s.Single(x => x.Name == "B").Container);
        Assert.Equal("C", s.Single(x => x.Name == "m").Container);
    }

    [Fact]
    public void Doc_comment_directly_above_vs_separated_by_blank_line()
    {
        var s = Feed("d.ts", "/** Direct doc. */\nfunction a() {}\n\n/** Separated. */\n\nfunction b() {}\n\n// line one\n// line two\nfunction c() {}\n");
        Assert.Equal("Direct doc.", s.Single(x => x.Name == "a").Doc);
        Assert.Null(s.Single(x => x.Name == "b").Doc);
        Assert.Equal("line one", s.Single(x => x.Name == "c").Doc);
    }

    [Fact]
    public void Multiline_block_comment_doc()
    {
        var s = Feed("m.ts", "/**\n * First line.\n * Second.\n */\nfunction a() {}\n");
        Assert.Equal("First line.", s.Single().Doc);
    }

    [Fact]
    public void Crlf_line_endings()
    {
        var s = Feed("c.ts", "/** Doc one. */\r\nfunction a() {}\r\n\r\nclass K {\r\n  // inner doc\r\n  m() {}\r\n}\r\n");
        Assert.Equal("Doc one.", s.Single(x => x.Name == "a").Doc);
        Assert.Equal("inner doc", s.Single(x => x.Name == "m").Doc);
        Assert.Equal("K", s.Single(x => x.Name == "m").Container);
        Assert.Equal(2, s.Single(x => x.Name == "a").StartLine);
    }

    [Fact]
    public void Multibyte_utf8_before_symbol()
    {
        var s = Feed("u.ts", "const x = 'héllo 世界 \U0001F600'; // ü\n/** Döc 世. */\nfunction café() {}\nfunction über() {}\n");
        Assert.Equal("Döc 世.", s.Single(x => x.Name == "café").Doc);
        Assert.Null(s.Single(x => x.Name == "über").Doc);
    }

    [Fact]
    public void Bom_on_first_line()
    {
        var bytes = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes("// bom doc\nfunction a() {}\n/** b doc */\nfunction b() {}\n")).ToArray();
        var s = Feed("b.ts", bytes);
        // The BOM stays attached to the first line, so it is not recognised as a comment (existing behaviour).
        Assert.Null(s.Single(x => x.Name == "a").Doc);
        Assert.Equal("b doc", s.Single(x => x.Name == "b").Doc);
    }

    [Fact]
    public void Symbol_on_first_line_has_no_doc()
    {
        var s = Feed("f.ts", "function a() {}\n");
        Assert.Null(s.Single().Doc);
        Assert.Equal(1, s.Single().StartLine);
    }

    [Fact]
    public void Large_file_with_many_symbols_indexes_in_linear_time()
    {
        const int count = 52_000;
        var sb = new StringBuilder(count * 20);
        for (var i = 0; i < count; i++)
        {
            sb.Append("function f").Append(i).Append("(){}\n");
        }

        var bytes = Encoding.UTF8.GetBytes(sb.ToString());
        Assert.InRange(bytes.Length, 900_000, 1_100_000);

        var sw = Stopwatch.StartNew();
        var symbols = Feed("big.ts", bytes);
        sw.Stop();

        Assert.Equal(count, symbols.Count);
        Assert.Contains(symbols, x => x.Name == "f51999" && x.StartLine == count);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15), $"feeding took {sw.Elapsed}");
    }

    [Fact]
    public void Large_file_with_many_classes_and_methods_indexes_in_linear_time()
    {
        const int count = 8_000;
        var sb = new StringBuilder();
        for (var i = 0; i < count; i++)
        {
            sb.Append("/** Doc ").Append(i).Append(" */\nclass C").Append(i).Append(" {\n  m").Append(i).Append("() {}\n}\n");
        }

        var sw = Stopwatch.StartNew();
        var symbols = Feed("classes.ts", sb.ToString());
        sw.Stop();

        Assert.Equal(count * 2, symbols.Count);
        Assert.Equal("C7999", symbols.Single(x => x.Name == "m7999").Container);
        Assert.Equal("Doc 7999", symbols.Single(x => x.Name == "C7999").Doc);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15), $"feeding took {sw.Elapsed}");
    }
}
