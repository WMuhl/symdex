using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;

namespace SymonDex.Cli.Mcp;

internal static class McpCommand
{
    public static async Task<int> RunAsync(string repo, string? solution, CancellationToken cancellationToken)
    {
        // Stdio is the MCP transport (Console.OpenStandardOutput). Everything else — freshness
        // lines, warnings, host logs — must stay off that stream.
        Console.SetOut(Console.Error);

        IndexSession? session = null;
        try
        {
            session = new IndexSession(repo, solution);
            var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
            {
                Args = [],
                ContentRootPath = AppContext.BaseDirectory,
                ApplicationName = "symondex",
            });
            builder.Logging.ClearProviders();
            builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
            builder.Logging.SetMinimumLevel(LogLevel.Warning);

            builder.Services.AddSingleton(session);
            builder.Services
                .AddMcpServer(options =>
                {
                    options.ServerInfo = new Implementation
                    {
                        Name = "symondex",
                        Version = typeof(McpCommand).Assembly
                            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                            .Split('+')[0] ?? "0.0.0",
                    };
                    options.ServerInstructions =
                        "Prefer symondex tools over grep or reading whole files to find where a symbol is declared or used. Results are locations and signatures, not source bodies; read only the reported line spans. When a tool returns ambiguous candidates, call it again with one fully-qualified name. The index refreshes itself when files change.";
                })
                .WithStdioServerTransport()
                .WithTools<SymonDexTools>();

            using var host = builder.Build();
            await host.RunAsync(cancellationToken);
            return 0;
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"symondex: error: {ex.Message}");
            return 1;
        }
        finally
        {
            session?.Dispose();
        }
    }
}
