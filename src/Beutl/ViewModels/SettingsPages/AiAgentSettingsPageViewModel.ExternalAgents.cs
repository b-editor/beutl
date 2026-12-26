using System.Collections.ObjectModel;
using Beutl.AgentToolkit.Installation;
using Beutl.Logging;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.ViewModels.SettingsPages;

// The agents outside Beutl that its skills, subagents and MCP server are installed for, a row to each destination, and
// the agents found on this PC that they can be installed for.
public sealed partial class AiAgentSettingsPageViewModel
{
    private static readonly ILogger s_logger = Log.CreateLogger<AiAgentSettingsPageViewModel>();
    private readonly AgentToolkitInstallationManager _installations;

    // Not for the settings of another environment, whose agents this PC knows nothing of.
    private readonly bool _listsExternalAgents;
    private IReadOnlyList<AgentToolkitInstallationStatus> _installed = [];
    private int _refresh;

    public ObservableCollection<ExternalAgentRow> ExternalAgents { get; } = [];

    // What an uninstall did, which has no row left to say it in.
    public ReactivePropertySlim<string> ExternalAgentsStatus { get; }

    public ReactivePropertySlim<bool> HasSeveralUpdates { get; }

    internal Task PendingExternalAgents { get; private set; } = Task.CompletedTask;

    // The files are looked at in the background: a project can be on a drive that takes a while to answer.
    internal Task RefreshExternalAgentsAsync()
    {
        if (!_listsExternalAgents)
            return Task.CompletedTask;

        int refresh = ++_refresh;
        IReadOnlySet<string> groups = OptionalSkillGroups();
        return PendingExternalAgents = RefreshAsync();

        async Task RefreshAsync()
        {
            try
            {
                IReadOnlyList<AgentToolkitInstallationStatus> installed = await Task.Run(() =>
                    _installations.List(groups)
                );
                if (refresh != _refresh || _disposables.IsDisposed)
                    return;

                _installed = installed;
                ApplyExternalAgents();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                s_logger.LogWarning(ex, "Could not read what is installed for the external agents.");
            }
        }
    }

    // Installed ones first, in an order that an update does not change. An agent that is installed anywhere is not
    // offered again: another destination is chosen in the form.
    private void ApplyExternalAgents()
    {
        List<ExternalAgentRow> rows =
        [
            .. _installed
                .OrderBy(status => CatalogIndex(status.Installation.AgentId))
                .ThenBy(status => status.Installation.Scope == AgentInstallScope.Global ? 0 : 1)
                .ThenBy(status => status.Installation.Root, StringComparer.Ordinal)
                .Select(status => new ExternalAgentRow(status)),
            .. AgentCatalog
                .Agents.Where(agent =>
                    RuntimeSettings.FoundAgents.Value.Contains(ExternalAgentRow.ProviderIdOf(agent.Id))
                    && _installed.All(status => status.Installation.AgentId != agent.Id)
                )
                .Select(agent => new ExternalAgentRow(agent.Id)),
        ];

        // Keep the instances, so that a row shows how its action went, and is not built again.
        for (int i = ExternalAgents.Count - 1; i >= 0; i--)
        {
            if (!rows.Exists(row => row.IsSame(ExternalAgents[i])))
                ExternalAgents.RemoveAt(i);
        }

        for (int i = 0; i < rows.Count; i++)
        {
            int existing = -1;
            for (int j = i; j < ExternalAgents.Count && existing < 0; j++)
            {
                if (rows[i].IsSame(ExternalAgents[j]))
                    existing = j;
            }

            if (existing < 0)
            {
                ExternalAgents.Insert(i, rows[i]);
                continue;
            }

            if (existing != i)
                ExternalAgents.Move(existing, i);
            ExternalAgents[i].Update(rows[i]);
        }

        HasSeveralUpdates.Value = ExternalAgents.Count(row => row.CanUpdate) > 1;

        // The custom folders come after every agent of the catalog.
        static int CatalogIndex(string id) => AgentCatalog.Agents.TakeWhile(agent => agent.Id != id).Count();
    }

