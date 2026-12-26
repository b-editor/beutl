using System.ComponentModel;
using System.Runtime.CompilerServices;
using Beutl.Agents;
using Beutl.AgentToolkit.Installation;

namespace Beutl.ViewModels.SettingsPages;

// An agent outside Beutl: one that Beutl's skills, subagents or MCP server are installed for, in one scope and folder, or
// one found on this PC that they can be installed for.
public sealed class ExternalAgentRow : INotifyPropertyChanged
{
    private static readonly string[] s_derived =
    [
        nameof(IsInstalled),
        nameof(Detail),
        nameof(StateLabel),
        nameof(IsUpToDate),
        nameof(AsksForAction),
        nameof(IsFolderMissing),
        nameof(CanInstall),
        nameof(CanUpdate),
        nameof(CanReinstall),
        nameof(CanUninstall),
        nameof(CanRelocate),
    ];

    private AgentToolkitInstallationStatus? _status;
    private string _progress = "";
    private string _message = "";
    private string _snippet = "";
    private bool _needsAttention;

    internal ExternalAgentRow(AgentToolkitInstallationStatus status)
        : this(status.Installation.AgentId)
    {
        _status = status;
    }

    internal ExternalAgentRow(string agentId)
    {
        AgentId = agentId;
        Name = GetName(agentId);
        Brand = GetBrand(agentId);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string AgentId { get; }

    public string Name { get; }

    public AgentProviderBrand Brand { get; }

    // Null while nothing is installed for the agent.
    internal AgentToolkitInstallationStatus? Status => _status;

    public bool IsInstalled => _status is not null;

    // Where it is installed and what, or what can be.
    public string Detail
    {
        get
        {
            if (_status is not { } status)
            {
                var target = AgentToolkitTarget.Resolve(
                    AgentId,
                    AgentInstallScope.Global,
                    "",
                    new AgentToolkitOverrides()
                );
                return string.Format(
                    SettingsStrings.AiAgents_FoundOnThisComputer,
                    JoinParts(skills: true, target.SubagentsDirectory is not null, target.CanRegisterMcp)
                );
            }

            string place = status.Installation is { Scope: AgentInstallScope.Global }
                ? SettingsStrings.AiAgents_Scope_Global
                : HomePathDisplay.Shorten(status.Installation.Root);
            return status.State == AgentToolkitInstallationState.FolderMissing
                ? place
                : $"{place} · {JoinParts(status.HasSkills, status.HasSubagents, status.HasMcp)}";
        }
    }

    public bool IsBusy => _progress.Length > 0;

    // The last action left something to do by hand.
    public bool NeedsAttention => _needsAttention && !IsBusy;

    public bool IsUpToDate => _status?.State == AgentToolkitInstallationState.UpToDate && !NeedsAttention;

    public bool AsksForAction => NeedsAttention || _status?.State == AgentToolkitInstallationState.Outdated;

    public bool IsFolderMissing => _status?.State == AgentToolkitInstallationState.FolderMissing;

    public string StateLabel =>
        NeedsAttention
            ? SettingsStrings.AiAgents_ExternalNeedsAttention
            : _status?.State switch
            {
                AgentToolkitInstallationState.UpToDate => SettingsStrings.AiAgents_ExternalUpToDate,
                AgentToolkitInstallationState.Outdated => SettingsStrings.AiAgents_ExternalOutdated,
                AgentToolkitInstallationState.FolderMissing => SettingsStrings.AiAgents_ExternalFolderMissing,
                _ => "",
            };

    // What is being done with it now.
    public string Progress => _progress;

    // What the last action left to know or to do, with the MCP entry to add by hand if there is one.
    public string Message => _message;

    public bool HasMessage => _message.Length > 0 && !IsBusy;

    public string Snippet => _snippet;

    public bool HasSnippet => _snippet.Length > 0 && !IsBusy;

    public bool CanInstall => !IsInstalled && !IsBusy;

    public bool CanUpdate => _status?.State == AgentToolkitInstallationState.Outdated;

    public bool CanReinstall => _status?.State == AgentToolkitInstallationState.UpToDate;

    public bool CanUninstall => IsInstalled && !IsFolderMissing;

    // A project can have been moved or renamed. The folder of every project is the user's own.
    public bool CanRelocate => IsFolderMissing && _status!.Installation.Scope == AgentInstallScope.Project;

    internal static string GetName(string agentId) =>
        AgentCatalog.Find(agentId)?.DisplayName ?? SettingsStrings.AiAgents_ExternalCustom;

    internal static AgentProviderBrand GetBrand(string agentId) =>
        ProviderIdOf(agentId) switch
        {
            "claude" => AgentProviderBrand.ClaudeCode,
            "codex" => AgentProviderBrand.Codex,
            var id => AgentProviderPresets.Find(id)?.Brand ?? AgentProviderBrand.Acp,
        };

    // The agent's ID among the providers of the Agent tab, whose CLIs are looked for on this PC.
    internal static string ProviderIdOf(string agentId) =>
        agentId == "claude-code" ? AgentProviderDescriptor.ClaudeCode.Id : agentId;

    // What of the installation the file manager can show: its folder of skills or subagents, or else the MCP configuration.
    internal (string Path, bool IsDirectory)? FindPlace()
    {
        if (_status?.Installation is not { } installation)
            return null;

        string? folder = new[] { installation.Skills?.Directory, installation.Subagents?.Directory }
            .OfType<string>()
            .Select(directory => Path.Combine(installation.Root, directory))
            .FirstOrDefault(Directory.Exists);
        return folder is not null ? (folder, true)
            : File.Exists(installation.McpLocation) ? (installation.McpLocation, false)
            : (installation.Root, true);
    }

    // An agent that was found is the same row once it is installed for every project.
    internal bool IsSame(ExternalAgentRow other)
    {
        if (AgentId != other.AgentId)
            return false;

        AgentToolkitInstallation? installation = _status?.Installation,
            otherInstallation = other._status?.Installation;
        return installation is not null && otherInstallation is not null
            ? AgentToolkitInstallationFinder.IsSame(installation, otherInstallation)
            : (installation ?? otherInstallation) is null or { Scope: AgentInstallScope.Global };
    }

    internal void Update(ExternalAgentRow row)
    {
        if (_status == row._status)
            return;

        _status = row._status;
        NotifyAll();
    }

    // Stays the row of the installation that goes on in another folder.
    internal void Relocate(string root)
    {
        if (_status is { } status)
            _status = status with { Installation = status.Installation with { Root = root } };
    }

    internal void Begin(string progress)
    {
        _progress = progress;
        _message = _snippet = "";
        _needsAttention = false;
        NotifyAll();
    }

    internal void Report(string message, string snippet, bool needsAttention)
    {
        (_message, _snippet, _needsAttention) = (message, snippet, needsAttention);
        NotifyAll();
    }

    internal void End()
    {
        _progress = "";
        NotifyAll();
    }

    private static string JoinParts(bool skills, bool subagents, bool mcp) =>
        string.Join(
            AgentStrings.SceneListSeparator,
            new[]
            {
                skills ? SettingsStrings.AiAgents_Skills : null,
                subagents ? SettingsStrings.AiAgents_Subagents : null,
                mcp ? SettingsStrings.AiAgents_Mcp : null,
            }.OfType<string>()
        );

    private void NotifyAll()
    {
        foreach (string name in s_derived)
            Notify(name);
        Notify(nameof(IsBusy));
        Notify(nameof(NeedsAttention));
        Notify(nameof(Progress));
        Notify(nameof(Message));
        Notify(nameof(HasMessage));
        Notify(nameof(Snippet));
        Notify(nameof(HasSnippet));
    }

    private void Notify([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
