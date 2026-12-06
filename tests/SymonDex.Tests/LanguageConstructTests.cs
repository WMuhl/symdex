using SymonDex.Cli.Commands;
using SymonDex.Core;
using SymonDex.Core.Feeding;
using SymonDex.Roslyn;
using SymonDex.TreeSitter;

namespace SymonDex.Tests;

/// <summary>Everyday declarations that used to be missing from outline and find: TypeScript enums,
/// abstract classes, module-level function expressions, the newer JS/TS file extensions, C#
/// records and delegates under both feeders, and C# files made only of top-level statements.</summary>
public sealed class LanguageConstructTests : IDisposable
{
    private readonly string _tempDir = Directory.CreateTempSubdirectory("symondex-constructs-").FullName;

    public void Dispose() => Directory.Delete(_tempDir, recursive: true);

    [Fact]
    public void TypeScript_enum_and_abstract_class_are_symbols_and_extends_finds_the_abstract_base()
    {
        const string source = """
            export enum Status {
                Active,
                Inactive,
            }

            const enum Flag { On, Off }

            export abstract class BaseService {
                abstract run(): void;
                protected log(message: string): void {}
            }

            export class EmailService extends BaseService {
                run(): void {}
            }
            """;

        var (symbols, refs) = Feed("models.ts", source);

        Assert.Single(symbols, s => s.Kind == SymbolKinds.Enum && s.Name == "Status" && s.Signature == "enum Status");
        Assert.Single(symbols, s => s.Kind == SymbolKinds.Enum && s.Name == "Flag");
        var baseService = Assert.Single(symbols, s => s.Kind == SymbolKinds.Class && s.Name == "BaseService");
        Assert.Equal("abstract class BaseService", baseService.Signature);
        Assert.Single(symbols, s => s.Kind == SymbolKinds.Method && s.Name == "log" && s.Container == "BaseService");
        Assert.Single(refs, r => r.SymbolFqName == "BaseService" && r.Kind == RefKinds.Implementation);
        // The declaration name is not also a reference to itself.
        Assert.DoesNotContain(refs, r => r.SymbolFqName == "BaseService" && r.Kind == RefKinds.Reference && r.Line == 9);
    }

    [Fact]
    public void TypeScript_module_level_function_expressions_are_functions_but_nested_ones_are_not()
    {
        const string source = """
            const internalHelper = (value: number): number => value * 2;

            let legacy = function (a: string) {
                return a;
            };

            var gen = function* () {
                yield 1;
            };

            const notAFunction = { a: 1 };

            export function outer(): void {
                const nested = () => 1;
            }
            """;

        var (symbols, _) = Feed("helpers.ts", source);

        var helper = Assert.Single(symbols, s => s.Name == "internalHelper");
        Assert.Equal(SymbolKinds.Function, helper.Kind);
        Assert.Equal("const internalHelper = (value: number): number =>", helper.Signature);
        var legacy = Assert.Single(symbols, s => s.Name == "legacy");
        Assert.Equal(SymbolKinds.Function, legacy.Kind);
        Assert.Equal("let legacy = function (a: string)", legacy.Signature);
        Assert.Single(symbols, s => s.Name == "gen" && s.Kind == SymbolKinds.Function);
        Assert.DoesNotContain(symbols, s => s.Name == "notAFunction");
        Assert.DoesNotContain(symbols, s => s.Name == "nested");
        Assert.Single(symbols, s => s.Name == "outer" && s.Kind == SymbolKinds.Function);
    }

    [Fact]
    public void React_component_with_destructured_props_keeps_its_parameter_list_in_the_signature()
    {
        const string source = """
            export const Button = ({ label, onClick }: { label: string; onClick: () => void }) => {
                return <button onClick={onClick}>{label}</button>;
            };

            export const Badge = ({ text }: { text: string }) => <span>{text}</span>;

            const Hidden = ({ id }: { id: number }) => {
                return <div id={String(id)} />;
            };
            """;

        var (symbols, _) = Feed("widget.tsx", source);

        var button = Assert.Single(symbols, s => s.Name == "Button");
        Assert.Equal("export const Button = ({ label, onClick }: { label: string; onClick: () => void }) =>", button.Signature);
        var badge = Assert.Single(symbols, s => s.Name == "Badge");
        Assert.Equal("export const Badge = ({ text }: { text: string }) =>", badge.Signature);
        var hidden = Assert.Single(symbols, s => s.Name == "Hidden");
        Assert.Equal(SymbolKinds.Function, hidden.Kind);
        Assert.Equal("const Hidden = ({ id }: { id: number }) =>", hidden.Signature);
    }

    [Fact]
    public void Exported_values_that_are_not_functions_keep_the_short_signature()
    {
        var (symbols, _) = Feed("config.ts", "export const config = { retries: 3, onError: () => {} };\n");

        var config = Assert.Single(symbols, s => s.Name == "config");
        Assert.Equal(SymbolKinds.Export, config.Kind);
        Assert.Equal("export const config =", config.Signature);
    }

