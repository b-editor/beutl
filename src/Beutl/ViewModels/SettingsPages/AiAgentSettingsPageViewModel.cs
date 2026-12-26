using System.Collections.ObjectModel;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using Beutl.Agents;
using Beutl.AgentToolkit.Installation;
using Beutl.Configuration;
using Beutl.Language;
using Reactive.Bindings;

namespace Beutl.ViewModels.SettingsPages;

public sealed partial class AiAgentSettingsPageViewModel : IDisposable
{
    public const string CustomAgentId = AgentToolkitTarget.CustomAgentId;

    private readonly AiAgentConfig _config;
    private readonly CompositeDisposable _disposables = [];

    // refreshAgentProviders has the open Agent tabs probe their providers again when the page rechecks its own.
    public AiAgentSettingsPageViewModel(AiAgentConfig config, Action? refreshAgentProviders = null)
        : this(config, refreshAgentProviders, probesProviders: true) { }

    // probesProviders is false for the settings of another environment (#5192): its providers are not this PC's CLIs,
    // so none is probed here. The Settings dialog hides what the page has for installing and for this PC's providers.
    internal AiAgentSettingsPageViewModel(
        AiAgentConfig config,
        Action? refreshAgentProviders,
        bool probesProviders,
        AgentRuntimeManager? runtime = null,
        AgentToolkitInstallationManager? installations = null
    )
    {
        _config = config;
        (string mcpCommand, string mcpArguments) = GetMcpServerText(config);

        AgentChoices =
        [
            .. AgentCatalog.Agents.Select(a => new AgentChoiceItem(a.Id, a.DisplayName, a)),
            new AgentChoiceItem(CustomAgentId, SettingsStrings.AiAgents_Agent_Custom, null),
        ];
        ScopeChoices =
        [
            new InstallScopeItem(
                AgentInstallScope.Global,
                SettingsStrings.AiAgents_Scope_Global,
                SettingsStrings.AiAgents_Scope_Global_Description
            ),
            new InstallScopeItem(
                AgentInstallScope.Project,
                SettingsStrings.AiAgents_Scope_Project,
                SettingsStrings.AiAgents_Scope_Project_Description
            ),
        ];

        AgentChoiceItem initialAgent = AgentChoices.FirstOrDefault(a => a.Id == _config.AgentId.Value)
            ?? AgentChoices[0];
        InstallScopeItem initialScope = ScopeChoices.FirstOrDefault(s =>
            s.Scope.ToString() == _config.InstallScope.Value
        ) ?? ScopeChoices[0];

        SelectedAgent = new ReactivePropertySlim<AgentChoiceItem>(initialAgent).DisposeWith(_disposables);
        SelectedScope = new ReactivePropertySlim<InstallScopeItem>(initialScope).DisposeWith(_disposables);
        ProjectRoot = new ReactivePropertySlim<string>(_config.ProjectRoot.Value).DisposeWith(_disposables);
        SkillsDirectory = new ReactivePropertySlim<string>(_config.SkillsDirectory.Value).DisposeWith(_disposables);
        SubagentsDirectory = new ReactivePropertySlim<string>(_config.SubagentsDirectory.Value).DisposeWith(
            _disposables
        );
        McpConfigFileName = new ReactivePropertySlim<string>(_config.McpConfigFileName.Value).DisposeWith(_disposables);
        McpServersPropertyName = new ReactivePropertySlim<string>(_config.McpServersPropertyName.Value).DisposeWith(
            _disposables
        );
        McpCommand = new ReactivePropertySlim<string>(mcpCommand).DisposeWith(_disposables);
        McpArguments = new ReactivePropertySlim<string>(mcpArguments).DisposeWith(_disposables);
        InstallSkills = new ReactivePropertySlim<bool>(_config.InstallSkills.Value).DisposeWith(_disposables);
        InstallSubagents = new ReactivePropertySlim<bool>(_config.InstallSubagents.Value).DisposeWith(_disposables);
        InstallMcp = new ReactivePropertySlim<bool>(_config.InstallMcp.Value).DisposeWith(_disposables);
        FollowLiveMcpEdits = new ReactivePropertySlim<bool>(_config.FollowLiveMcpEdits.Value).DisposeWith(_disposables);
        EnableFilmCraftSkill = new ReactivePropertySlim<bool>(_config.EnableFilmCraftSkill.Value).DisposeWith(
            _disposables
        );
        IsScopeSelectable = new ReactivePropertySlim<bool>().DisposeWith(_disposables);
        IsProjectFolderVisible = new ReactivePropertySlim<bool>().DisposeWith(_disposables);
        CanInstallSubagents = new ReactivePropertySlim<bool>().DisposeWith(_disposables);
        CanInstallMcp = new ReactivePropertySlim<bool>().DisposeWith(_disposables);
        CanInstallMcpServer = new ReactivePropertySlim<bool>().DisposeWith(_disposables);
        CanCustomizeMcpConfig = new ReactivePropertySlim<bool>().DisposeWith(_disposables);
        McpUnavailableMessage = new ReactivePropertySlim<string>().DisposeWith(_disposables);
        IsMcpCommandMissing = new ReactivePropertySlim<bool>().DisposeWith(_disposables);
        ResolvedSkillsPath = new ReactivePropertySlim<string>().DisposeWith(_disposables);
        ResolvedSubagentsPath = new ReactivePropertySlim<string>().DisposeWith(_disposables);
        ResolvedMcpConfigPath = new ReactivePropertySlim<string>().DisposeWith(_disposables);
        McpDestination = new ReactivePropertySlim<string>().DisposeWith(_disposables);
        Status = new ReactivePropertySlim<string>().DisposeWith(_disposables);
        ManualMcpSnippet = new ReactivePropertySlim<string>("").DisposeWith(_disposables);
        IsInstalling = new ReactivePropertySlim<bool>().DisposeWith(_disposables);
        HasInstalledFiles = new ReactivePropertySlim<bool>().DisposeWith(_disposables);

        RuntimeSettings = new AiAgentRuntimeSettingsViewModel(
            config,
            refreshAgentProviders,
            probesProviders,
            runtime
        ).DisposeWith(_disposables);
        _installations = installations
            ?? ExternalAgentInstallations.Create(config, RuntimeSettings.Locator, command => RunMcpCli(command));

        RecomputeTargets();
        SubscribeRecompute();
        PersistOnChange();

        Install = new AsyncReactiveCommand().WithSubscribe(InstallAsync).DisposeWith(_disposables);
        ExternalAgentsStatus = new ReactivePropertySlim<string>("").DisposeWith(_disposables);
        HasSeveralUpdates = new ReactivePropertySlim<bool>().DisposeWith(_disposables);
        _listsExternalAgents = probesProviders;
        RuntimeSettings.FoundAgents.Subscribe(_ => ApplyExternalAgents()).DisposeWith(_disposables);
        _ = RefreshExternalAgentsAsync();
    }

