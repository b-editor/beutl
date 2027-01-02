using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Services;
using Beutl.ViewModels.Dock;
using Dock.Model.Controls;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.ViewModels;

// Opens the one tab of an editor that previews video files, beside the preview of the scene.
internal sealed class VideoFilePreviewHost(EditViewModel editor) : IVideoFilePreview, IDisposable
{
    private Task _closing = Task.CompletedTask;

    public VideoFilePreviewTabViewModel? Tab { get; private set; }

    public VideoFilePreviews Previews { get; } = editor.EditorService.AppServices.GetService<VideoFilePreviews>() ?? new VideoFilePreviews();

    public bool Shows(string path) => Tab is { } tab && tab.IsSelected.Value && IsSame(tab.FilePath, path);

    public void Open(string path)
    {
        if (editor.IsDisposingOrDisposed) return;

        DockHostViewModel dock = editor.DockHost;
        if (Tab is { } open)
        {
            dock.OpenToolTab(open);
            open.Load(path);
            return;
        }

        var tab = new VideoFilePreviewTabViewModel(editor, this, path);
        IToolDock? target = dock.Layout.Value is { } layout
            ? dock.Factory.FindToolDock(BeutlDockFactory.Traverse(layout).OfType<PlayerToolDockable>().FirstOrDefault())
            : null;
        Tab = tab;
        if (dock.OpenToolTab(tab, target)) tab.Load(path);
        else tab.Dispose();
    }

    public void Follow(string path)
    {
        if (Tab is { } tab && !IsSame(tab.FilePath, path)) tab.Load(path);
    }

    public void TogglePlaying() => Tab?.TogglePlaying();

    public void MarkStart() => Tab?.MarkStart();

    public void MarkEnd() => Tab?.MarkEnd();

    public Task AddAsync() => Tab?.AddAsync() ?? Task.CompletedTask;

    public Task CloseAsync(Func<string, bool> isMeant) => Previews.CloseAsync(isMeant);

    public void Closed(VideoFilePreviewTabViewModel tab, Task closing)
    {
        if (ReferenceEquals(Tab, tab)) Tab = null;
        _closing = Task.WhenAll(_closing, closing);
    }

    // Once the dock has closed the tab.
    public Task WhenClosedAsync() => _closing;

    public void Dispose() => Tab?.Dispose();

    private static bool IsSame(string first, string second) => string.Equals(first, second, PathBoundary.Comparison);
}
