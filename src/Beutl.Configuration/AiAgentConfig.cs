using System.ComponentModel;

using System.Reactive;
using System.Text.Json.Serialization;
using Beutl.Serialization;

namespace Beutl.Configuration;

[JsonConverter(typeof(JsonStringEnumConverter<AgentComposerSendKey>))]
public enum AgentComposerSendKey { Enter, CtrlEnter }

// #2852 removed the agent workspace root (agent tools take absolute paths), so a stored WorkspaceRoot is dropped
// rather than kept as an unknown member.
// Settings sync shares only the composer and notification preferences. The permission mode and the runtime stay per
// environment, so a mode loosened on one machine does not loosen another; the rest is this machine's setup.
[DroppedMembers("WorkspaceRoot")]
public sealed partial class AiAgentConfig : ConfigurationBase
{
    public AiAgentConfig()
    {
        ScanProperties<AiAgentConfig>();
    }

    // Empty means "use the host-computed default" (first catalog agent, project
    // scope, or the selected agent's own conventions).
    [SyncScope(SettingSyncScope.NotSynced)]
    public IProperty<string> AgentId { get; } = Property.CreateValue("");

    [SyncScope(SettingSyncScope.NotSynced)]
    public IProperty<string> InstallScope { get; } = Property.CreateValue("");

    [SyncScope(SettingSyncScope.NotSynced)]
    public IProperty<string> ProjectRoot { get; } = Property.CreateValue("");

    [SyncScope(SettingSyncScope.NotSynced)]
    public IProperty<string> SkillsDirectory { get; } = Property.CreateValue("");

    [SyncScope(SettingSyncScope.NotSynced)]
    public IProperty<string> SubagentsDirectory { get; } = Property.CreateValue("");

    [SyncScope(SettingSyncScope.NotSynced)]
    public IProperty<bool> InstallSkills { get; } = Property.CreateValue(true);

    [SyncScope(SettingSyncScope.NotSynced)]
    public IProperty<bool> InstallSubagents { get; } = Property.CreateValue(true);

    // One MCP server covers live editing of running editors and headless file editing.
    [SyncScope(SettingSyncScope.NotSynced)]
    public IProperty<bool> InstallMcp { get; } = Property.CreateValue(true);

    [SyncScope(SettingSyncScope.NotSynced)]
    public IProperty<string> McpConfigFileName { get; } = Property.CreateValue("");

    [SyncScope(SettingSyncScope.NotSynced)]
    public IProperty<string> McpServersPropertyName { get; } = Property.CreateValue("");

    // Keep legacy settings until migration succeeds, then omit this property from new saves.
    [SyncScope(SettingSyncScope.NotSynced)]
    public IProperty<string> LiveMcpToken { get; } = Property.CreateValue("");

    // Empty means "use the detected stdio launcher"; a non-empty value is the user's override, which must
    // survive reopening the settings page.
    [SyncScope(SettingSyncScope.NotSynced)]
    public IProperty<string> StdioCommand { get; } = Property.CreateValue("");

    [SyncScope(SettingSyncScope.NotSynced)]
    public IProperty<string> StdioArguments { get; } = Property.CreateValue("");

    // An empty provider ID selects the first detected runtime. The provider, the model and the effort are chosen from
    // what the CLIs installed on a machine offer, so only that machine sets them.
    [SyncScope(SettingSyncScope.PerEnvironment), SyncOwnEnvironmentOnly]
    public IProperty<string> DefaultRuntimeProviderId { get; } = Property.CreateValue("");

    // What an agent may do without asking. One machine must not loosen another, so only that machine sets it.
    [SyncScope(SettingSyncScope.PerEnvironment), SyncOwnEnvironmentOnly]
    public IProperty<string> DefaultPermissionMode { get; } = Property.CreateValue("Auto");

    [SyncScope(SettingSyncScope.PerEnvironment), SyncOwnEnvironmentOnly]
    public IProperty<string> DefaultModel { get; } = Property.CreateValue("");

    [SyncScope(SettingSyncScope.PerEnvironment), SyncOwnEnvironmentOnly]
    public IProperty<string> DefaultReasoningEffort { get; } = Property.CreateValue("");

    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<bool> SteerOnSend { get; } = Property.CreateValue(false);

    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<AgentComposerSendKey> ComposerSendKey { get; } = Property.CreateValue(AgentComposerSendKey.Enter);

    // Off by default, as each suggestion takes a little of the user's plan.
    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<bool> SuggestNextMessage { get; } = Property.CreateValue(false);

    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<bool> EnableNotifications { get; } = Property.CreateValue(true);

    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<bool> EnableNotificationSound { get; } = Property.CreateValue(true);

    [SyncScope(SettingSyncScope.NotSynced)]
    public IProperty<string> ClaudeCodeExecutablePath { get; } = Property.CreateValue("");

    [SyncScope(SettingSyncScope.NotSynced)]
    public IProperty<string> CodexExecutablePath { get; } = Property.CreateValue("");

    [SyncScope(SettingSyncScope.NotSynced)]
    public IProperty<string> CustomRuntimeProvidersJson { get; } = Property.CreateValue("");

    // Experimental: move the editor to each live MCP edit and rendered frame. Off by default because it
    // takes over the selection, playhead and scroll position.
    [SyncScope(SettingSyncScope.PerEnvironment)]
    public IProperty<bool> FollowLiveMcpEdits { get; } = Property.CreateValue(false);

    // Offers beutl-agent-film-craft, film-direction guidance from HyperFrames (Apache-2.0), in the Agent tab and in the
    // skills an install writes. Off by default, so agents get only the skills about using Beutl.
    [SyncScope(SettingSyncScope.NotSynced)]
    public IProperty<bool> EnableFilmCraftSkill { get; } = Property.CreateValue(false);

    // Offers beutl-agent-footage-editing, guidance for editing shot footage (MIT), in the same places. Off by default too.
    [SyncScope(SettingSyncScope.NotSynced)]
    public IProperty<bool> EnableFootageEditingSkill { get; } = Property.CreateValue(false);

    protected override void OnPropertyChanged(PropertyChangedEventArgs args)
    {
        base.OnPropertyChanged(args);
        if (args.PropertyName is not (nameof(Id) or nameof(Name)))
        {
            OnChanged();
        }
    }

    // Property names of the separate MCP options of earlier versions, read once for migration.
    private const string LegacyInstallStdioMcp = "InstallStdioMcp";
    private const string LegacyInstallLiveMcp = "InstallLiveMcp";

    public override void Deserialize(ICoreSerializationContext context)
    {
        base.Deserialize(context);
        // Earlier versions had separate stdio and live MCP options. A profile that turned both off
        // opted out of MCP; keep that choice instead of re-enabling the unified option.
        if (!context.Contains(nameof(InstallMcp))
            && context.Contains(LegacyInstallStdioMcp) && context.Contains(LegacyInstallLiveMcp)
            && TryReadValue(context, LegacyInstallStdioMcp, out bool stdio) && !stdio
            && TryReadValue(context, LegacyInstallLiveMcp, out bool live) && !live)
        {
            InstallMcp.Value = false;
        }
    }

    public override void Serialize(ICoreSerializationContext context)
    {
        base.Serialize(context);
        // A settings save (including startup failure recovery) must not erase the only copy
        // of a legacy credential before the endpoint has durably migrated it.
        if (string.IsNullOrWhiteSpace(LiveMcpToken.Value))
            context.SetValue(nameof(LiveMcpToken), Unit.Default);
    }
}