    public AiAgentRuntimeSettingsViewModel RuntimeSettings { get; }

    public IReadOnlyList<AgentChoiceItem> AgentChoices { get; }

    public IReadOnlyList<InstallScopeItem> ScopeChoices { get; }

    public ReactivePropertySlim<AgentChoiceItem> SelectedAgent { get; }

    public ReactivePropertySlim<InstallScopeItem> SelectedScope { get; }

    public ReactivePropertySlim<string> ProjectRoot { get; }

    public ReactivePropertySlim<string> SkillsDirectory { get; }

    public ReactivePropertySlim<string> SubagentsDirectory { get; }

    public ReactivePropertySlim<string> McpConfigFileName { get; }

    public ReactivePropertySlim<string> McpServersPropertyName { get; }

    public ReactivePropertySlim<string> McpCommand { get; }

    public ReactivePropertySlim<string> McpArguments { get; }

    public ReactivePropertySlim<bool> InstallSkills { get; }

    public ReactivePropertySlim<bool> InstallSubagents { get; }

    public ReactivePropertySlim<bool> InstallMcp { get; }

    public ReactivePropertySlim<bool> FollowLiveMcpEdits { get; }

    // Offers the film-craft skill in the Agent tab, and has an install write it and name it to the MCP server.
    public ReactivePropertySlim<bool> EnableFilmCraftSkill { get; }

    public ReactivePropertySlim<bool> IsScopeSelectable { get; }

    public ReactivePropertySlim<bool> IsProjectFolderVisible { get; }

    public ReactivePropertySlim<bool> CanInstallSubagents { get; }

    // The agent's MCP registry can be written (config file) or registered (CLI).
    public ReactivePropertySlim<bool> CanInstallMcp { get; }

    // CanInstallMcp and the server binary was found (or a command was entered under Advanced).
    public ReactivePropertySlim<bool> CanInstallMcpServer { get; }

