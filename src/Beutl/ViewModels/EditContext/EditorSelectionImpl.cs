using Avalonia.Threading;
using Beutl.Logging;
using Beutl.ProjectSystem;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.ViewModels;

internal sealed class EditorSelectionImpl : IEditorSelection, IDisposable
{
    private readonly ILogger _logger = Log.CreateLogger<EditorSelectionImpl>();
    private readonly CompositeDisposable _disposables = [];
    private readonly ReactiveProperty<CoreObject?> _selectedObject;

    public EditorSelectionImpl()
    {
        _selectedObject = new ReactiveProperty<CoreObject?>()
            .DisposeWith(_disposables);

        // Only the object selected now is kept: a previous one, such as an effect deleted from the scene, must not stay
        // alive here, which would keep the build of its extension loaded after a reload (b-editor/beutl#5442).
        IHierarchical? watched = null;
        _selectedObject
            .Subscribe(value =>
            {
                if (watched is not null)
                    watched.DetachedFromHierarchy -= OnSelectedObjectDetachedFromHierarchy;

                watched = value as IHierarchical;
                if (watched is not null)
                    watched.DetachedFromHierarchy += OnSelectedObjectDetachedFromHierarchy;

                if (value is Element element ? !SelectedElements.Contains(element) : SelectedElements.Count > 0)
                    SelectedElements.Replace(value is Element selected ? [selected] : []);
            })
            .DisposeWith(_disposables);

        SelectedElements.Attached += element => element.DetachedFromHierarchy += OnSelectedElementDetachedFromHierarchy;
        SelectedElements.Detached += element => element.DetachedFromHierarchy -= OnSelectedElementDetachedFromHierarchy;

        SelectedLayerNumber = _selectedObject.Select(v =>
                (v as Element)?.ZIndex.GetObservable().Select(i => (int?)i) ??
                Observable.ReturnThenNever<int?>(null))
            .Switch()
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);
    }

    public IReadOnlyReactiveProperty<CoreObject?> SelectedObject => _selectedObject;

    public ReadOnlyReactivePropertySlim<int?> SelectedLayerNumber { get; }

    public CoreList<Element> SelectedElements { get; } = [];

    IReadOnlyReactiveProperty<int?> IEditorSelection.SelectedLayerNumber => SelectedLayerNumber;

    ICoreList<Element> IEditorSelection.SelectedElements => SelectedElements;

    public void Select(CoreObject? obj, bool notifyIfSelected = false)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => Select(obj, notifyIfSelected));
        }
        else if (notifyIfSelected && ReferenceEquals(_selectedObject.Value, obj))
        {
            _selectedObject.ForceNotify();
        }
        else
        {
            _selectedObject.Value = obj;
        }
    }

    private void OnSelectedObjectDetachedFromHierarchy(object? sender, HierarchyAttachmentEventArgs e)
    {
        _logger.LogInformation("Selected object detached from hierarchy, clearing selection.");
        Select(null);
    }

    private void OnSelectedElementDetachedFromHierarchy(object? sender, HierarchyAttachmentEventArgs e)
    {
        SelectedElements.Remove((Element)sender!);
    }

    public void Dispose()
    {
        if (_selectedObject.Value is IHierarchical hierarchical)
            hierarchical.DetachedFromHierarchy -= OnSelectedObjectDetachedFromHierarchy;

        SelectedElements.Clear();
        _disposables.Dispose();
    }
}
