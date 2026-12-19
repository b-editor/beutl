using System.Collections.ObjectModel;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Installation;
using Beutl.Configuration;
using Beutl.Language;
using Reactive.Bindings;

namespace Beutl.ViewModels.SettingsPages;

public sealed class AiAgentSettingsPageViewModel : IDisposable
{
    public const string CustomAgentId = "custom";

    private readonly AiAgentConfig _config;
    private readonly CompositeDisposable _disposables = [];

    // refreshAgentProviders has the open Agent tabs probe their providers again when the page rechecks its own.
    public AiAgentSettingsPageViewModel(AiAgentConfig config, Action? refreshAgentProviders = null)
        : this(config, refreshAgentProviders, probesProviders: true)
    {
    }

    // probesProviders is false for the settings of another environment (#5192): its providers are not this PC's CLIs,
    // so none is probed here. The Settings dialog hides what the page has for installing and for this PC's providers.
    internal AiAgentSettingsPageViewModel(AiAgentConfig config, Action? refreshAgentProviders, bool probesProviders)
    {
        _config = config;
        AgentToolkitMcpServerCommand? command = AgentToolkitMcpServerLocator.ResolveDefault();

        AgentChoices =
        [
            .. AgentCatalog.Agents.Select(a => new AgentChoiceItem(a.Id, a.DisplayName, a)),
            new AgentChoiceItem(CustomAgentId, SettingsStrings.AiAgents_Agent_Custom, null),
        ];
        ScopeChoices =
        [
            new InstallScopeItem(AgentInstallScope.Global, SettingsStrings.AiAgents_Scope_Global),
            new InstallScopeItem(AgentInstallScope.Project, SettingsStrings.AiAgents_Scope_Project),
        ];

        AgentChoiceItem initialAgent = AgentChoices.FirstOrDefault(a => a.Id == _config.AgentId.Value)
                                       ?? AgentChoices[0];
        InstallScopeItem initialScope = ScopeChoices.FirstOrDefault(s => s.Scope.ToString() == _config.InstallScope.Value)
                                        ?? ScopeChoices[0];

        SelectedAgent = new ReactivePropertySlim<AgentChoiceItem>(initialAgent).DisposeWith(_disposables);
        SelectedScope = new ReactivePropertySlim<InstallScopeItem>(initialScope).DisposeWith(_disposables);
        ProjectRoot = new ReactivePropertySlim<string>(_config.ProjectRoot.Value).DisposeWith(_disposables);
        SkillsDirectory = new ReactivePropertySlim<string>(_config.SkillsDirectory.Value).DisposeWith(_disposables);
        SubagentsDirectory = new ReactivePropertySlim<string>(_config.SubagentsDirectory.Value).DisposeWith(_disposables);
        McpConfigFileName = new ReactivePropertySlim<string>(_config.McpConfigFileName.Value).DisposeWith(_disposables);
        McpServersPropertyName = new ReactivePropertySlim<string>(_config.McpServersPropertyName.Value).DisposeWith(_disposables);
        // Prefer the user's saved override; fall back to the detected launcher so a fresh view model
        // (reopen, or the reinstall update-prompt path) does not silently revert a customized command.
        McpCommand = new ReactivePropertySlim<string>(
            FirstNonEmpty(_config.StdioCommand.Value, command?.Command ?? "")).DisposeWith(_disposables);
        McpArguments = new ReactivePropertySlim<string>(
            FirstNonEmpty(
                _config.StdioArguments.Value,
                command is null ? "" : string.Join(Environment.NewLine, command.Arguments)))
            .DisposeWith(_disposables);
        InstallSkills = new ReactivePropertySlim<bool>(_config.InstallSkills.Value).DisposeWith(_disposables);
        InstallSubagents = new ReactivePropertySlim<bool>(_config.InstallSubagents.Value).DisposeWith(_disposables);
        InstallMcp = new ReactivePropertySlim<bool>(_config.InstallMcp.Value).DisposeWith(_disposables);
        FollowLiveMcpEdits = new ReactivePropertySlim<bool>(_config.FollowLiveMcpEdits.Value).DisposeWith(_disposables);
        EnableFilmCraftSkill = new ReactivePropertySlim<bool>(_config.EnableFilmCraftSkill.Value).DisposeWith(_disposables);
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
        Status = new ReactivePropertySlim<string>().DisposeWith(_disposables);
        ManualMcpSnippet = new ReactivePropertySlim<string>("").DisposeWith(_disposables);
        IsInstalling = new ReactivePropertySlim<bool>().DisposeWith(_disposables);
        IsInstalled = new ReactivePropertySlim<bool>().DisposeWith(_disposables);
        HasInstalledFiles = new ReactivePropertySlim<bool>().DisposeWith(_disposables);

        RecomputeTargets();
        SubscribeRecompute();
        PersistOnChange();

        Install = new AsyncReactiveCommand()
            .WithSubscribe(InstallAsync)
            .DisposeWith(_disposables);
        RuntimeSettings = new AiAgentRuntimeSettingsViewModel(config, refreshAgentProviders, probesProviders)
            .DisposeWith(_disposables);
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

    public ReactivePropertySlim<string> ResolvedMcpConfigPath { get; }

    public ReactivePropertySlim<string> Status { get; }

    // The MCP entry to add by hand when the agent's JSON configuration has comments, which Beutl does not
    // rewrite; empty otherwise.
    public ReactivePropertySlim<string> ManualMcpSnippet { get; }

    public ReactivePropertySlim<bool> IsInstalling { get; }

    public ReactivePropertySlim<bool> IsInstalled { get; }

    public ReactivePropertySlim<bool> HasInstalledFiles { get; }

    public ObservableCollection<string> InstalledFiles { get; } = [];

    public AsyncReactiveCommand Install { get; }

    private sealed record ResolvedTargets(
        string Root,
        string SkillsDirectory,
        string? SubagentsDirectory,
        SubagentFileFormat SubagentFormat,
        string? McpConfigFileName,
        string McpConfigRoot,
        McpConfigFormat McpConfigFormat,
        string? McpConfigurationError,
        string McpServersPropertyName,
        string? McpTypeValue,
        bool UseCliForMcp);

    private ResolvedTargets Resolve()
    {
        AgentDefinition? agent = SelectedAgent.Value.Definition;
        AgentInstallScope scope = SelectedScope.Value.Scope;

        string root = agent is not null && scope == AgentInstallScope.Global
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : ProjectRoot.Value;

        string skills = FirstNonEmpty(
            SkillsDirectory.Value,
            agent?.SkillsDirectory(scope) ?? "skills");

        string? subagents = !string.IsNullOrWhiteSpace(SubagentsDirectory.Value)
            ? SubagentsDirectory.Value
            : agent is null ? "agents" : agent.SubagentsDirectory(scope);

        AgentMcpLocation? mcp = agent?.Mcp(scope);
        bool codex = mcp?.Format == McpConfigFormat.CodexToml;
        // Codex's path and root table are fixed. Shared JSON overrides belong
        // to other agents and must not redirect a Codex installation.
        string? mcpFile = codex ? mcp!.ConfigFileName
            : !string.IsNullOrWhiteSpace(McpConfigFileName.Value)
            ? McpConfigFileName.Value
            : agent is null ? ".mcp.json" : mcp?.ConfigFileName;

        string mcpRoot = root;
        string? mcpError = null;
        if (codex
            && scope == AgentInstallScope.Global
            && Environment.GetEnvironmentVariable("CODEX_HOME") is { Length: > 0 } codexHome)
        {
            if (Path.IsPathFullyQualified(codexHome))
            {
                mcpRoot = Path.GetFullPath(codexHome);
                mcpFile = "config.toml";
            }
            else
            {
                mcpFile = null;
                mcpError = SettingsStrings.AiAgents_CodexHomeMustBeAbsolute;
            }
        }

        string mcpProperty = codex ? mcp!.ServersPropertyName : FirstNonEmpty(
            McpServersPropertyName.Value,
            mcp?.ServersPropertyName ?? "mcpServers");

        // A manual file override on an agent without a known MCP location omits the "type" key,
        // which most agents infer from "command".
        string? mcpType = mcp?.StdioTypeValue;

        bool useCli = mcpError is null && mcpFile is null
                      && AgentMcpCliCommands.SupportsStdio(SelectedAgent.Value.Id, scope);

        return new ResolvedTargets(
            root, skills, subagents, agent?.SubagentFormat ?? SubagentFileFormat.Markdown,
            mcpFile, mcpRoot, mcp?.Format ?? McpConfigFormat.Json, mcpError,
            mcpProperty, mcpType, useCli);
    }

    private McpCliCommand? BuildCliMcpCommand()
        => AgentMcpCliCommands.BuildStdio(
            SelectedAgent.Value.Id,
            SelectedScope.Value.Scope,
            AgentToolkitInstallOptions.DefaultServerName,
            McpCommand.Value,
            AgentToolkitMcpServerCommand.ParseArguments(McpArguments.Value),
            McpServerEnvironment());

    // The optional skills the settings turn on (AgentToolkitOptionalGroups): an install writes them with the other
    // skills and names them to the MCP server.
    private IReadOnlySet<string> OptionalSkillGroups() => AgentToolkitOptionalGroups.FromConfig(_config);

    // The server discovers the editors of this profile through BEUTL_HOME and authenticates to
    // them itself, so the agent config never holds a process-specific URL or the bearer token.
    // Absolute, because the agent host starts the server from a working directory of its own.
    // The server reads no settings, so the entry also names the optional skills it is to serve.
    private Dictionary<string, string> McpServerEnvironment()
    {
        var environment = new Dictionary<string, string>
        {
            [BeutlEnvironment.HomeVariable] = Path.GetFullPath(BeutlEnvironment.GetHomeDirectoryPath())
        };
        IReadOnlySet<string> optionalSkills = OptionalSkillGroups();
        if (optionalSkills.Count > 0)
            environment[AgentToolkitOptionalGroups.EnvironmentVariable] = AgentToolkitOptionalGroups.Format(optionalSkills);
        return environment;
    }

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

    private ResolvedTargets? _lastTargets;

    private void RecomputeTargets()
    {
        ResolvedTargets targets = Resolve();
        if (targets != _lastTargets)
        {
            _lastTargets = targets;
            RefreshInstallation(targets);
        }

        bool custom = SelectedAgent.Value.Definition is null;

        IsScopeSelectable.Value = !custom;
        IsProjectFolderVisible.Value = custom || SelectedScope.Value.Scope == AgentInstallScope.Project;
        bool commandAvailable = !string.IsNullOrWhiteSpace(McpCommand.Value);
        CanInstallSubagents.Value = targets.SubagentsDirectory is not null;
        CanInstallMcp.Value = targets.McpConfigFileName is not null || targets.UseCliForMcp;
        CanCustomizeMcpConfig.Value = targets.McpConfigFormat != McpConfigFormat.CodexToml;
        McpUnavailableMessage.Value = targets.McpConfigurationError ?? SettingsStrings.AiAgents_McpManual;
        CanInstallMcpServer.Value = CanInstallMcp.Value && commandAvailable;
        IsMcpCommandMissing.Value = !commandAvailable;

        ResolvedSkillsPath.Value = DisplayPath(targets.Root, targets.SkillsDirectory);
        ResolvedSubagentsPath.Value = targets.SubagentsDirectory is null
            ? SettingsStrings.AiAgents_NotSupported
            : DisplayPath(targets.Root, targets.SubagentsDirectory);
        ResolvedMcpConfigPath.Value = targets.McpConfigurationError ?? (targets.McpConfigFileName is not null
            ? DisplayPath(targets.McpConfigRoot, targets.McpConfigFileName)
            : targets.UseCliForMcp && BuildCliPreview(commandAvailable) is { } cliPreview
                ? cliPreview
                : targets.UseCliForMcp ? "—" : SettingsStrings.AiAgents_NotSupported);
    }

    private string? BuildCliPreview(bool commandAvailable)
    {
        return InstallMcp.Value && commandAvailable && BuildCliMcpCommand() is { } command
            ? "$ " + command.ToDisplayString()
            : null;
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
        McpServersPropertyName.Skip(1).Subscribe(v => _config.McpServersPropertyName.Value = v).DisposeWith(_disposables);
        InstallSkills.Skip(1).Subscribe(v => _config.InstallSkills.Value = v).DisposeWith(_disposables);
        InstallSubagents.Skip(1).Subscribe(v => _config.InstallSubagents.Value = v).DisposeWith(_disposables);
        InstallMcp.Skip(1).Subscribe(v => _config.InstallMcp.Value = v).DisposeWith(_disposables);
        FollowLiveMcpEdits.Skip(1).Subscribe(v => _config.FollowLiveMcpEdits.Value = v).DisposeWith(_disposables);
        // Written through before the targets are recomputed: the MCP command the page shows names the optional skills.
        EnableFilmCraftSkill.Skip(1).Subscribe(v =>
        {
            _config.EnableFilmCraftSkill.Value = v;
            RecomputeTargets();
        }).DisposeWith(_disposables);
        McpCommand.Skip(1).Subscribe(v => _config.StdioCommand.Value = v).DisposeWith(_disposables);
        McpArguments.Skip(1).Subscribe(v => _config.StdioArguments.Value = v).DisposeWith(_disposables);
    }

    internal sealed record UninstallDestinations(string? Skills, string? Subagents, string? Mcp);

    private (UninstallDestinations Destinations, InstalledMcpTarget? Mcp, McpCliCommand? Command) FindInstallation(
        ResolvedTargets targets, AgentToolkitInstallManifest manifest)
    {
        string? InstalledDirectory(string? directory)
        {
            if (directory is null)
                return null;
            string path = AgentToolkitInstaller.GetSafeTargetPath(targets.Root, directory);
            string prefix = Path.TrimEndingDirectorySeparator(path) + Path.DirectorySeparatorChar;
            return manifest.Files.Any(file =>
                file.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && File.Exists(file.Path) && IsUnder(file.Path, path)) ? path : null;
        }

        McpCliCommand? command = targets.UseCliForMcp
            ? AgentMcpCliCommands.BuildRemove(SelectedAgent.Value.Id, SelectedScope.Value.Scope,
                AgentToolkitInstallOptions.DefaultServerName)
            : null;
        string? location = targets.McpConfigFileName is { } name
            ? AgentToolkitInstaller.GetSafeTargetPath(targets.McpConfigRoot, name)
            : command is null ? null : $"{SelectedAgent.Value.DisplayName} ({SelectedScope.Value.Scope})";
        InstalledMcpTarget? mcp = manifest.McpTargets?.FirstOrDefault(target =>
            target.IsConfigFile == (command is null)
            && (!target.IsConfigFile || File.Exists(target.Location))
            && AgentToolkitInstallManifestStore.PathComparer.Equals(target.Location, location));
        var destinations = new UninstallDestinations(
            InstalledDirectory(targets.SkillsDirectory), InstalledDirectory(targets.SubagentsDirectory), mcp?.Location);
        return (destinations, mcp, command);
    }

    private void RefreshInstallation(ResolvedTargets targets)
    {
        try
        {
            IsInstalled.Value = !string.IsNullOrWhiteSpace(targets.Root)
                && AgentToolkitInstallManifestStore.Load(AgentToolkitInstallManifestStore.GetDefaultPath()) is { } manifest
                && FindInstallation(targets, manifest).Destinations is not (null, null, null);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Paths can be incomplete while typing. The install action reports validation errors.
            IsInstalled.Value = false;
        }
    }

    internal async Task UninstallAsync(Func<UninstallDestinations, Task<UninstallDestinations?>> confirm)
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

            ResolvedTargets targets = Resolve();
            if (string.IsNullOrWhiteSpace(targets.Root))
            {
                Status.Value = SettingsStrings.AiAgents_ProjectFolderMissing;
                return;
            }

            string manifestPath = AgentToolkitInstallManifestStore.GetDefaultPath();
            AgentToolkitInstallManifest? manifest = AgentToolkitInstallManifestStore.Load(manifestPath);
            if (manifest is null)
            {
                Status.Value = SettingsStrings.AiAgents_NothingInstalled;
                return;
            }

            var (destinations, mcp, command) = FindInstallation(targets, manifest);
            if (destinations is (null, null, null))
            {
                Status.Value = targets.McpConfigurationError ?? SettingsStrings.AiAgents_NothingInstalled;
                return;
            }

            if (await confirm(destinations) is not { } selected)
                return;

            string? warning = null;
            var remaining = (manifest.McpTargets ?? []).ToList();
            if (selected.Mcp is not null && mcp is not null)
            {
                if (command is not null)
                {
                    McpCliResult result = await McpCliRunner.RunAsync(command);
                    if (!result.Success)
                        warning = $"{command.ToDisplayString()}: {result.Output}";
                }
                else if (!await AgentToolkitInstaller.RemoveMcpAsync(mcp.Location,
                             mcp.ConfigFormat ?? targets.McpConfigFormat,
                             mcp.ServersPropertyName ?? targets.McpServersPropertyName))
                {
                    warning = string.Format(SettingsStrings.AiAgents_ManualRemoval, mcp.Location);
                }

                if (warning is null)
                    remaining.Remove(mcp);
            }

            var (removed, kept) = await Task.Run(() =>
                RemoveInstalledFiles(manifestPath, manifest, selected, remaining));

            Status.Value = string.Format(SettingsStrings.AiAgents_UninstallResult,
                removed.Count, kept.Length, (manifest.McpTargets?.Count ?? 0) - remaining.Count);
            if (warning is not null)
                Status.Value += Environment.NewLine + warning;
            foreach (InstalledFileRecord file in kept)
                InstalledFiles.Add(file.Path);
            HasInstalledFiles.Value = kept.Length > 0;
        }
        catch (Exception ex)
        {
            Status.Value = ex.Message;
        }
        finally
        {
            RefreshInstallation(Resolve());
            IsInstalling.Value = false;
        }
    }

    private static (IReadOnlyList<string> Removed, InstalledFileRecord[] Kept) RemoveInstalledFiles(
        string manifestPath, AgentToolkitInstallManifest manifest, UninstallDestinations selected,
        List<InstalledMcpTarget> remaining)
    {
        InstalledFileRecord[] files = manifest.Files.Where(f =>
            (selected.Skills is not null && IsUnder(f.Path, selected.Skills))
            || (selected.Subagents is not null && IsUnder(f.Path, selected.Subagents))).ToArray();
        // Edited copies now belong to the user. Keep failed deletions registered for retry.
        var edited = new HashSet<InstalledFileRecord>();
        var removed = AgentToolkitInstallManifestStore.RemoveStaleFiles(files, new HashSet<string>(), edited);
        var kept = files.Where(f => File.Exists(f.Path)).ToArray();
        var remainingFiles = manifest.Files.Except(files).Concat(kept.Except(edited)).ToArray();
        if (remainingFiles.Length == 0 && remaining.Count == 0)
        {
            File.Delete(manifestPath);
        }
        else
        {
            AgentToolkitInstallManifestStore.Save(manifestPath, manifest with
            {
                Files = remainingFiles,
                McpTargets = remaining,
                McpLayout = remaining.Count > 0 ? remaining.Min(t => t.Layout) : manifest.McpLayout,
            });
        }

        return (removed, kept);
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

            ResolvedTargets targets = Resolve();
            bool installSubagents = InstallSubagents.Value && targets.SubagentsDirectory is not null;
            string? mcpError = InstallMcp.Value ? targets.McpConfigurationError : null;
            if (mcpError is not null && !InstallSkills.Value && !installSubagents)
            {
                Status.Value = mcpError;
                return;
            }

            if (string.IsNullOrWhiteSpace(targets.Root))
            {
                Status.Value = SettingsStrings.AiAgents_ProjectFolderMissing;
                return;
            }

            bool canWriteMcp = targets.McpConfigFileName is not null;
            bool commandAvailable = !string.IsNullOrWhiteSpace(McpCommand.Value);
            bool installMcp = InstallMcp.Value && canWriteMcp && commandAvailable;

            IReadOnlyList<AgentToolkitAsset> assets = BundledAgentToolkitAssets.Load();
            IReadOnlySet<string> optionalGroups = OptionalSkillGroups();
            // The recorded hashes tell an untouched earlier install from a file the user edited.
            AgentToolkitInstallManifest? previous =
                AgentToolkitInstallManifestStore.Load(AgentToolkitInstallManifestStore.GetDefaultPath());
            AgentToolkitInstallResult result = await AgentToolkitInstaller.InstallAsync(
                BuildInstallOptions(targets, installSubagents, installMcp) with
                {
                    PreviousFiles = previous?.Files ?? [],
                    OptionalGroups = optionalGroups,
                },
                assets);

            foreach (string file in result.InstalledFiles)
            {
                InstalledFiles.Add(file);
            }

            foreach (BackedUpFile file in result.BackedUpFiles)
            {
                InstalledFiles.Add("backed up: " + file.BackupPath);
            }

            ManualMcpSnippet.Value = result.ManualMcpEdit?.Snippet ?? "";

            // The selection can change while the command runs, and this is the one it registers.
            string cliTarget = $"{SelectedAgent.Value.DisplayName} ({SelectedScope.Value.Scope})";
            var cliErrors = new List<string>();
            bool cliRegistered = targets.UseCliForMcp
                                 && await RegisterMcpThroughCliAsync(cliErrors).ConfigureAwait(true);

            InstalledMcpTarget? mcpTarget = result.McpConfigPath is { } configPath
                ? new InstalledMcpTarget(configPath, IsConfigFile: true, AgentToolkitInstallManifest.CurrentMcpLayout)
                {
                    ServersPropertyName = targets.McpServersPropertyName,
                    ConfigFormat = targets.McpConfigFormat,
                }
                : cliRegistered
                    ? new InstalledMcpTarget(cliTarget, IsConfigFile: false, AgentToolkitInstallManifest.CurrentMcpLayout)
                    : null;
            (IReadOnlyList<string> removed, AgentToolkitInstallManifest manifest) =
                UpdateInstallManifest(targets, result, assets, optionalGroups, installSubagents, mcpTarget);
            foreach (string file in removed)
            {
                InstalledFiles.Add("removed: " + file);
            }

            HasInstalledFiles.Value = InstalledFiles.Count > 0;
            PublishInstallStatus(mcpError, cliErrors, result, manifest);
        }
        catch (Exception ex)
        {
            Status.Value = ex.Message;
        }
        finally
        {
            RefreshInstallation(Resolve());
            IsInstalling.Value = false;
        }
    }

    private AgentToolkitInstallOptions BuildInstallOptions(
        ResolvedTargets targets,
        bool installSubagents,
        bool installMcp)
    {
        return new AgentToolkitInstallOptions
        {
            AgentRoot = targets.Root,
            SkillsDirectory = targets.SkillsDirectory,
            SubagentsDirectory = targets.SubagentsDirectory ?? "agents",
            SubagentFormat = targets.SubagentFormat,
            InstallSkills = InstallSkills.Value,
            InstallSubagents = installSubagents,
            InstallMcp = installMcp,
            McpConfigFileName = targets.McpConfigFileName ?? ".mcp.json",
            McpConfigRoot = targets.McpConfigRoot,
            McpConfigFormat = targets.McpConfigFormat,
            McpServersPropertyName = targets.McpServersPropertyName,
            McpTypeValue = targets.McpTypeValue,
            McpCommand = McpCommand.Value,
            McpArguments = AgentToolkitMcpServerCommand.ParseArguments(McpArguments.Value),
            McpEnvironment = McpServerEnvironment(),
        };
    }

    private void PublishInstallStatus(
        string? mcpError,
        List<string> cliErrors,
        AgentToolkitInstallResult result,
        AgentToolkitInstallManifest manifest)
    {
        Status.Value = string.Format(SettingsStrings.AiAgents_InstallCompleted, InstalledFiles.Count);
        if (result.BackedUpFiles.Count > 0)
            Status.Value += Environment.NewLine + string.Format(SettingsStrings.AiAgents_EditedFilesBackedUp, result.BackedUpFiles.Count);
        if (result.ManualMcpEdit is { } manual)
        {
            Status.Value += Environment.NewLine + string.Format(SettingsStrings.AiAgents_McpConfigHasComments, manual.ConfigPath);
            if (manual.ObsoleteEntries.Count > 0)
            {
                Status.Value += Environment.NewLine + string.Format(
                    SettingsStrings.AiAgents_McpConfigObsoleteEntries,
                    string.Join(", ", manual.ObsoleteEntries.Select(name => $"\"{name}\"")));
            }
        }

        if (mcpError is not null)
            Status.Value += Environment.NewLine + mcpError;
        if (cliErrors.Count > 0)
        {
            Status.Value += Environment.NewLine + string.Format(
                SettingsStrings.AiAgents_CliFailed,
                string.Join(Environment.NewLine, cliErrors));
        }

        if (DescribeOutdatedMcpTargets(manifest) is { } outdated)
            Status.Value += Environment.NewLine + outdated;
    }

    // What the startup notice says. An older MCP layout means the agent config still carries the
    // separate live entry and its token; say so instead of announcing newer skills.
    internal static (string Title, string Content) BuildUpdateNotice(AgentToolkitInstallManifest? manifest)
    {
        bool mcpLayoutOutdated = AgentToolkitInstallManifestStore.IsMcpLayoutOutdated(manifest);
        string title = mcpLayoutOutdated
            ? SettingsStrings.AiAgents_McpChanged_Title
            : SettingsStrings.AiAgents_UpdateAvailable_Title;
        string content = mcpLayoutOutdated
            ? SettingsStrings.AiAgents_McpChanged_Content
            : SettingsStrings.AiAgents_UpdateAvailable_Content;
        return DescribeOutdatedMcpTargets(manifest) is { } outdated
            ? (title, content + Environment.NewLine + outdated)
            : (title, content);
    }

    // A reinstall reaches the selected agent only, so the others have to be named.
    private static string? DescribeOutdatedMcpTargets(AgentToolkitInstallManifest? manifest)
    {
        IReadOnlyList<InstalledMcpTarget> outdated = AgentToolkitInstallManifestStore.GetOutdatedMcpTargets(manifest);
        return outdated.Count > 0
            ? string.Format(SettingsStrings.AiAgents_McpTargetsNeedReinstall, string.Join(", ", outdated.Select(target => target.Location)))
            : null;
    }

    // Remove stale files from the previous install, but only under the components installed this run;
    // carry other records over for a later reinstall.
    private (IReadOnlyList<string> Removed, AgentToolkitInstallManifest Manifest) UpdateInstallManifest(
        ResolvedTargets targets,
        AgentToolkitInstallResult result,
        IReadOnlyList<AgentToolkitAsset> assets,
        IReadOnlySet<string> optionalGroups,
        bool installedSubagents,
        InstalledMcpTarget? installedMcp)
    {
        string manifestPath = AgentToolkitInstallManifestStore.GetDefaultPath();
        AgentToolkitInstallManifest? previous = AgentToolkitInstallManifestStore.Load(manifestPath);

        HashSet<string> currentPaths = result.AssetFileRecords
            .Select(r => r.Path)
            .ToHashSet(AgentToolkitInstallManifestStore.PathComparer);

        IReadOnlyList<string> removed = [];
        var carriedOver = new List<InstalledFileRecord>();
        if (previous is not null)
        {
            var pruneRoots = new List<string>();
            string root = Path.GetFullPath(targets.Root);
            if (InstallSkills.Value)
            {
                pruneRoots.Add(Path.Combine(root, targets.SkillsDirectory));
            }

            if (installedSubagents)
            {
                pruneRoots.Add(Path.Combine(root, targets.SubagentsDirectory!));
            }

            InstalledFileRecord[] inScope = previous.Files
                .Where(f => pruneRoots.Any(r => IsUnder(f.Path, r)))
                .ToArray();
            removed = AgentToolkitInstallManifestStore.RemoveStaleFiles(inScope, currentPaths);

            var removedSet = removed.ToHashSet(AgentToolkitInstallManifestStore.PathComparer);
            carriedOver.AddRange(previous.Files.Where(f =>
                !currentPaths.Contains(f.Path)
                && !removedSet.Contains(f.Path)
                && File.Exists(f.Path)));
        }

        // Advance the MCP layout only when this install replaced the entry or there is nothing to migrate,
        // and no other target is left behind; otherwise keep the old layout so the notice returns.
        IReadOnlyList<InstalledMcpTarget> mcpTargets =
            AgentToolkitInstallManifestStore.UpdateMcpTargets(previous?.McpTargets, installedMcp);
        bool mcpSettled = installedMcp is not null
                          || !InstallMcp.Value
                          || (targets.McpConfigurationError is null
                              && targets.McpConfigFileName is null && !targets.UseCliForMcp);
        int mcpLayout = mcpSettled && mcpTargets.All(target => target.Layout >= AgentToolkitInstallManifest.CurrentMcpLayout)
            ? AgentToolkitInstallManifest.CurrentMcpLayout
            : previous?.McpLayout ?? 0;
        // The hash covers the optional groups this install took, so that a change to one it left out asks for no reinstall.
        var manifest = new AgentToolkitInstallManifest(
            AgentToolkitInstallManifestStore.ComputeAssetsHash(assets.Offered(optionalGroups)),
            [.. result.AssetFileRecords, .. carriedOver],
            mcpLayout,
            mcpTargets,
            [.. optionalGroups.Order(StringComparer.Ordinal)]);
        AgentToolkitInstallManifestStore.Save(manifestPath, manifest);
        return (removed, manifest);
    }

    private static bool IsUnder(string path, string root)
    {
        // Resolve both through symlinks before comparing: a lexical check would treat a recorded path
        // under a since-retargeted symlink as in-scope, and RemoveStaleFiles would then delete the
        // link's outside target.
        string fullRoot = FilePathComparison.ResolveCanonicalPath(Path.GetFullPath(root));
        string fullPath = FilePathComparison.ResolveCanonicalPath(Path.GetFullPath(path));
        return fullPath.StartsWith(
            fullRoot.EndsWith(Path.DirectorySeparatorChar) ? fullRoot : fullRoot + Path.DirectorySeparatorChar,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    // Returns whether the agent's CLI now holds the current entry.
    private async Task<bool> RegisterMcpThroughCliAsync(List<string> errors)
    {
        if (!InstallMcp.Value
            || string.IsNullOrWhiteSpace(McpCommand.Value)
            || BuildCliMcpCommand() is not { } addCommand)
        {
            return false;
        }

        string agentId = SelectedAgent.Value.Id;
        AgentInstallScope scope = SelectedScope.Value.Scope;
        // Best-effort remove keeps re-installs idempotent; `mcp add` fails on
        // an existing server name.
        if (AgentMcpCliCommands.BuildRemove(agentId, scope, AgentToolkitInstallOptions.DefaultServerName) is { } removeCommand)
        {
            await McpCliRunner.RunAsync(removeCommand).ConfigureAwait(true);
        }

        // Earlier versions also registered a URL entry carrying the live token; drop it the same way.
        if (AgentMcpCliCommands.BuildRemove(agentId, scope, AgentToolkitInstallOptions.LegacyLiveServerName) is { } removeLegacyCommand)
        {
            await McpCliRunner.RunAsync(removeLegacyCommand).ConfigureAwait(true);
        }

        McpCliResult result = await McpCliRunner.RunAsync(addCommand).ConfigureAwait(true);
        if (!result.Success)
        {
            errors.Add($"{addCommand.ToDisplayString()}: {result.Output}");
        }

        return result.Success;
    }

    private static string FirstNonEmpty(string configured, string fallback)
    {
        return string.IsNullOrWhiteSpace(configured) ? fallback : configured;
    }

    public void Dispose()
    {
        _disposables.Dispose();
    }
}

public sealed record AgentChoiceItem(string Id, string DisplayName, AgentDefinition? Definition);

public sealed record InstallScopeItem(AgentInstallScope Scope, string DisplayName);