    public ReactivePropertySlim<bool> CanCustomizeMcpConfig { get; }

    public ReactivePropertySlim<string> McpUnavailableMessage { get; }

    public ReactivePropertySlim<bool> IsMcpCommandMissing { get; }

    public ReactivePropertySlim<string> ResolvedSkillsPath { get; }

    public ReactivePropertySlim<string> ResolvedSubagentsPath { get; }

    // The configuration file, or the command for an agent whose CLI registers the server.
    public ReactivePropertySlim<string> ResolvedMcpConfigPath { get; }

    // The same in a few words, where the command does not fit.
    public ReactivePropertySlim<string> McpDestination { get; }

    public ReactivePropertySlim<string> Status { get; }

    // The MCP entry to add by hand when the agent's JSON configuration has comments, which Beutl does not
    // rewrite; empty otherwise.
    public ReactivePropertySlim<string> ManualMcpSnippet { get; }

    public ReactivePropertySlim<bool> IsInstalling { get; }

    public ReactivePropertySlim<bool> HasInstalledFiles { get; }

    public ObservableCollection<string> InstalledFiles { get; } = [];

    public AsyncReactiveCommand Install { get; }

    private AgentToolkitTarget Resolve() =>
        _installations.Resolve(
            SelectedAgent.Value.Id,
            SelectedScope.Value.Scope,
            ProjectRoot.Value,
            new AgentToolkitOverrides(
                SkillsDirectory.Value,
                SubagentsDirectory.Value,
                McpConfigFileName.Value,
                McpServersPropertyName.Value
            )
        );

    // The optional skills the settings turn on (AgentToolkitOptionalGroups): an install writes them with the other
    // skills and names them to the MCP server.
    private IReadOnlySet<string> OptionalSkillGroups() => AgentToolkitOptionalGroups.FromConfig(_config);

    // Null when no server was found next to the app and no command was entered under Advanced.
    private AgentToolkitMcpServerCommand? McpServer => ParseMcpServer(McpCommand.Value, McpArguments.Value);

    // The same server, for an update that does not come from the page.
    internal static AgentToolkitMcpServerCommand? FindMcpServer(AiAgentConfig config)
    {
        (string command, string arguments) = GetMcpServerText(config);
        return ParseMcpServer(command, arguments);
    }

    // What was entered goes before the server found next to the app.
    private static (string Command, string Arguments) GetMcpServerText(AiAgentConfig config)
    {
        AgentToolkitMcpServerCommand? found = AgentToolkitMcpServerLocator.ResolveDefault();
        return (
            FirstNonEmpty(config.StdioCommand.Value, found?.Command ?? ""),
            FirstNonEmpty(
                config.StdioArguments.Value,
                found is null ? "" : string.Join(Environment.NewLine, found.Arguments)
            )
        );
    }

    private static AgentToolkitMcpServerCommand? ParseMcpServer(string command, string arguments) =>
        string.IsNullOrWhiteSpace(command)
            ? null
            : new AgentToolkitMcpServerCommand(command, AgentToolkitMcpServerCommand.ParseArguments(arguments));

    private void SubscribeRecompute()
    {
        SelectedAgent.Skip(1).Subscribe(_ => RecomputeTargets()).DisposeWith(_disposables);
        SelectedScope.Skip(1).Subscribe(_ => RecomputeTargets()).DisposeWith(_disposables);
        ProjectRoot.Skip(1).Subscribe(_ => RecomputeTargets()).DisposeWith(_disposables);
        SkillsDirectory.Skip(1).Subscribe(_ => RecomputeTargets()).DisposeWith(_disposables);
        SubagentsDirectory.Skip(1).Subscribe(_ => RecomputeTargets()).DisposeWith(_disposables);
        McpConfigFileName.Skip(1).Subscribe(_ => RecomputeTargets()).DisposeWith(_disposables);
        McpServersPropertyName.Skip(1).Subscribe(_ => RecomputeTargets()).DisposeWith(_disposables);
        McpCommand.Skip(1).Subscribe(_ => RecomputeTargets()).DisposeWith(_disposables);
        McpArguments.Skip(1).Subscribe(_ => RecomputeTargets()).DisposeWith(_disposables);
        InstallMcp.Skip(1).Subscribe(_ => RecomputeTargets()).DisposeWith(_disposables);
    }

