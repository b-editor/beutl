using System.Diagnostics;
using Avalonia.Threading;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Editor.Components.ObjectPropertyTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.AgentHost;

internal sealed partial class BeutlAgentWorkspaceHost
{
    internal Func<ProcessStartInfo, Task<bool>> LaunchMarkdownFileManagerAsync { get; set; } =
        FileManagerLauncher.LaunchAsync;

    public async Task<bool> TryOpenMarkdownLinkAsync(
        IEditorContext editor,
        string projectPath,
        AgentMarkdownLink link,
        CancellationToken cancellationToken
    )
    {
        Dispatcher.UIThread.VerifyAccess();
        cancellationToken.ThrowIfCancellationRequested();
        if (link.Kind == AgentMarkdownLinkKind.LocalFile && link.LocalPath is { } localPath)
        {
            var target = await Task.Run(
                () => AgentMarkdownLocalPath.Resolve(localPath, Path.GetDirectoryName(projectPath)),
                cancellationToken
            );
            cancellationToken.ThrowIfCancellationRequested();
            if (target is null)
                return false;
            await FileManagerLauncher.RevealAsync(
                editor.GetRequiredService<INotificationService>(),
                target.FullPath,
                target.IsDirectory,
                LaunchMarkdownFileManagerAsync,
                s_logger
            );
            return true;
        }

        return editor is EditViewModel source && await NavigateAsync(source, link, cancellationToken);
    }

    // Only the editor's own scene: its history is the one the card's edits go to, and it closes together with the card.
    public AgentLiveObject? FindLiveObject(IEditorContext editor, Guid objectId, Guid? elementId, Guid? sceneId)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (editor is not EditViewModel source || !IsAvailable(source))
            return null;
        if (
            source.EditorService.AppServices.GetService<ProjectService>() is { } projects
            && projects.IsTransitionAffecting(source.Scene.FindHierarchicalParent<Project>())
        )
            return null;

