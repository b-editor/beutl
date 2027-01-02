using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using Beutl.Audio;
using Beutl.Audio.Effects;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Transformation;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Editor.Components.FileBrowserTab.ViewModels;

public class FileSystemItemViewModel : IDisposable
{
    // Twice the width of a tile in a pane of the usual width.
    internal const int PictureSize = 256;

    private readonly FileThumbnailService _thumbnails;
    private readonly CompositeDisposable _disposables = new();
    private CancellationTokenSource? _thumbnailCts;
    private readonly CancellationTokenSource _metadataCts = new();
    private bool _disposed;
    private bool _childrenLoaded;
    private int _mediaInfoLoad;
    private bool _showsDetails;
    private (long Length, DateTime LastWriteTime)? _detailsStamp;
    private string? _packageDisplayName;
    private FileKind? _kind;

    public FileSystemItemViewModel(FileThumbnailService thumbnails, string fullPath, bool isDirectory)
        : this(thumbnails, new FileEntry(fullPath, isDirectory))
    {
    }

    internal FileSystemItemViewModel(FileThumbnailService thumbnails, FileEntry entry)
    {
        (string fullPath, bool isDirectory) = (entry.Path, entry.IsDirectory);
        Entry = entry;
        _thumbnails = thumbnails;
        FullPath = fullPath;
        IsDirectory = isDirectory;
        FileName = Path.GetFileName(fullPath);
        if (string.IsNullOrEmpty(FileName))
        {
            FileName = fullPath; // Root directory
        }

        _packageDisplayName = isDirectory ? FolderNames.Find(fullPath) : null;
        Name = new ReactiveProperty<string>(_packageDisplayName ?? FileName);

        Extension = isDirectory ? string.Empty : Path.GetExtension(fullPath).ToLowerInvariant();
        IconSymbol = new ReactiveProperty<Icon>(GetIconSymbol()).AddTo(_disposables);

        if (isDirectory)
        {
            Children = [];
            if (!entry.IsPlace)
                AddPlaceholderIfNeeded();
        }

        IsExpanded.Subscribe(value =>
        {
            if (value && !_childrenLoaded)
            {
                LoadChildren();
            }
        }).AddTo(_disposables);

        HasThumbnail = Thumbnail.Select(t => t != null)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);
        HasPicture = Thumbnail.CombineLatest(SoundPeaks, (picture, peaks) => picture != null || peaks != null)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);
    }

    // What the listing said about it, for the order of the items.
    internal FileEntry Entry
    {
        get;
        set
        {
            field = value;
            IsMissing.Value = value.IsMissing;
        }
    }

    // Used by the project, and not there.
    internal ReactivePropertySlim<bool> IsMissing { get; } = new();

    // Null for a folder and for a file that cannot be put on the timeline.
    internal FileKind? Kind => IsDirectory ? null : _kind ??= Entry.Scene != null ? FileKind.Scene : FileKinds.Find(_thumbnails, FullPath);

    // Whether it stands for a file that is there, which can be copied, renamed and deleted. The one of a scene is the project's.
    internal bool IsFile => !IsDirectory && !IsMissing.Value && Entry.Scene == null;

    // A scene can be dragged to where it is shown, and nowhere else.
    internal bool CanDrag => CanChange || Entry.Scene != null;

    // Whether it can be renamed, moved and deleted. The folder of the node templates has to stay where it is.
    internal bool CanChange => IsDirectory ? !NodeTemplateFolder.Is(FullPath) : IsFile;

    public string FullPath { get; }

    public bool IsDirectory { get; }

    internal bool IsDisposed => _disposed;

    public string Extension { get; }

    public ReactiveProperty<Icon> IconSymbol { get; }

    public ObservableCollection<FileSystemItemViewModel>? Children { get; }

    /// <summary>
    /// The name shown for the item. A directory a package installed shows the package's name in the store, and a fixed
    /// folder its localized name, so this is not always the name on disk; that is <see cref="FileName"/>.
    /// </summary>
    public ReactiveProperty<string> Name { get; }

    internal string FileName { get; }

    // The name below a picture, which says what kind of file it is.
    internal string Title => Kind is not (null or FileKind.Scene) ? Path.GetFileNameWithoutExtension(FileName) : Name.Value;

    public ReactiveProperty<bool> IsExpanded { get; } = new(false);

    public ReactiveProperty<Bitmap?> Thumbnail { get; } = new((Bitmap?)null);

    public ReadOnlyReactivePropertySlim<bool> HasThumbnail { get; }

    // Without one, the icon of its kind is in its place.
    internal ReadOnlyReactivePropertySlim<bool> HasPicture { get; }

    // How loud a sound is along its length, as its picture.
    internal ReactivePropertySlim<float[]?> SoundPeaks { get; } = new();

    // The picture of a video at the place that the pointer is over.
    internal ReactivePropertySlim<Bitmap?> ScrubbedPicture { get; } = new();

    // メディア情報のツールチップテキスト（遅延ロード）
    public ReactiveProperty<string?> MediaInfoText { get; } = new((string?)null);

    // How long a video or a sound plays.
    internal ReactivePropertySlim<string?> DurationText { get; } = new();

    // Reads the picture and the details of the file, and again whenever it changes. Asked for by what shows the item, as a
    // folder can hold thousands of videos that are never scrolled to.
    internal void ShowDetails()
    {
        if (_showsDetails || _disposed || IsDirectory || Entry.Scene != null) return;

        _showsDetails = true;
        ReloadDetailsIfChanged();
    }

    // Lets go of the picture until the item is shown again.
    internal void HideDetails()
    {
        if (!_showsDetails) return;

        _showsDetails = false;
        _detailsStamp = null;
        _thumbnailCts?.Cancel();
        Thumbnail.Value = null;
    }

    // A template's category is read from the file; a .json that is not a loadable template
    // falls back to the file description.
    private async Task<bool> LoadTemplateInfoAsync(int load)
    {
        try
        {
            var item = await Task.Run(() => _thumbnails.Templates.TryLoadFromFile(FullPath));
            if (item == null)
                return false;

            if (!_disposed && load == _mediaInfoLoad)
            {
                IconSymbol.Value = GetTemplateIconSymbol(item.BaseType);
                MediaInfoText.Value = TypeDisplayHelpers.GetLocalizedName(item.ActualType);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static Icon GetTemplateIconSymbol(Type baseType)
    {
        if (baseType.IsAssignableTo(typeof(Element))) return Icon.Filmstrip;
        if (baseType.IsAssignableTo(typeof(ElementSet))) return Icon.Layer;
        if (baseType.IsAssignableTo(typeof(FilterEffect))) return Icon.Wand;
        if (baseType.IsAssignableTo(typeof(Transform))) return Icon.ArrowMove;
        if (baseType.IsAssignableTo(typeof(Drawable))) return Icon.Shapes;
        if (baseType.IsAssignableTo(typeof(Sound)) || baseType.IsAssignableTo(typeof(AudioEffect)))
            return Icon.MusicNote1;
        if (baseType.IsAssignableTo(typeof(Media.Brush))) return Icon.PaintBrush;
        if (baseType.IsAssignableTo(typeof(Media.Geometry))) return Icon.Pen;
        if (baseType.IsAssignableTo(typeof(Media.Pen))) return Icon.LineHorizontal1;

        return Icon.Document;
    }

    private async Task LoadMediaInfoAsync()
    {
        int load = Interlocked.Increment(ref _mediaInfoLoad);
        if (_thumbnails.IsObjectTemplateFile(FullPath))
        {
            if (await LoadTemplateInfoAsync(load) || _disposed || load != _mediaInfoLoad)
                return;

            IconSymbol.Value = GetIconSymbol();
            SetFileDescription();
            return;
        }

        if (!_thumbnails.CanGetMediaInfo(FullPath))
        {
            SetFileDescription();
            return;
        }

        try
        {
            // A reload reads the file as it is now, so an earlier load still running must not
            // replace what the reload shows.
            CancellationToken token = _metadataCts.Token;
            var info = await _thumbnails.GetMediaInfoAsync(FullPath, token);
            if (!token.IsCancellationRequested && info != null && load == Volatile.Read(ref _mediaInfoLoad))
            {
                MediaInfoText.Value = info.ToDisplayString();
                DurationText.Value = info.DurationText;
            }
        }
        catch
        {
        }
    }

    private void SetFileDescription()
    {
        try
        {
            var fileInfo = new FileInfo(FullPath);
            MediaInfoText.Value =
                $"{MediaFileInfo.FormatFileSize(fileInfo.Length)} · {fileInfo.LastWriteTime:yyyy/MM/dd}";
        }
        catch
        {
        }
    }

    private async Task LoadThumbnailAsync()
    {
        if (!_thumbnails.CanGenerateThumbnail(FullPath))
            return;

        try
        {
            CancellationToken token = StartPicture();
            var bitmap = await _thumbnails.GetThumbnailAsync(FullPath, PictureSize, token);
            if (!token.IsCancellationRequested)
            {
                Thumbnail.Value = bitmap;
            }
        }
        catch
        {
        }
    }

    private async Task LoadSoundPeaksAsync()
    {
        if (Kind != FileKind.Audio) return;

        try
        {
            CancellationToken token = StartPicture();
            float[]? peaks = await _thumbnails.GetSoundPeaksAsync(FullPath, token);
            if (!token.IsCancellationRequested)
                SoundPeaks.Value = peaks;
        }
        catch (OperationCanceledException)
        {
        }
    }

    // In place of one that is still being read. It is canceled when the item is hidden.
    private CancellationToken StartPicture()
    {
        _thumbnailCts?.Cancel();
        _thumbnailCts?.Dispose();
        _thumbnailCts = new CancellationTokenSource();
        return _thumbnailCts.Token;
    }

    private Icon GetIconSymbol()
    {
        if (IsDirectory)
        {
            return Icon.Folder;
        }

        if (NodeTemplateFolder.IsTemplate(FullPath))
        {
            return Icon.Flow;
        }

        // Named extensions win over the decoder-driven classification, so a decoder claiming an
        // extension this list already names cannot change the icon out from under it.
        Icon? named = Extension switch
        {
            ".pdf" => Icon.DocumentPdf,
            ".doc" or ".docx" => Icon.Document,
            ".txt" or ".md" or ".json" or ".xml" or ".yaml" or ".yml" => Icon.DocumentText,

            ".cs" or ".fs" or ".vb" or ".py" or ".js" or ".ts" or ".html" or ".css" or ".xaml"
                or ".axaml" => Icon.Code,

            ".zip" or ".rar" or ".7z" or ".tar" or ".gz" =>
                Icon.FolderZip,

            ".bep" => Icon.VideoClip,
            ".scene" => Icon.Filmstrip,
            ".belm" => Icon.Shapes,

            _ => null
        };

        if (named is { } icon)
        {
            return icon;
        }

        return _thumbnails.Decoders.FileExtensions.Classify(FullPath) switch
        {
            MediaFileKind.Image => Icon.Image,
            MediaFileKind.Video => Icon.Video,
            MediaFileKind.Audio => Icon.MusicNote1,
            _ => Icon.Document
        };
    }

    public void LoadChildren()
    {
        if (!IsDirectory || Children == null || _childrenLoaded)
            return;

        _childrenLoaded = true;
        Children.Clear();

        // A folder that cannot be read is shown without children.
        try
        {
            foreach (var item in FileSystemEnumerator.EnumerateDirectory(_thumbnails, FullPath))
            {
                Children.Add(item);
            }
        }
        catch (UnauthorizedAccessException)
        {
        }
        catch (IOException)
        {
        }
    }

    public void Refresh()
    {
        if (IsDirectory && Children != null)
        {
            _childrenLoaded = false;
            FileSystemEnumerator.DisposeAndClear(Children);
            if (IsExpanded.Value)
            {
                LoadChildren();
            }
            else
            {
                AddPlaceholderIfNeeded();
            }
        }
    }

    internal void RefreshEntriesForDirectory(string directory)
    {
        if (!IsDirectory || Children is null)
            return;

        if (string.Equals(FullPath, directory, StringComparison.Ordinal))
        {
            if (_childrenLoaded)
            {
                FileSystemEnumerator.RefreshCollection(_thumbnails, Children, FullPath, includeChildren: false);
            }
            else if ((Children.Count > 0) != new DirectoryInfo(FullPath)
                         .EnumerateFileSystemInfos().Any(FileSystemEnumerator.IsVisible))
            {
                Refresh();
            }
        }
        else if (_childrenLoaded)
        {
            foreach (var child in Children)
                child.RefreshEntriesForDirectory(directory);
        }
    }

    // Refresh the displayed tree without walking unopened subtrees.
    internal void RefreshLoadedEntries(bool includeChildren = true)
    {
        if (_disposed) return;
        if (!IsDirectory)
        {
            ReloadDetailsIfChanged();
            return;
        }

        // The package's name arrives from the store, and can change, while the directory keeps its path.
        string? packageDisplayName = FolderNames.Find(FullPath);
        if (packageDisplayName != _packageDisplayName)
        {
            _packageDisplayName = packageDisplayName;
            Name.Value = packageDisplayName ?? FileName;
        }

        if (!includeChildren || Entry.IsPlace) return;

        try
        {
            if (_childrenLoaded && Children is not null)
            {
                FileSystemEnumerator.RefreshCollection(_thumbnails, Children, FullPath);
                return;
            }
            RefreshEntriesForDirectory(FullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An inaccessible item must not stop catch-up for its siblings or loaded children.
        }
        if (_childrenLoaded && Children is not null)
        {
            foreach (var child in Children)
                child.RefreshLoadedEntries();
        }
    }

    private void ReloadDetailsIfChanged()
    {
        if (!_showsDetails) return;

        try
        {
            var info = new FileInfo(FullPath);
            var stamp = (info.Length, info.LastWriteTimeUtc);
            if (_detailsStamp == stamp) return;
            _detailsStamp = stamp;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        _ = LoadThumbnailAsync();
        _ = LoadSoundPeaksAsync();
        _ = LoadMediaInfoAsync();
    }

    // Reads the size and details of the listed files at or below the given paths again.
    internal void ReloadDetailsAtOrBelow(IReadOnlyCollection<string> paths)
    {
        if (_disposed)
            return;

        if (!IsDirectory)
        {
            if (_showsDetails && paths.Any(path => FilePathComparison.IsSameOrDescendantCanonicalPath(path, FullPath)))
                _ = LoadMediaInfoAsync();
        }
        else if (_childrenLoaded && Children is not null)
        {
            foreach (FileSystemItemViewModel child in Children)
                child.ReloadDetailsAtOrBelow(paths);
        }
    }

    private void AddPlaceholderIfNeeded()
    {
        try
        {
            var dirInfo = new DirectoryInfo(FullPath);
            if (dirInfo.EnumerateFileSystemInfos().Any(FileSystemEnumerator.IsVisible))
            {
                // プレースホルダーを追加して展開矢印を表示させる
                Children!.Add(new FileSystemItemViewModel(_thumbnails, FullPath, false));
            }
        }
        catch
        {
            // アクセスエラーの場合はプレースホルダーなし（展開矢印非表示）
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _metadataCts.Cancel();
        _metadataCts.Dispose();
        _thumbnailCts?.Cancel();
        _thumbnailCts?.Dispose();
        _thumbnailCts = null;

        Thumbnail.Value = null;

        if (Children != null)
        {
            FileSystemEnumerator.DisposeAndClear(Children);
        }

        _disposables.Dispose();
    }
}
