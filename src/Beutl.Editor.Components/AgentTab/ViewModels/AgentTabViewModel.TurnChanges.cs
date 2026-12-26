using Beutl.Agents;
using Beutl.Editor.Components.VersionControlTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.AgentTab.ViewModels;

internal sealed partial class AgentTabViewModel
{
    private AgentTurnHistoryActions TurnHistoryActions =>
        field ??= new(RevertTurnAsync, OpenChange, _host.FindTurnFrameSize, RenderTurnAsync);

    // Goes to what a turn changed, or to where it was. This tab stays in front, for the next of the changes.
    private void OpenChange(VersionChangeTarget target)
    {
        Scene? own = _editor.Object as Scene;
        (Scene Scene, string Path)[] scenes =
        [
            .. (own?.FindHierarchicalParent<Project>()?.Items.OfType<Scene>() ?? new[] { own }.OfType<Scene>()).Select(
                scene => (scene, scene.Id.Value.ToString("D"))
            ),
        ];
        var locator = _editor.GetService<ISceneLocator>();
        if (VersionChangeLocationResolver.Resolve(target, scenes, StringComparison.Ordinal) is { } location)
            locator?.Locate(location, SceneLocateOptions.RevealVisibleProperties);
        else if (
            target.Element is null
            && scenes.FirstOrDefault(scene => scene.Path == target.ScenePath) is { Scene: { } changed }
        )
            locator?.Locate(new SceneLocation { Scene = changed }, SceneLocateOptions.RevealProperties);
        else
            _editor.GetService<INotificationService>()?.ShowWarning(AgentStrings.Title, AgentStrings.LinkUnavailable);
    }

    private async Task<AgentTurnFrames?> RenderTurnAsync(Guid turnId)
    {
        try
        {
            return await _host.RenderTurnAsync(_editor, turnId, _lifetime.Token);
        }
        catch (Exception ex) when (!Beutl.Utilities.ExceptionHelpers.ContainsFatalFailure(ex))
        {
            if (!_disposed)
                s_logger.LogWarning(ex, "Could not draw what an agent turn changed.");
            return null;
        }
    }

    private void ClearTimeline()
    {
        foreach (var item in _timeline.OfType<AgentHistoryItem>())
            item.Dispose();
        _timeline.Clear();
        _workSections.Clear();
    }
}
