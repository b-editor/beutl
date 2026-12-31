using Beutl.Editor.Services;
using Beutl.Media.Source;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes.Utilities;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.NodeGraphTab.ViewModels;

public class NodeMonitorViewModel : NodeMemberViewModel
{
    private readonly CompositeDisposable _disposables = [];

    private readonly ReactivePropertySlim<int> _visibleViews = new();
    private readonly SerialDisposable _viewer = new();

    public NodeMonitorViewModel(
        INodeMonitor model, IPropertyEditorContext? propertyEditorContext, GraphNodeViewModel nodeViewModel)
        : base(model, propertyEditorContext, nodeViewModel)
    {
        Observable.FromEventPattern(
                h => model.ContentChanged += h,
                h => model.ContentChanged -= h)
            .ObserveOnUIDispatcher()
            .Subscribe(_ => UpdateDisplay())
            .DisposeWith(_disposables);

        // 再生中でなく展開中のときだけモニターを動かす。
        var previewPlayer = nodeViewModel.EditorContext.GetRequiredService<IPreviewPlayer>();

        var eligible = previewPlayer.IsPlaying.CombineLatest(nodeViewModel.IsExpanded)
            .Select(t => t is { First: false, Second: true })
            .DistinctUntilChanged();

        if (GraphNode is PreviewNode preview)
        {
            previewPlayer.IsPlaying.CombineLatest(nodeViewModel.IsExpanded, _visibleViews,
                    (playing, expanded, count) => (Visible: expanded && count > 0, Playing: playing))
                .DistinctUntilChanged()
                .Subscribe(state =>
                {
                    // Acquire before releasing the previous viewer so playback keeps the displayed picture.
                    _viewer.Disposable = state.Visible ? preview.AcquirePreview(render: !state.Playing) : null;
                    if (state.Visible && !state.Playing)
                        previewPlayer.RefreshNodePreview();
                })
                .DisposeWith(_disposables);
        }
        else
        {
            eligible = eligible.Do(enabled => model.IsEnabled.Value = enabled);
        }

        eligible
            .ObserveOnUIDispatcher()
            .Where(v => v)
            .Subscribe(_ => UpdateDisplay())
            .DisposeWith(_disposables);
    }

    internal IDisposable ShowPreview()
    {
        _visibleViews.Value++;
        return Disposable.Create(() => _visibleViews.Value--);
    }

    public new INodeMonitor? Model => base.Model as INodeMonitor;

    public ReactivePropertySlim<string?> DisplayText { get; } = new();

    public Ref<Media.Bitmap>? DisplayBitmap { get; private set; }

    public event EventHandler? ImageInvalidated;

    private void UpdateDisplay()
    {
        switch (Model?.ContentKind)
        {
            case NodeMonitorContentKind.Text when Model is NodeMonitor<string?> textMonitor:
                DisplayText.Value = textMonitor.Value;
                break;
            case NodeMonitorContentKind.Image when Model is NodeMonitor<Ref<Media.Bitmap>?> imageMonitor:
                UpdateImage(imageMonitor.Value);
                break;
        }
    }

    private void UpdateImage(Ref<Media.Bitmap>? source)
    {
        if (source == null)
        {
            DisplayBitmap?.Dispose();
            DisplayBitmap = null;
            ImageInvalidated?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (source.TryClone() is not { } clone) return;

        var old = DisplayBitmap;
        DisplayBitmap = clone;
        old?.Dispose();

        ImageInvalidated?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnDispose()
    {
        _disposables.Dispose();
        _viewer.Dispose();
        DisplayText.Dispose();
        DisplayBitmap?.Dispose();
        DisplayBitmap = null;
        base.OnDispose();
    }
}
