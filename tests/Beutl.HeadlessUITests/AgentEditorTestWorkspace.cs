using Beutl.AgentHost;
using Beutl.Agents;
using Beutl.Configuration;
using Beutl.Editor.Components.AgentTab;

namespace Beutl.HeadlessUITests;

// An Agent tab host on the test shell's real editor, so cards can bind to live scene objects. The bridge scripts the
// turns; disposing restores the editor's previous host and resets the shell.
internal sealed class AgentEditorTestWorkspace : IAsyncDisposable
{
    private readonly IAgentWorkspaceHost? _previous;
    private readonly AgentHostEndpoint _endpoint;
    private readonly AgentRuntimeManager _runtime;

    public AgentEditorTestWorkspace(string name)
    {
        string home = Root = TestShell.NewWorkspace($"{name}-{Guid.NewGuid():N}");
        var config = new AiAgentConfig
        {
            StdioCommand = { Value = "test-mcp" },
            CodexExecutablePath = { Value = Environment.ProcessPath! },
            DefaultRuntimeProviderId = { Value = "codex" }
        };
        _endpoint = new AgentHostEndpoint(TestShell.Project, TestShell.Editor, config, home);
        _runtime = new AgentRuntimeManager(Bridge, new AgentThreadStore(home), new AgentBinaryLocator(probeVersions: false));
        Host = new BeutlAgentWorkspaceHost(_runtime, _endpoint, config, home);
        _previous = TestShell.Editor.AgentWorkspaceHost;
        TestShell.Editor.AgentWorkspaceHost = Host;
    }

    // The Beutl home folder of the host.
    public string Root { get; }

    public BeutlAgentWorkspaceHost Host { get; }

    public AgentTabTestBridge Bridge { get; } = new();

    public async ValueTask DisposeAsync()
    {
        TestShell.Editor.AgentWorkspaceHost = _previous;
        await TestReset.ResetShellAsync();
        await Host.ThreadSessions.DisposeAsync();
        await _runtime.DisposeAsync();
        await _endpoint.DisposeAsync();
    }
}
