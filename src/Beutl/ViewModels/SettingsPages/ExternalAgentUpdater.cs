using Beutl.Agents;
using Beutl.AgentToolkit.Installation;
using Beutl.Configuration;

namespace Beutl.ViewModels.SettingsPages;

// Finds the installations for external agents that this build ships something newer for, and updates them: what the notice
// at startup offers.
internal sealed class ExternalAgentUpdater(AiAgentConfig config, AgentToolkitInstallationManager? installations = null)
{
    private readonly AgentToolkitInstallationManager _installations = installations
        ?? ExternalAgentInstallations.Create(config, new AgentBinaryLocator(probeVersions: false), command =>
            McpCliRunner.RunAsync(command)
        );

    // The names of the agents that have something to update.
    public async Task<IReadOnlyList<string>> FindAsync() => GetNames(await ListAsync());

    // Updates what there is to update by now: the notice can have stood for a while. One that fails leaves the others to
    // be updated. The message says what went wrong or is left to do, agent by agent.
    public async Task<(string Message, bool NeedsAttention)> UpdateAsync()
    {
        AgentToolkitMcpServerCommand? server = AiAgentSettingsPageViewModel.FindMcpServer(config);
        IReadOnlySet<string> groups = AgentToolkitOptionalGroups.FromConfig(config);
        IReadOnlyList<AgentToolkitInstallationStatus> behind = await ListAsync();
        if (behind.Count == 0)
            return (SettingsStrings.AiAgents_ExternalUpToDate, false);

        var updated = new List<AgentToolkitInstallationStatus>();
        var remarks = new List<string>();
        bool needsAttention = false;
        foreach (AgentToolkitInstallationStatus status in behind)
        {
            string name = ExternalAgentRow.GetName(status.Installation.AgentId);
            try
            {
                AgentToolkitInstallReport report = await _installations.UpdateAsync(status, server, groups);
                updated.Add(status);
                needsAttention |= AiAgentSettingsPageViewModel.NeedsAttention(report);
                remarks.AddRange(
                    AiAgentSettingsPageViewModel.DescribeRemarks(report).Select(remark => $"{name}: {remark}")
                );
                // The entry to add by hand, when the agent's MCP configuration has comments Beutl keeps.
                if (report.ManualMcpEdit is { } manual)
                    remarks.Add(manual.Snippet);
            }
            catch (Exception ex)
            {
                needsAttention = true;
                remarks.Add($"{name}: {ex.Message}");
            }
        }

        if (updated.Count > 0)
            remarks.Insert(0, string.Format(SettingsStrings.AiAgents_UpdateCompleted, JoinNames(GetNames(updated))));
        return (string.Join(Environment.NewLine, remarks), needsAttention);
    }

    public static string JoinNames(IReadOnlyList<string> names) => string.Join(AgentStrings.SceneListSeparator, names);

    // An installation that only differs in an optional skill is left to the settings page, where the skill was turned on
    // or off.
    private Task<AgentToolkitInstallationStatus[]> ListAsync()
    {
        IReadOnlySet<string> groups = AgentToolkitOptionalGroups.FromConfig(config);
        return Task.Run(AgentToolkitInstallationStatus[] () =>
            [.. _installations.List(groups).Where(status => status.IsBehindBundle)]
        );
    }

    private static string[] GetNames(IEnumerable<AgentToolkitInstallationStatus> statuses) =>
        [.. statuses.Select(status => ExternalAgentRow.GetName(status.Installation.AgentId)).Distinct()];
}
