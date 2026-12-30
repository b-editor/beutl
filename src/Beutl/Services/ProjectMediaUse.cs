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
    // Null for a scene that has to be looked at again.
    private readonly Dictionary<Scene, IReadOnlyList<MediaReference>?> _scenes = new(ReferenceEqualityComparer.Instance);
    private Project? _project;

    public ProjectMediaUse(EditorWorkspace workspace)
    {
        _workspace = workspace;
        // As long as the workspace.
        workspace.Project.Subscribe(Follow);
    }

    public event Action? Changed;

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
                : _scenes.GetValueOrDefault(scene) ?? (_scenes[scene] = new MediaReferenceIndex(scene).GetReferences(includeSharedReferences: true));
            foreach (MediaReference reference in references)
            {
                if (MissingMediaService.GetUri(reference.Value) is { IsFile: true } uri)
                    uses.Add(new MediaUse(Path.GetFullPath(uri.LocalPath), scene, reference.Element));
            }
        }

        return uses;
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
        foreach (Scene scene in _scenes.Keys)
            scene.Edited -= OnEdited;
        _scenes.Clear();
        foreach (Scene scene in _project?.Items.OfType<Scene>() ?? [])
        {
            if (_scenes.TryAdd(scene, null))
                scene.Edited += OnEdited;
        }

        Changed?.Invoke();
    }

    private void OnEdited(object? sender, EventArgs e)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnEdited(sender, e));
            return;
        }

        // The sender can be what was edited in the scene.
        foreach (Scene scene in _scenes.Keys)
        {
            if (sender is not Scene || ReferenceEquals(sender, scene))
                _scenes[scene] = null;
        }

        Changed?.Invoke();
    }
}
