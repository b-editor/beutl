using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Reactive.Bindings;

namespace Beutl.Editor.Components.PropertyEditors.Services;

// The brush whose window is open, for the preview, which shows a gradient's line then. Of several windows it is the one that was
// opened last.
internal sealed class OpenBrush : IDisposable
{
    private readonly List<BrushEditorViewModel> _open = [];
    private readonly ReactivePropertySlim<BrushEditorViewModel?> _current = new();

    public IReadOnlyReactiveProperty<BrushEditorViewModel?> Current => _current;

    public void Open(BrushEditorViewModel brush)
    {
        _open.Remove(brush);
        _open.Add(brush);
        _current.Value = brush;
    }

    public void Close(BrushEditorViewModel brush)
    {
        _open.Remove(brush);
        _current.Value = _open.LastOrDefault();
    }

    public void Dispose() => _current.Dispose();
}
