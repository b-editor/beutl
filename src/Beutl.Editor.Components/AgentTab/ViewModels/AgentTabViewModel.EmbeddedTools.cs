using Beutl.Agents;
using Beutl.Editor.Components.AgentTab.GenerativeUi;

namespace Beutl.Editor.Components.AgentTab.ViewModels;

internal sealed partial class AgentTabViewModel
{
    // Which of this tab's embedded monitors compute at once.
    internal AgentEmbeddedToolLiveSlots EmbeddedToolSlots { get; } = new();

    // The editor whose tool tabs a tool card embeds, or null once this tab is closed.
    internal IEditorContext? EmbeddedToolEditor => _disposed ? null : _editor;

    // The live object a tool card's target names in this tab's scene, or null when it cannot be edited here now.
    internal AgentLiveObject? FindToolTarget(AgentUiToolTarget target)
        => FindLiveObject(target.ObjectId, target.ElementId, target.SceneId);
}
