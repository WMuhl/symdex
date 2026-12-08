using ModelContextProtocol.Client;

namespace SymonDex.Tests;

/// <summary>Runs <c>symondex mcp</c> over real stdio against a <c>git init</c>'d repository. The
/// other MCP tests copy a fixture with no <c>.git</c>, so <c>git ls-files</c> never runs in them.
/// A child process that inherited the server's stdin used to hang the first tool call on Windows.</summary>
public sealed class McpGitRepoTests
{
    [Fact(Timeout = 300_000)]
    public async Task Tool_calls_answer_in_a_git_repository()
    {
        var repo = Directory.CreateTempSubdirectory("symondex-mcp-git-").FullName;
        var stderr = new List<string>();
        try
        {
            TestUtil.RunGit(repo, "init -q");
            File.WriteAllText(Path.Combine(repo, ".gitignore"), "generated/\n");
            File.WriteAllText(Path.Combine(repo, "app.ts"), "export function gitTrackedHelper(): number {\n  return 1;\n}\n");
            Directory.CreateDirectory(Path.Combine(repo, "generated"));
            File.WriteAllText(Path.Combine(repo, "generated", "out.ts"), "export function gitIgnoredHelper(): number {\n  return 2;\n}\n");
            // A C# project makes the Roslyn feeder run `dotnet --version` as well as git.
            File.WriteAllText(Path.Combine(repo, "Lib.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                </Project>
                """);
            File.WriteAllText(Path.Combine(repo, "Lib.cs"), "namespace Lib;\n\npublic class GitTrackedType\n{\n}\n");
            TestUtil.RunGit(repo, "add -A");
            TestUtil.RunGit(repo, "commit -q -m init");

            var transport = new StdioClientTransport(new StdioClientTransportOptions
            {
                Command = McpTestSupport.CliExecutable(),
                Arguments = ["mcp", "--repo", repo],
                WorkingDirectory = repo,
                Name = "symondex",
                ShutdownTimeout = TimeSpan.FromSeconds(15),
                StandardErrorLines = line =>
                {
                    lock (stderr)
                    {
                        stderr.Add(line);
                    }
                },
                EnvironmentVariables = McpTestSupport.ScrubMsBuildEnvironment(),
            });

            await using (var client = await McpClient.CreateAsync(transport, McpTestSupport.ClientOptions))
            {
                var found = await WithTimeout(
                    McpTestSupport.CallAsync(client, "symondex_find", new Dictionary<string, object> { ["query"] = "git" }),
                    stderr);

                var names = found.GetProperty("results").EnumerateArray()
                    .Select(symbol => symbol.GetProperty("fqName").GetString())
                    .ToList();
                Assert.Contains("gitTrackedHelper", names);
                // A namespace-qualified name means Roslyn (and its `dotnet --version`) handled it.
                Assert.Contains("Lib.GitTrackedType", names);
                // Proves the file list came from `git ls-files`, which honours .gitignore.
                Assert.DoesNotContain("gitIgnoredHelper", names);

                // A second call goes through the same freshness pass (git runs again).
                var outline = await WithTimeout(
                    McpTestSupport.CallAsync(client, "symondex_outline", new Dictionary<string, object> { ["path"] = "app.ts" }),
                    stderr);
                Assert.Contains(
                    outline.GetProperty("results").EnumerateArray(),
                    symbol => symbol.GetProperty("name").GetString() == "gitTrackedHelper");
            }
        }
        finally
        {
            TestUtil.DeleteDirectory(repo);
        }
    }

    // The bug was a hang, so a call that never returns must fail the test with the server's
    // stderr instead of waiting for the xunit timeout.
    private static async Task<T> WithTimeout<T>(Task<T> call, List<string> stderr)
    {
        var finished = await Task.WhenAny(call, Task.Delay(TimeSpan.FromMinutes(2)));
        if (finished != call)
        {
            string log;
            lock (stderr)
            {
                log = string.Join('\n', stderr);
            }

            throw new TimeoutException($"symondex mcp did not answer a tool call in a git repository.\nstderr:\n{log}");
        }

        return await call;
    }
}