        var link = new AgentMarkdownLink(AgentMarkdownLinkKind.Object, objectId, sceneId, elementId);
        return
            FindMarkdownTarget(link, source.Scene, [source.Scene]) is { Object: { } target } found
            && target is not Scene
            ? new AgentLiveObject(target, found.Element)
            : null;
    }

    private sealed record MarkdownTarget(Scene Scene, CoreObject? Object = null, Element? Element = null);

    private static async Task<bool> NavigateAsync(
        EditViewModel source,
        AgentMarkdownLink link,
        CancellationToken cancellationToken
    )
    {
        if (!IsAvailable(source))
            return false;
        EditorService editors = source.EditorService;
        ProjectService? projects = editors.AppServices.GetService<ProjectService>();
        Project? project = source.Scene.FindHierarchicalParent<Project>() ?? projects?.CurrentProject.Value;
        if (projects?.IsTransitionAffecting(project) == true)
            return false;

        var active = editors.SelectedTabItem.Value?.Context.Value as EditViewModel;
        Scene activeScene = active is { IsDisposingOrDisposed: false } ? active.Scene : source.Scene;
        var openScenes = editors
            .TabItems.Select(tab => tab.Context.Value)
            .OfType<EditViewModel>()
            .Where(editor => !editor.IsDisposingOrDisposed)
            .Select(editor => editor.Scene);
        var scenes = new[] { activeScene, source.Scene }
            .Concat(project?.Items.OfType<Scene>() ?? [])
            .Concat(openScenes)
            .Distinct();
        if (FindMarkdownTarget(link, activeScene, scenes) is not { Scene: var scene } target)
            return false;

        EditorTabItem? tab =
            editors.TryGetTabItem(scene, out var existingTab) ? existingTab
            : scene.Uri is { IsFile: true } ? editors.GetOrCreateBackgroundTabItem(scene)
            : null;
        if (tab?.Context.Value is not EditViewModel editor || !IsAvailable(editor))
            return false;

        // The user has followed the link, so a scene in a window of its own brings that window to the front.
        if (!editors.ShowDetached(tab))
        {
            tab.IsSelected.Value = true;
            editors.SelectedTabItem.Value = tab;
        }

        IEditorClock clock = editor.GetRequiredService<IEditorClock>();
        MediaTime? seek = ResolveSeekTime(scene, editor.Player.GetFrameRate(), clock.CurrentTime.Value, link, target);

        if (seek is { } time)
        {
            if (editor.Player.IsPlaying.Value)
            {
                await editor.Player.Pause();
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsAvailable(editor))
                    return false;
            }

            if (target.Element is null)
                editor.SeekAndScroll(time);
            else
                clock.Seek(time);
        }

        if (target.Element is { } element)
        {
            if (!scene.Children.Contains(element))
                return false;
            var selection = editor.GetRequiredService<IEditorSelection>();
            if (selection.SelectedElements.Count > 1 && selection.SelectedElements.Contains(element))
                selection.SelectedElements.Replace([element]);
            selection.Select(element, notifyIfSelected: true);
            editor.LocateOnTimeline(element.Range, element.ZIndex.Value, element);
            if (target.Object is { } ownedObject && !ReferenceEquals(ownedObject, element))
                editor.RevealElementProperty(element, ownedObject, link.PropertyName);
        }
        else if (target.Object is { } standalone && standalone is not Scene)
        {
            ObjectPropertyTabViewModel.Open(editor, standalone, provider: null);
        }

        editor.Player.QueuePreviewRender();
        return true;
    }

    private static MarkdownTarget? FindMarkdownTarget(AgentMarkdownLink link, Scene active, IEnumerable<Scene> scenes)
    {
        if (link.SceneId is { } sceneId)
        {
            Scene[] matches = scenes.Where(scene => scene.Id.Value == sceneId).Take(2).ToArray();
            if (matches.Length != 1)
                return null;
            scenes = matches;
        }

        if (link.Kind is AgentMarkdownLinkKind.Time or AgentMarkdownLinkKind.Scene)
            return new(link.SceneId.HasValue ? scenes.First() : active);

        foreach (Scene scene in scenes)
        {
            if (link.Kind == AgentMarkdownLinkKind.Element)
            {
                if (scene.Children.FirstOrDefault(item => item.Id.Value == link.TargetId) is { } element)
                    return new(scene, element, element);
                continue;
            }

            CoreObject? root = link.ElementId is { } elementId
                ? scene.Children.FirstOrDefault(item => item.Id.Value == elementId)
                : scene;
            if (root is null)
                continue;
            Element? owner = null;
            var searcher = new ObjectSearcher(root, (ancestors, item) =>
            {
                if (item is not CoreObject obj || obj.Id.Value != link.TargetId)
                    return false;
                owner =
                    obj as Element
                    ?? (obj as IHierarchical)?.FindHierarchicalParent<Element>()
                    ?? ancestors.OfType<Element>().FirstOrDefault();
                return true;
            });
            if (searcher.Search() is CoreObject target)
                return new(scene, target, owner);
        }

        return null;
    }

    private static MediaTime? ResolveSeekTime(
        Scene scene,
        Rational rate,
        MediaTime currentTime,
        AgentMarkdownLink link,
        MarkdownTarget target
    )
    {
        MediaTime start = scene.Start.Value;
        MediaTime end = start + scene.Duration.Value;
        if (link.Time is { } windowTime)
        {
            // Links use the same scene-relative times as render_still.
            MediaTime offset = AgentEditFollower.Clamp(windowTime, MediaTime.Zero, scene.Duration.Value);
            return ClampToFrames(start + offset, start, end, rate);
        }
        if (target.Object is { } obj && AgentEditFollower.KeyFrameTime(obj) is { } keyFrameTime)
            return ClampToFrames(keyFrameTime, start, end, rate);
        if (target.Element is { } clip)
        {
            MediaTime first = AgentEditFollower.Clamp(clip.Range.Start, start, end);
            MediaTime last = AgentEditFollower.Clamp(clip.Range.End, first, end);
            if (currentTime < first || currentTime >= last)
                return first < last
                    ? ClampToFrames(currentTime, first, last, rate)
                    : ClampToFrames(first, start, end, rate);
        }
        return null;
    }

    private static MediaTime ClampToFrames(MediaTime time, MediaTime start, MediaTime end, Rational rate)
    {
        if (end <= start)
            return start;
        var first = start.ToFrame(rate, MidpointRounding.ToPositiveInfinity);
        var last = (end - new MediaTime(1)).ToFrame(rate, MidpointRounding.ToNegativeInfinity);
        if (last < first)
            return start;
        var frame = AgentEditFollower.Clamp(time, start, end).ToFrame(rate, MidpointRounding.AwayFromZero);
        return MediaTime.FromFrames(Math.Clamp(frame, first, last), rate);
    }
}