    private void RecomputeTargets()
    {
        AgentToolkitTarget target = Resolve();
        bool custom = SelectedAgent.Value.Definition is null;

        IsScopeSelectable.Value = !custom;
        IsProjectFolderVisible.Value = custom || SelectedScope.Value.Scope == AgentInstallScope.Project;
        bool commandAvailable = McpServer is not null;
        CanInstallSubagents.Value = target.SubagentsDirectory is not null;
        CanInstallMcp.Value = target.CanRegisterMcp;
        CanCustomizeMcpConfig.Value = target.McpConfigFormat != McpConfigFormat.CodexToml;
        McpUnavailableMessage.Value = target.HasRelativeCodexHome
            ? SettingsStrings.AiAgents_CodexHomeMustBeAbsolute
            : SettingsStrings.AiAgents_McpManual;
        CanInstallMcpServer.Value = CanInstallMcp.Value && commandAvailable;
        IsMcpCommandMissing.Value = !commandAvailable;

        ResolvedSkillsPath.Value = DisplayPath(target.Root, target.SkillsDirectory);
        ResolvedSubagentsPath.Value = target.SubagentsDirectory is null
            ? SettingsStrings.AiAgents_NotSupported
            : DisplayPath(target.Root, target.SubagentsDirectory);
        ResolvedMcpConfigPath.Value =
            target.HasRelativeCodexHome ? SettingsStrings.AiAgents_CodexHomeMustBeAbsolute
            : target.McpConfigFileName is not null ? DisplayPath(target.McpConfigRoot, target.McpConfigFileName)
            : target.UseCliForMcp ? "—"
            : SettingsStrings.AiAgents_NotSupported;
        McpDestination.Value = ResolvedMcpConfigPath.Value;
        if (
            InstallMcp.Value
            && target.UseCliForMcp
            && McpServer is { } server
            && AgentToolkitInstallationManager.BuildRegistration(target, server, OptionalSkillGroups())
                is { } registration
        )
        {
            ResolvedMcpConfigPath.Value = "$ " + registration.ToDisplayString();
            // As in "claude mcp add", without what is added.
            McpDestination.Value = string.Format(
                SettingsStrings.AiAgents_McpThroughCli,
                string.Join(' ', registration.Arguments.Take(2).Prepend(registration.Executable))
            );
        }
    }

    private static string DisplayPath(string root, string relativePath)
    {
        return string.IsNullOrWhiteSpace(root) ? relativePath : Path.Combine(root, relativePath);
    }

    private void PersistOnChange()
    {
        SelectedAgent.Skip(1).Subscribe(v => _config.AgentId.Value = v.Id).DisposeWith(_disposables);
        SelectedScope.Skip(1).Subscribe(v => _config.InstallScope.Value = v.Scope.ToString()).DisposeWith(_disposables);
        ProjectRoot.Skip(1).Subscribe(v => _config.ProjectRoot.Value = v).DisposeWith(_disposables);
        SkillsDirectory.Skip(1).Subscribe(v => _config.SkillsDirectory.Value = v).DisposeWith(_disposables);
        SubagentsDirectory.Skip(1).Subscribe(v => _config.SubagentsDirectory.Value = v).DisposeWith(_disposables);
        McpConfigFileName.Skip(1).Subscribe(v => _config.McpConfigFileName.Value = v).DisposeWith(_disposables);
        McpServersPropertyName
            .Skip(1)
            .Subscribe(v => _config.McpServersPropertyName.Value = v)
            .DisposeWith(_disposables);
        InstallSkills.Skip(1).Subscribe(v => _config.InstallSkills.Value = v).DisposeWith(_disposables);
        InstallSubagents.Skip(1).Subscribe(v => _config.InstallSubagents.Value = v).DisposeWith(_disposables);
        InstallMcp.Skip(1).Subscribe(v => _config.InstallMcp.Value = v).DisposeWith(_disposables);
        FollowLiveMcpEdits.Skip(1).Subscribe(v => _config.FollowLiveMcpEdits.Value = v).DisposeWith(_disposables);
        // Written through before the targets are recomputed: the MCP command the page shows names the optional skills.
        EnableFilmCraftSkill
            .Skip(1)
            .Subscribe(v =>
            {
                _config.EnableFilmCraftSkill.Value = v;
                RecomputeTargets();
                // The installed skills now differ from the setting, or no longer do.
                _ = RefreshExternalAgentsAsync();
            })
            .DisposeWith(_disposables);
        McpCommand.Skip(1).Subscribe(v => _config.StdioCommand.Value = v).DisposeWith(_disposables);
        McpArguments.Skip(1).Subscribe(v => _config.StdioArguments.Value = v).DisposeWith(_disposables);
    }

