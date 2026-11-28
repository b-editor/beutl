using Beutl.Agents;

namespace Beutl.Editor.Components.AgentTab.ViewModels;

internal sealed class AgentSurfaceItem(
    Guid? turnId,
    string toolCallId,
    string sourceToolName,
    AgentUiSurface surface) : AgentTimelineItemViewModel(turnId)
{
    public string ToolCallId { get; } = toolCallId;
    public string SourceToolName { get; } = sourceToolName;
    public AgentUiSurface Surface { get; private set => Set(ref field, value); } = surface;

    public void UpdateSurface(AgentUiSurface surface) => Surface = surface;
}
