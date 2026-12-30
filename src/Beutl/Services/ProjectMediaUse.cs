using System.Collections.Specialized;
using Avalonia.Threading;
using Beutl.Editor;
using Beutl.Editor.Components.FileBrowserTab;
using Beutl.Editor.Components.MissingMediaTab;
using Beutl.ProjectSystem;
using Beutl.ViewModels;

namespace Beutl.Services;

// The editor of an open scene knows what the scene uses. For the other scenes of the project it is kept here until they
// are edited, which few things do to a scene that is not open.
internal sealed class ProjectMediaUse : IProjectMediaUse
{
    private readonly EditorWorkspace _workspace;
    private readonly Dictionary<Scene, SceneUse> _scenes = new(ReferenceEqualityComparer.Instance);
    private Project? _project;

    public ProjectMediaUse(EditorWorkspace workspace)
    {
        _workspace = workspace;
        // As long as the workspace.
        workspace.Project.Subscribe(Follow);
    }

    public event Action? Changed;

    // How many times a whole scene was looked at, for tests.
    internal int ScannedScenes { get; private set; }

    public IReadOnlyList<MediaUse> GetUses()
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_project is not { } project) return [];

        Dictionary<Scene, EditViewModel> editors = new(ReferenceEqualityComparer.Instance);
        foreach (EditViewModel editor in _workspace.TabItems.Select(item => item.Context.Value).OfType<EditViewModel>())
        {
            if (!editor.IsDisposingOrDisposed)
                editors.TryAdd(editor.Scene, editor);
        }

        var uses = new List<MediaUse>();
        foreach (Scene scene in project.Items.OfType<Scene>())
        {
            IReadOnlyList<MediaReference> references = editors.TryGetValue(scene, out EditViewModel? editor)
                ? ((IMediaRepairHost)editor).GetMediaReferencesForRepair()
                : FollowScene(scene).References ??= Scan(scene);
            foreach (MediaReference reference in references)
            {
                if (MissingMediaService.GetUri(reference.Value) is { IsFile: true } uri)
                    uses.Add(new MediaUse(Path.GetFullPath(uri.LocalPath), scene, reference.Element));
            }
        }

        return uses;
    }

    private IReadOnlyList<MediaReference> Scan(Scene scene)
    {
        ScannedScenes++;
        return new MediaReferenceIndex(scene).GetReferences(includeSharedReferences: true);
    }

    private void Follow(Project? project)
    {
        _project?.Items.CollectionChanged -= OnItemsChanged;
        _project = project;
        _project?.Items.CollectionChanged += OnItemsChanged;
        FollowScenes();
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e) => FollowScenes();

    private void FollowScenes()
    {
        Scene[] scenes = [.. _project?.Items.OfType<Scene>().Distinct() ?? []];
        foreach (Scene scene in _scenes.Keys.Except(scenes).ToArray())
        {
            scene.Edited -= _scenes[scene].OnEdited;
            _scenes.Remove(scene);
        }

        foreach (Scene scene in scenes)
            FollowScene(scene);

        Changed?.Invoke();
    }

    // Also from GetUses: the editor of a scene that was just added can ask before this has heard of the scene.
    private SceneUse FollowScene(Scene scene)
    {
        if (!_scenes.TryGetValue(scene, out SceneUse? use))
        {
            _scenes[scene] = use = new SceneUse(this);
            scene.Edited += use.OnEdited;
        }

        return use;
    }

    // The sender of Scene.Edited is what was edited, so each scene has a handler of its own.
    private sealed class SceneUse(ProjectMediaUse owner)
    {
        // Null while the scene has to be looked at again.
        public IReadOnlyList<MediaReference>? References { get; set; }

        public void OnEdited(object? sender, EventArgs e)
        {
            if (!Dispatcher.UIThread.CheckAccess())
            {
                Dispatcher.UIThread.Post(() => OnEdited(sender, e));
                return;
            }

            References = null;
            owner.Changed?.Invoke();
        }
    }
}