    [Theory]
    [InlineData("script.mjs", Languages.JavaScript)]
    [InlineData("script.cjs", Languages.JavaScript)]
    [InlineData("module.mts", Languages.TypeScript)]
    [InlineData("module.cts", Languages.TypeScript)]
    public void Module_extensions_are_scanned_and_indexed(string fileName, string language)
    {
        Assert.Equal(language, RepoScanner.LanguageForPath(fileName));

        File.WriteAllText(Path.Combine(_tempDir, fileName), "export function fromModule() {\n  return 1;\n}\n");
        var scanned = RepoScanner.Scan(_tempDir);
        Assert.Contains(scanned, f => f.RepoRelativePath == fileName && f.Lang == language);

        var (symbols, _) = Feed(fileName, "export function fromModule() {\n  return 1;\n}\n");
        Assert.Single(symbols, s => s.Name == "fromModule" && s.Kind == SymbolKinds.Function);
    }

    [Fact]
    public void CSharp_tree_sitter_fallback_indexes_records_and_delegates()
    {
        const string source = """
            namespace Demo;

            public record Point(int X, int Y);

            public record class Person(string Name)
            {
                public int Age { get; init; }
            }

            public readonly record struct Money(decimal Amount, string Currency);

            public record struct Range
            {
                public int Start { get; init; }
            }

            public delegate void Notify(string message);

            public delegate TResult Transform<in T, out TResult>(T input);
            """;

        var (symbols, _) = Feed("Records.cs", source);

        var point = Assert.Single(symbols, s => s.Name == "Point");
        Assert.Equal(SymbolKinds.Class, point.Kind);
        Assert.Equal("public record Point(int X, int Y)", point.Signature);
        Assert.Single(symbols, s => s.Name == "Person" && s.Kind == SymbolKinds.Class);
        Assert.Single(symbols, s => s.Name == "Age" && s.Kind == SymbolKinds.Property && s.Container == "Person");
        Assert.Single(symbols, s => s.Name == "Money" && s.Kind == SymbolKinds.Struct);
        Assert.Single(symbols, s => s.Name == "Range" && s.Kind == SymbolKinds.Struct);
        Assert.Single(symbols, s => s.Name == "Start" && s.Container == "Range");
        var notify = Assert.Single(symbols, s => s.Name == "Notify");
        Assert.Equal(SymbolKinds.Delegate, notify.Kind);
        Assert.Equal("public delegate void Notify(string message)", notify.Signature);
        Assert.Single(symbols, s => s.Name == "Transform" && s.Kind == SymbolKinds.Delegate);
    }

    [Fact]
    public void Roslyn_indexes_delegates_and_hints_when_a_file_has_only_top_level_statements()
    {
        File.WriteAllText(Path.Combine(_tempDir, "App.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
              </PropertyGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(_tempDir, "Program.cs"), """
            var notify = new App.Notify(Console.WriteLine);
            notify("hello");
            """);
        File.WriteAllText(Path.Combine(_tempDir, "Types.cs"), """
            namespace App;

            /// <summary>Sends a message.</summary>
            public delegate void Notify(string message);

            public readonly record struct Money(decimal Amount);
            """);

        using (var db = IndexDatabase.OpenOrCreate(_tempDir))
        {
            var result = new Indexer([new RoslynFeeder(), new TreeSitterFeeder()]).EnsureFresh(_tempDir, db);
            Assert.True(result.Warnings.Count == 0, string.Join("\n", result.Warnings));

            var notify = Assert.Single(db.Outline("Types.cs"), s => s.Name == "Notify");
            Assert.Equal(SymbolKinds.Delegate, notify.Kind);
            Assert.Equal("App.Notify", notify.FqName);
            Assert.Equal("delegate void Notify(string message)", notify.Signature);
            Assert.Equal("Sends a message.", notify.Doc);
            Assert.Single(db.Outline("Types.cs"), s => s.Name == "Money" && s.Kind == SymbolKinds.Struct);
            Assert.Contains(db.RefsFor("App.Notify", null, 50), r => r.FilePath == "Program.cs");

            Assert.Empty(db.Outline("Program.cs"));
            Assert.True(db.HasFile("Program.cs"));
        }

        var topLevel = ConsoleCapture.Run(() => OutlineCommand.Run(_tempDir, json: false, limit: 50, "Program.cs", solution: null));
        Assert.Equal(0, topLevel.ExitCode);
        Assert.Contains("'Program.cs' is indexed but declares no symbols. Top-level statements", topLevel.Stderr);

        var missing = ConsoleCapture.Run(() => OutlineCommand.Run(_tempDir, json: false, limit: 50, Path.Combine(_tempDir, "Nope.cs"), solution: null));
        Assert.Equal(0, missing.ExitCode);
        Assert.Contains("'Nope.cs' is not in the index.", missing.Stderr);

        var normal = ConsoleCapture.Run(() => OutlineCommand.Run(_tempDir, json: false, limit: 50, "Types.cs", solution: null));
        Assert.DoesNotContain("declares no symbols", normal.Stderr);
    }

    private (IReadOnlyList<SymbolRow> Symbols, IReadOnlyList<RefRow> Refs) Feed(string relativeName, string source)
    {
        var path = Path.Combine(_tempDir, relativeName);
        File.WriteAllText(path, source);
        var file = new ScannedFile(relativeName, path, RepoScanner.LanguageForPath(relativeName)!);
        var result = new TreeSitterFeeder().Feed(new FeedRequest(_tempDir, [file]));
        Assert.True(result.Success, result.Warning);
        var fileResult = result.ResultsByFile[relativeName];
        return (fileResult.Symbols, fileResult.Refs);
    }
}
