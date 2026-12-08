using System.Diagnostics;

namespace SymonDex.Tests;

public sealed class MissingRepoTests
{
    [Theory]
    [InlineData("find")]
    [InlineData("mcp")]
    public async Task Missing_repo_path_fails_clearly_and_is_not_created(string verb)
    {
        var parent = Directory.CreateTempSubdirectory("symondex-missing-repo-").FullName;
        try
        {
            var missing = Path.Combine(parent, "no-such-repo");
            var args = verb == "find" ? new[] { "find", "x" } : new[] { "mcp" };

            var psi = new ProcessStartInfo(McpTestSupport.CliExecutable())
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                UseShellExecute = false,
            };
            foreach (var arg in args.Concat(["--repo", missing]))
            {
                psi.ArgumentList.Add(arg);
            }

            foreach (var name in McpTestSupport.ScrubMsBuildEnvironment().Keys)
            {
                psi.Environment.Remove(name);
            }

            using var process = Process.Start(psi)!;
            var stderr = process.StandardError.ReadToEndAsync();
            process.StandardInput.Close();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await process.WaitForExitAsync(timeout.Token);

            Assert.Equal(1, process.ExitCode);
            Assert.Contains($"symondex: error: repository path '{missing}' does not exist", await stderr);
            Assert.False(Directory.Exists(missing));
        }
        finally
        {
            Directory.Delete(parent, recursive: true);
        }
    }
}
