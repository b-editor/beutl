using Beutl.AgentHost;
using Beutl.Agents;
using Beutl.AgentToolkit.Installation;
using Beutl.Configuration;

namespace Beutl.ViewModels.SettingsPages;

// The installations for external agents on this PC, as the settings page and the notice at startup change them.
internal static class ExternalAgentInstallations
{
    // runMcpCli runs a command with the agent's CLI that locator finds, or that the user chose.
    public static AgentToolkitInstallationManager Create(
        AiAgentConfig config,
        AgentBinaryLocator locator,
        Func<McpCliCommand, Task<McpCliResult>> runMcpCli
    )
    {
        return new AgentToolkitInstallationManager
        {
            PreferredAgentId = config.AgentId.Value,
            ExpectsUnrecordedMcp = config.InstallMcp.Value,
            RunMcpCli = async command =>
                await runMcpCli(await LocateAsync(command, config, locator).ConfigureAwait(false))
                    .ConfigureAwait(false),
        };
    }

    // Started from the Dock, Beutl does not get the PATH of a terminal. By their names alone, neither the CLI nor the
    // Node.js that one from npm runs on is found then.
    private static async Task<McpCliCommand> LocateAsync(
        McpCliCommand command,
        AiAgentConfig config,
        AgentBinaryLocator locator
    )
    {
        // Claude Code is the only agent whose registrations its CLI changes.
        AgentProviderProbeResult found = await locator
            .ProbeAsync(AgentRuntimeConfiguration.GetClaudeCode(config))
            .ConfigureAwait(false);
        return command with
        {
            Executable = found.ExecutablePath ?? found.Provider.Command,
            SearchPath = found.SearchPath,
        };
    }
}
