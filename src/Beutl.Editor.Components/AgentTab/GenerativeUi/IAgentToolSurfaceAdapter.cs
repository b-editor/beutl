using Beutl.Agents;
using Beutl.Editor.Components.AgentTab.ViewModels;

namespace Beutl.Editor.Components.AgentTab.GenerativeUi;

internal sealed record AgentToolSurfaceMatch(AgentUiSurface Surface, bool PromoteToTimeline);

internal interface IAgentToolSurfaceAdapter
{
    bool CanAdapt(string toolName, string? serverName);

    AgentToolSurfaceMatch? TryAdapt(
        string toolName,
        string? serverName,
        string? input,
        string? output,
        IReadOnlyList<AgentImagePreview> images);
}

internal sealed class AgentToolSurfaceRegistry
{
    private readonly List<IAgentToolSurfaceAdapter> _adapters = [];

    public static AgentToolSurfaceRegistry Default { get; } = CreateDefault();

    public AgentToolSurfaceRegistry(IEnumerable<IAgentToolSurfaceAdapter>? adapters = null)
    {
        if (adapters is not null)
            _adapters.AddRange(adapters);
    }

    public void Register(IAgentToolSurfaceAdapter adapter)
    {
        ArgumentNullException.ThrowIfNull(adapter);
        _adapters.Add(adapter);
    }

    public AgentToolSurfaceMatch? TryAdapt(
        string toolName,
        string? serverName,
        string? input,
        string? output,
        IReadOnlyList<AgentImagePreview> images)
    {
        if (string.IsNullOrWhiteSpace(toolName))
            return null;

        foreach (var adapter in _adapters)
        {
            if (!adapter.CanAdapt(toolName, serverName))
                continue;

            var match = adapter.TryAdapt(toolName, serverName, input, output, images);
            if (match is not null && AgentUiSurfaceValidator.Validate(match.Surface).Count == 0)
                return match;
        }

        return null;
    }

    private static AgentToolSurfaceRegistry CreateDefault() => new(
    [
        new PresentUiSurfaceAdapter(),
        new ListSubtitlesSurfaceAdapter(),
        new FindGapsSurfaceAdapter(),
    ]);
}