    public async Task InstallAsync()
    {
        if (IsInstalling.Value)
            return;

        try
        {
            IsInstalling.Value = true;
            Status.Value = "";
            ManualMcpSnippet.Value = "";
            InstalledFiles.Clear();
            HasInstalledFiles.Value = false;
            RecomputeTargets();

            AgentToolkitTarget target = Resolve();
            string? mcpError =
                InstallMcp.Value && target.HasRelativeCodexHome
                    ? SettingsStrings.AiAgents_CodexHomeMustBeAbsolute
                    : null;
            if (
                mcpError is not null
                && !InstallSkills.Value
                && !(InstallSubagents.Value && target.SubagentsDirectory is not null)
            )
            {
                Status.Value = mcpError;
                return;
            }

            if (string.IsNullOrWhiteSpace(target.Root))
            {
                Status.Value = SettingsStrings.AiAgents_ProjectFolderMissing;
                return;
            }

            AgentToolkitInstallReport report = await _installations.InstallAsync(
                new AgentToolkitInstallRequest(target)
                {
                    InstallSkills = InstallSkills.Value,
                    InstallSubagents = InstallSubagents.Value,
                    InstallMcp = InstallMcp.Value,
                    McpServer = McpServer,
                    OptionalGroups = OptionalSkillGroups(),
                }
            );
            foreach (string file in ListFiles(report))
                InstalledFiles.Add(file);

            HasInstalledFiles.Value = InstalledFiles.Count > 0;
            ManualMcpSnippet.Value = report.ManualMcpEdit?.Snippet ?? "";
            Status.Value = string.Join(
                Environment.NewLine,
                [
                    string.Format(SettingsStrings.AiAgents_InstallCompleted, report.InstalledFiles.Count),
                    .. DescribeRemarks(report),
                    .. mcpError is null ? Array.Empty<string>() : [mcpError],
                ]
            );
        }
        catch (Exception ex)
        {
            Status.Value = ex.Message;
        }
        finally
        {
            await RefreshExternalAgentsAsync();
            IsInstalling.Value = false;
        }
    }

    private static IEnumerable<string> ListFiles(AgentToolkitInstallReport report) =>
        report
            .InstalledFiles.Concat(report.BackedUpFiles.Select(file => "backed up: " + file.BackupPath))
            .Concat(report.RemovedFiles.Select(file => "removed: " + file));

    // The MCP server is still to be registered, by hand or once what stopped the agent's CLI is out of the way.
    internal static bool NeedsAttention(AgentToolkitInstallReport report) =>
        report.ManualMcpEdit is not null || report.CliErrors.Count > 0;

    // What an install leaves for the user to know or to do, a line each; none when it just went through.
    internal static IEnumerable<string> DescribeRemarks(AgentToolkitInstallReport report)
    {
        if (report.BackedUpFiles.Count > 0)
            yield return string.Format(SettingsStrings.AiAgents_EditedFilesBackedUp, report.BackedUpFiles.Count);
        if (report.ManualMcpEdit is { } manual)
        {
            yield return string.Format(SettingsStrings.AiAgents_McpConfigHasComments, manual.ConfigPath);
            if (manual.ObsoleteEntries.Count > 0)
            {
                yield return string.Format(
                    SettingsStrings.AiAgents_McpConfigObsoleteEntries,
                    string.Join(", ", manual.ObsoleteEntries.Select(name => $"\"{name}\""))
                );
            }
        }

        if (report.CliErrors.Count > 0)
        {
            yield return string.Format(
                SettingsStrings.AiAgents_CliFailed,
                string.Join(Environment.NewLine, report.CliErrors)
            );
        }
    }

    internal Func<McpCliCommand, Task<McpCliResult>> RunMcpCli { get; init; } =
        command => McpCliRunner.RunAsync(command);

    private static string FirstNonEmpty(string configured, string fallback)
    {
        return string.IsNullOrWhiteSpace(configured) ? fallback : configured;
    }

    public void Dispose()
    {
        _disposables.Dispose();
    }
}

public sealed record AgentChoiceItem(string Id, string DisplayName, AgentDefinition? Definition)
{
    public AgentProviderBrand Brand => ExternalAgentRow.GetBrand(Id);
}

public sealed record InstallScopeItem(AgentInstallScope Scope, string DisplayName, string Description);
