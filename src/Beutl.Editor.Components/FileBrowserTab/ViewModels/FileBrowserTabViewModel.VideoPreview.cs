using System.Collections.Specialized;
using Avalonia.Threading;
using Beutl.Configuration;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Editor.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.FileBrowserTab.ViewModels;

// Watching a video in a tab of its own, where the part of it to use is chosen.
public sealed partial class FileBrowserTabViewModel
{
    private bool _followsSelection;

    private IVideoFilePreview? VideoPreview => _editorContext.GetService<IVideoFilePreview>();

    private VideoFileRanges? VideoRanges => _editorContext.GetService<VideoFileRanges>();

    internal event Action? VideoRangesChanged;

    private void InitializeVideoPreview()
    {
        SelectedItems.CollectionChanged += OnSelectionChangedForPreview;
        _disposables.Add(Disposable.Create(() => SelectedItems.CollectionChanged -= OnSelectionChangedForPreview));
        if (VideoRanges is { } ranges)
        {
            ranges.Changed += OnVideoRangesChanged;
            _disposables.Add(Disposable.Create(() => ranges.Changed -= OnVideoRangesChanged));
        }
    }

    private void OnVideoRangesChanged() => VideoRangesChanged?.Invoke();

    internal bool CanPreview(FileSystemItemViewModel item)
        => item.IsFile && item.Kind == FileKind.Video && VideoPreview != null;

    internal bool PreviewsOnDoubleClick(FileSystemItemViewModel item)
        => _editorContext.GetService<GlobalConfiguration>()?.EditorConfig.FileDoubleClickAction.Value == FileDoubleClickAction.Preview
            && CanPreview(item);

    internal VideoFileRange? GetVideoRange(FileSystemItemViewModel item)
        => item.IsFile && item.Kind == FileKind.Video ? VideoRanges?.Find(item.FullPath) : null;

    internal void Preview(FileSystemItemViewModel item)
    {
        if (_disposed || _closed > 0 || !CanPreview(item)) return;

        UsageTelemetry.Current?.Record("tool.command", "FileBrowser", "Preview");
        VideoPreview!.Open(item.FullPath);
    }

    // The preview while it shows this file, which takes the keys for it from here too.
    internal IVideoFilePreview? FindPreviewOf(FileSystemItemViewModel item)
        => CanPreview(item) && SelectedItems.Count <= 1 && VideoPreview is { } preview && preview.Shows(item.FullPath) ? preview : null;

    internal void PreviewOrToggle(FileSystemItemViewModel item)
    {
        if (FindPreviewOf(item) is { } preview) preview.TogglePlaying();
        else Preview(item);
    }

    // Several files are selected one after another, so what is selected is looked at afterwards.
    private void OnSelectionChangedForPreview(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_followsSelection) return;

        _followsSelection = true;
        Dispatcher.UIThread.Post(() =>
        {
            _followsSelection = false;
            if (!_disposed && _closed == 0 && SelectedItems is [var item] && CanPreview(item))
                VideoPreview!.Follow(item.FullPath);
        });
    }
}
