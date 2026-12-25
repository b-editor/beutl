using Beutl.AgentHost;
using Beutl.Agents;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.AgentTab;
using Beutl.ViewModels;

namespace Beutl.HeadlessUITests;

// An Agent tab host on the test shell's real editor, so cards can bind to live scene objects. The bridge scripts the
// turns; disposing restores the editor's previous host and resets the shell.
internal sealed class AgentEditorTestWorkspace : IAsyncDisposable
{
    private readonly IAgentWorkspaceHost? _previous;
    private readonly AgentHostEndpoint _endpoint;
    private readonly AgentRuntimeManager _runtime;

    public AgentEditorTestWorkspace(string name, Func<Task<string?>>? readLoginPath = null)
    {
        string home = Root = TestShell.NewWorkspace($"{name}-{Guid.NewGuid():N}");
        var config = new AiAgentConfig
        {
            StdioCommand = { Value = "test-mcp" },
            CodexExecutablePath = { Value = Environment.ProcessPath! },
            DefaultRuntimeProviderId = { Value = "codex" }
        };
        _endpoint = new AgentHostEndpoint(TestShell.Project, TestShell.Editor, config, home);
        _runtime = new AgentRuntimeManager(Bridge, new AgentThreadStore(home), readLoginPath is null
            ? new AgentBinaryLocator(probeVersions: false) : new AgentBinaryLocator(probeVersions: false) { ReadLoginPath = readLoginPath });
        Host = new BeutlAgentWorkspaceHost(_runtime, _endpoint, config, home);
        _previous = TestShell.Editor.AgentWorkspaceHost;
        TestShell.Editor.AgentWorkspaceHost = Host;
    }

    // The Beutl home folder of the host.
    public string Root { get; }

    public BeutlAgentWorkspaceHost Host { get; }

    public AgentTabTestBridge Bridge { get; } = new();

    // What the agent's tools do to the scene in the turn that the request began, each edit as a transaction of its own.
    public Task EditAsync(AgentTurnRequest request, EditViewModel editor, params Action[] edits)
        => _endpoint.TurnHistory.RunRequestAsync(request.ThreadId, async () =>
        {
            var binding = new EditViewModelLiveBinding(editor);
            using var origin = HistoryOriginScope.Enter(HistoryOrigin.ForAgentTurn(request.ThreadId, AgentTurnHistoryTracker.RequestTurn?.Id));
            foreach (Action edit in edits)
            {
                await binding.ExecuteHistoryMutationAsync(static _ => false, history =>
                {
                    history.ExecuteInTransaction(edit, "Agent edit");
                    return true;
                });
            }
        });

    public async ValueTask DisposeAsync()
    {
        TestShell.Editor.AgentWorkspaceHost = _previous;
        await TestReset.ResetShellAsync();
        await Host.ThreadSessions.DisposeAsync();
        await _runtime.DisposeAsync();
        await _endpoint.DisposeAsync();
    }
}
