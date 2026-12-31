using Beutl;
using Beutl.AgentToolkit;
using Beutl.AgentToolkit.Installation;
using Beutl.AgentToolkit.Live;
using Beutl.Logging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SkiaSharp;

// One MCP server for both ways of working: a call that carries an instanceId is forwarded to that
// running Beutl editor; a call without one edits project files headlessly.
var builder = Host.CreateApplicationBuilder(args);

// The protocol travels on the process's standard output, which the transport opens itself. Extensions of installed packages
// run in this process, so what they write with Console goes to standard error and cannot break the stream.
Console.SetOut(Console.Error);
builder.Logging.ClearProviders();
ConfigureConsoleLogging(builder.Logging);

Guid? agentThreadId = Guid.TryParse(Environment.GetEnvironmentVariable(AgentHostPeerClient.AgentThreadEnvironmentVariable),
    out Guid threadId) ? threadId : null;
builder.Services.AddAgentToolkitServer(BeutlEnvironment.GetHomeDirectoryPath(), agentThreadId);
builder.Services.AddHostedService<LiveInstanceWatcher>();
// The optional skills to serve, which the launcher names from Beutl's settings: the Agent tab for each server it starts,
// an install in the agent's MCP entry.
IReadOnlySet<string> optionalSkills = AgentToolkitOptionalGroups.Parse(
    Environment.GetEnvironmentVariable(AgentToolkitOptionalGroups.EnvironmentVariable));
builder.Services
    .AddMcpServer()
    .WithStdioServerTransport()
    .WithAgentToolkitTools(optionalSkills);

// Lets Skia use AVX2 and AVX-512 for what it draws and converts in main memory, as the editor does.
SKGraphics.Init();

var host = builder.Build();
Log.LoggerFactory = host.Services.GetRequiredService<ILoggerFactory>();
await host.RunAsync();

static void ConfigureConsoleLogging(ILoggingBuilder logging)
{
    logging.AddConsole(options =>
    {
        options.LogToStandardErrorThreshold = LogLevel.Trace;
    });
}

// Emits tools/list_changed while Beutl editors start and exit, so an agent that connected before
// an editor was open picks up the live-only tools without reconnecting.
sealed class LiveInstanceWatcher(LiveMcpBroker broker) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => broker.WatchAsync(stoppingToken);
}