    // Installs again what the row's installation has, or for an agent that was only found, all it can take, for every project.
    public Task UpdateAsync(ExternalAgentRow row) =>
        RunAsync(
            row,
            row.IsInstalled ? SettingsStrings.AiAgents_ExternalUpdating : SettingsStrings.AiAgents_ExternalInstalling,
            async () =>
            {
                AgentToolkitInstallReport report = row.Status is { } status
                    ? await _installations.UpdateAsync(status, McpServer, OptionalSkillGroups())
                    : await _installations.InstallAsync(
                        new AgentToolkitInstallRequest(_installations.Resolve(row.AgentId, AgentInstallScope.Global))
                        {
                            McpServer = McpServer,
                            OptionalGroups = OptionalSkillGroups(),
                        }
                    );
                ShowReport(row, report);
            }
        );

    // Goes on with an installation whose folder is gone in the one the user names, where the project is now.
    public Task RelocateAsync(ExternalAgentRow row, string folder) =>
        row.Status is not { } status
            ? Task.CompletedTask
            : RunAsync(row, SettingsStrings.AiAgents_ExternalUpdating, async () =>
            {
                AgentToolkitInstallReport report = await _installations.RelocateAsync(
                    status,
                    folder,
                    McpServer,
                    OptionalSkillGroups()
                );
                row.Relocate(folder);
                ShowReport(row, report);
            });

    private static void ShowReport(ExternalAgentRow row, AgentToolkitInstallReport report) =>
        row.Report(
            string.Join(
                Environment.NewLine,
                DescribeRemarks(report).Concat(report.BackedUpFiles.Select(file => file.BackupPath))
            ),
            report.ManualMcpEdit?.Snippet ?? "",
            NeedsAttention(report)
        );

    public async Task UpdateAllAsync()
    {
        foreach (ExternalAgentRow row in ExternalAgents.ToArray())
        {
            if (row.CanUpdate)
                await UpdateAsync(row);
        }
    }

    internal Task UninstallAsync(
        ExternalAgentRow row,
        Func<AgentToolkitDestinations, Task<AgentToolkitDestinations?>> confirm
    ) => row.Status is not { } status ? Task.CompletedTask : RunAsync(row, null, async () =>
            {
                AgentToolkitUninstallReport? report = await _installations.UninstallAsync(
                    status.Installation,
                    async destinations =>
                    {
                        AgentToolkitDestinations? selected = await confirm(destinations);
                        if (selected is not null)
                            row.Begin(SettingsStrings.AiAgents_ExternalUninstalling);
                        return selected;
                    },
                    McpServersPropertyName.Value
                );
                if (report is null)
                    return;

                string[] remarks =
                [
                    .. report.ManualRemoval is { } location
                        ? new[] { string.Format(SettingsStrings.AiAgents_ManualRemoval, location) }
                        : [],
                    .. report.CliErrors,
                ];
                if (remarks.Length > 0)
                    row.Report(string.Join(Environment.NewLine, remarks), "", needsAttention: true);
                ExternalAgentsStatus.Value = string.Join(
                    Environment.NewLine,
                    report.KeptFiles.Prepend(
                        string.Format(
                            SettingsStrings.AiAgents_UninstallResult,
                            report.RemovedFileCount,
                            report.KeptFiles.Count,
                            report.RemovedMcp ? 1 : 0
                        )
                    )
                );
            });

    // Takes a row off the list whose folder is gone.
    public Task ForgetAsync(ExternalAgentRow row) =>
        row.Status is not { } status
            ? Task.CompletedTask
            : RunAsync(row, null, () => _installations.ForgetAsync(status.Installation));

    private async Task RunAsync(ExternalAgentRow row, string? progress, Func<Task> action)
    {
        if (row.IsBusy)
            return;

        ExternalAgentsStatus.Value = "";
        if (progress is not null)
            row.Begin(progress);
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "Could not change what is installed for {AgentId}.", row.AgentId);
            row.Report(ex.Message, "", needsAttention: true);
        }
        finally
        {
            await RefreshExternalAgentsAsync();
            row.End();
        }
    }
}
