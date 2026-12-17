using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace SolidWorksMcp;

internal static class Program
{
    [STAThread]
    private static Task Main(string[] args)
    {
        // Must run before any method that uses SolidWorks types is JIT-compiled.
        SolidWorksAssemblyResolver.Register();

        // stdout is the MCP channel: keep any library Console output off it.
        // The stdio transport writes to the raw stdout stream, not Console.Out.
        Console.SetOut(Console.Error);

        return RunAsync(args);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static async Task RunAsync(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        builder.Logging.ClearProviders();

        // One SolidWorks COM connection and one record of which documents this server opened,
        // shared by every tool call for the life of the process.
        builder.Services.AddSingleton<SolidWorksConnection>();
        builder.Services.AddSingleton<DocumentSession>();

        builder.Services
            .AddMcpServer()
            .WithStdioServerTransport()
            .WithToolsFromAssembly(typeof(Program).Assembly);

        await builder.Build().RunAsync();
    }
}
