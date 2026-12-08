using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace SymonDex.Tests;

/// <summary>The version number lives only in <c>Directory.Build.props</c>. These tests keep it in
/// step with the newest release in CHANGELOG.md and check that the built tool reports it.</summary>
public sealed partial class VersionTests
{
    [Fact]
    public void VersionPrefix_matches_the_newest_released_changelog_heading()
    {
        var released = ReleasedVersions().First();

        Assert.Equal(released, VersionPrefix());
    }

    [Fact]
    public async Task Cli_reports_the_version_prefix()
    {
        var psi = new ProcessStartInfo(McpTestSupport.CliExecutable(), "--version")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var process = Process.Start(psi)!;
        process.StandardInput.Close();
        var stderr = process.StandardError.ReadToEndAsync();
        var stdout = (await process.StandardOutput.ReadToEndAsync()).Trim();
        Assert.True(process.WaitForExit(60_000), "symondex --version did not exit");
        Assert.True(process.ExitCode == 0, $"symondex --version exited {process.ExitCode}: {await stderr}");

        // A local build has no suffix; SourceLink may append +<commit>.
        Assert.Matches($"^{Regex.Escape(VersionPrefix())}(\\+[0-9a-f]+)?$", stdout);
    }

    private static string VersionPrefix()
    {
        var props = XDocument.Load(Path.Combine(McpTestSupport.RepoRoot(), "Directory.Build.props"));
        var prefixes = props.Descendants("VersionPrefix").Select(element => element.Value.Trim()).ToList();
        Assert.Single(prefixes);
        Assert.Empty(props.Descendants("Version"));
        return prefixes[0];
    }

    private static IEnumerable<string> ReleasedVersions() =>
        File.ReadLines(Path.Combine(McpTestSupport.RepoRoot(), "CHANGELOG.md"))
            .Select(line => ReleaseHeading().Match(line))
            .Where(match => match.Success)
            .Select(match => match.Groups["version"].Value);

    [GeneratedRegex(@"^## \[(?<version>\d+\.\d+\.\d+)\]")]
    private static partial Regex ReleaseHeading();
}
