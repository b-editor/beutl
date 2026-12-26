using Avalonia.Media.Imaging;
using Beutl.Api.Objects;
using Beutl.Api.Services;
using Beutl.Editor.Components.Helpers;
using Beutl.Language;
using Beutl.Services;
using FluentIcons.Common;
using Reactive.Bindings;
using SkiaSharp;

namespace Beutl.ViewModels;

// An entry of the start page's recent projects. What comes from disk arrives later, since a project can sit on a slow
// or disconnected drive. Each entry reads on its own, so a stalled drive holds up only its own entries.
public sealed class RecentProjectItem : IDisposable
{
    private const int MaxThumbnailDimension = 1024;
    private const long MaxThumbnailPixels = 1024L * 1024L;
    private readonly CancellationTokenSource _disposal = new();

    // The width the picture is decoded to, or null to keep its own size.
    private readonly int? _thumbnailDecodeWidth;

    // Counts the reads, so a read that a newer one overtook does not show what it found.
    private int _loadVersion;

    public RecentProjectItem(string fullName)
    {
        FullName = fullName;
        Name = Path.GetFileNameWithoutExtension(fullName);
        DirectoryName = Path.GetDirectoryName(fullName);
    }

    // An entry that holds its picture at thumbnailDecodeWidth, for a list that keeps its entries while it is hidden.
    internal RecentProjectItem(string fullName, int thumbnailDecodeWidth)
        : this(fullName)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(thumbnailDecodeWidth);
        _thumbnailDecodeWidth = thumbnailDecodeWidth;
    }

    internal RecentProjectItem(
        Guid repositoryId,
        string name,
        DateTimeOffset updatedAt,
        DateTimeOffset? thumbnailUpdatedAt = null,
        int? thumbnailDecodeWidth = null
    )
    {
        _thumbnailDecodeWidth = thumbnailDecodeWidth;
        FullName = string.Empty;
        Name = name;
        UnclonedRepositoryId = repositoryId;
        ThumbnailUpdatedAt = thumbnailUpdatedAt;
        RepositoryLabel.Value = Strings.HostedGit_CloudProject;
        Status.Value = RelativeTimeText.Format(updatedAt, DateTimeOffset.Now);
        ShowRemotePlaceholder.Value = !thumbnailUpdatedAt.HasValue;
    }

    public string FullName { get; }

    public string Name { get; }

    public string? DirectoryName { get; }

    internal Guid? UnclonedRepositoryId { get; }

    internal DateTimeOffset? ThumbnailUpdatedAt { get; }

    internal bool IsRemoteOnly => UnclonedRepositoryId.HasValue;

    internal string OpeningKey => UnclonedRepositoryId is { } id ? $"beutl://repo/open?id={id:D}" : FullName;

    internal string ToolTipText => IsRemoteOnly ? Name : FullName;

    internal Icon RepositoryIcon => IsRemoteOnly ? Icon.Cloud : Icon.HardDrive;

    internal string OpenLabel => IsRemoteOnly ? Strings.HostedGit_CloneMenu : Strings.Open;

    internal ReactivePropertySlim<string?> RepositoryLabel { get; } = new();

    public ReactivePropertySlim<Bitmap?> Thumbnail { get; } = new();

    // False until the entry is read, so a project with a picture does not flash the placeholder first.
    public ReactivePropertySlim<bool> HasNoThumbnail { get; } = new();

    public ReactivePropertySlim<bool> ShowRemotePlaceholder { get; } = new();

    public ReactivePropertySlim<string?> Status { get; } = new();

    public ReactivePropertySlim<bool> IsMissing { get; } = new();

    // Whether the project is loaded in memory now. Only the project list keeps it up to date.
    internal ReactivePropertySlim<bool> IsLoaded { get; } = new();

    // FullName resolved off the UI thread with the rest of the entry; null until it is read.
    internal ReactivePropertySlim<string?> CanonicalFile { get; } = new();

    // Reads the entry from disk, again when its picture is renewed. Called on the UI thread.
    public async Task LoadAsync()
    {
        CancellationToken token = _disposal.Token;
        int version = ++_loadVersion;
        ((Bitmap? Thumbnail, DateTime? LastEdited) read, string canonical) = await Task.Run(() =>
            (Read(FullName, _thumbnailDecodeWidth), ProjectSession.Canonicalize(FullName))
        );

        if (token.IsCancellationRequested || version != _loadVersion)
        {
            read.Thumbnail?.Dispose();
            return;
        }

        // The image lets go of the old picture first, so it never draws a disposed bitmap.
        Bitmap? previous = Thumbnail.Value;
        Thumbnail.Value = read.Thumbnail;
        previous?.Dispose();
        CanonicalFile.Value = canonical;
        HasNoThumbnail.Value = read.Thumbnail is null;
        IsMissing.Value = read.LastEdited is null;
        Status.Value = read.LastEdited is { } lastEdited
            ? RelativeTimeText.Format(new DateTimeOffset(lastEdited), DateTimeOffset.Now)
            : MessageStrings.FileDoesNotExist;
    }

    internal async Task LoadRemoteThumbnailAsync(
        HostedGitRepositoryService service,
        AuthenticatedUser owner,
        SemaphoreSlim? concurrencyGate = null
    )
    {
        if (UnclonedRepositoryId is not { } repositoryId || !ThumbnailUpdatedAt.HasValue)
            return;

        CancellationToken token = _disposal.Token;
        bool entered = false;
        try
        {
            if (concurrencyGate is not null)
            {
                await concurrencyGate.WaitAsync(token);
                entered = true;
            }

            byte[]? bytes = await service.DownloadThumbnailAsync(repositoryId, owner, token);
            Bitmap? bitmap = bytes is { Length: > 0 }
                ? await Task.Run(
                    () => ReadBitmap(() => new MemoryStream(bytes, writable: false), _thumbnailDecodeWidth),
                    token
                )
                : null;

            if (token.IsCancellationRequested)
            {
                bitmap?.Dispose();
                return;
            }

            Thumbnail.Value = bitmap;
            ShowRemotePlaceholder.Value = bitmap is null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!token.IsCancellationRequested)
                ShowRemotePlaceholder.Value = true;
        }
        finally
        {
            if (entered)
                concurrencyGate!.Release();
        }
    }

    public void Dispose()
    {
        _disposal.Cancel();
        _disposal.Dispose();

        // The image lets go of it first, so it never draws a disposed bitmap.
        Bitmap? thumbnail = Thumbnail.Value;
        Thumbnail.Value = null;
        thumbnail?.Dispose();
    }

    private static (Bitmap? Thumbnail, DateTime? LastEdited) Read(string file, int? decodeWidth)
    {
        try
        {
            var info = new FileInfo(file);
            if (!info.Exists)
                return (null, null);

            var thumbnail = new FileInfo(ProjectThumbnailService.GetPath(file));
            if (!thumbnail.Exists)
                return (null, info.LastWriteTimeUtc);

            // Saving a scene leaves the project file alone, while closing the project renews the picture.
            DateTime lastEdited =
                info.LastWriteTimeUtc > thumbnail.LastWriteTimeUtc ? info.LastWriteTimeUtc : thumbnail.LastWriteTimeUtc;
            return (ReadBitmap(() => File.OpenRead(thumbnail.FullName), decodeWidth), lastEdited);
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (null, null);
        }
    }

    private static Bitmap? ReadBitmap(Func<Stream> open, int? decodeWidth = null)
    {
        try
        {
            using Stream stream = open();
            return ReadValidatedBitmap(stream, decodeWidth);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A damaged picture is the same as none.
            return null;
        }
    }

    private static Bitmap? ReadValidatedBitmap(Stream stream, int? decodeWidth)
    {
        if (!stream.CanSeek || stream.Length is <= 0 or > HostedGitRepositoryService.MaxThumbnailBytes)
            return null;

        using SKData? data = SKData.Create(stream);
        if (data is null)
            return null;

        using SKCodec? codec = SKCodec.Create(data);
        if (codec is null)
            return null;

        SKImageInfo info = codec.Info;
        if (
            info.Width <= 0
            || info.Height <= 0
            || info.Width > MaxThumbnailDimension
            || info.Height > MaxThumbnailDimension
            || (long)info.Width * info.Height > MaxThumbnailPixels
        )
        {
            return null;
        }

        stream.Position = 0;
        return decodeWidth is { } width && width < info.Width
            ? Bitmap.DecodeToWidth(stream, width)
            : new Bitmap(stream);
    }
}
