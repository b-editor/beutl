using Beutl.Agents;
using Beutl.Editor.Components.VersionControlTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Editor.VersionControl.Changes;
using Beutl.ProjectSystem;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.AgentTab.ViewModels;

internal sealed partial class AgentTabViewModel
{
    private AgentTurnHistoryActions TurnHistoryActions
        => field ??= new(RevertTurnAsync, OpenChange, _host.FindTurnFrameSize, RenderTurnAsync, FindPlayableChanges, PlayTurn);

    private SceneChanges? FindPlayableChanges(AgentTurnHistoryRecorded entry)
    {
        if (_turnPlayback is null || _editor.Object is not Scene scene)
            return null;
        string path = scene.Id.Value.ToString("D");
        return (entry.Scenes ?? []).Select(AgentTurnChanges.FromRecord)
            .FirstOrDefault(changes => changes?.ScenePath == path && !AgentTurnChange.Create(changes, scene).IsEmpty);
    }

    // The same button ends it.
    private void PlayTurn(Guid turnId, SceneChanges changes)
    {
        if (_turnPlayback?.State.Value?.TurnId == turnId)
            _turnPlayback.Stop(goBack: true);
        else
            _turnPlayback?.Start(turnId, changes);
    }

    private AgentHistoryItem CreateHistoryItem(AgentTurnHistoryRecorded entry)
    {
        var item = new AgentHistoryItem(entry, _sceneName, TurnHistoryActions);
        item.ShowPlayback(_turnPlayback?.State.Value);
        return item;
    }

    // Goes to what a turn changed, or to where it was. This tab stays in front, for the next of the changes.
    private void OpenChange(VersionChangeTarget target)
    {
        Scene? own = _editor.Object as Scene;
        (Scene Scene, string Path)[] scenes = [.. (own?.FindHierarchicalParent<Project>()?.Items.OfType<Scene>() ?? new[] { own }.OfType<Scene>())
            .Select(scene => (scene, scene.Id.Value.ToString("D")))];
        var locator = _editor.GetService<ISceneLocator>();
        if (VersionChangeLocationResolver.Resolve(target, scenes, StringComparison.Ordinal) is { } location)
            locator?.Locate(location, SceneLocateOptions.RevealVisibleProperties);
        else if (target.Element is null && scenes.FirstOrDefault(scene => scene.Path == target.ScenePath) is { Scene: { } changed })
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
