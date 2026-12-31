using Avalonia.Media.Imaging;
using Beutl.Api.Objects;
using Beutl.Api.Services;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.OutputTab;
using Beutl.Language;
using Beutl.RemoteControl;
using Beutl.Services;
using Beutl.Services.ProjectSync;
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
        DirectoryName = PlaceText.Value = Path.GetDirectoryName(fullName);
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
        int? thumbnailDecodeWidth = null)
    {
        _thumbnailDecodeWidth = thumbnailDecodeWidth;
        FullName = string.Empty;
        Name = name;
        UnclonedRepositoryId = repositoryId;
        ThumbnailUpdatedAt = thumbnailUpdatedAt;
        PlaceText.Value = ExportFormat.Day(updatedAt);
        Status.Value = RelativeTimeText.Format(updatedAt, DateTimeOffset.Now);
        ShowRemotePlaceholder.Value = !thumbnailUpdatedAt.HasValue;
    }

    // A project of another computer.
    internal RecentProjectItem(OtherComputer computer, RemoteProject project, int? thumbnailDecodeWidth = null)
    {
        _thumbnailDecodeWidth = thumbnailDecodeWidth;
        FullName = string.Empty;
        Name = project.Name;
        // As that computer writes it, which can have another system.
        DirectoryName = project.Path.LastIndexOfAny(['/', '\\']) is > 0 and var end ? project.Path[..end] : null;
        Computer = computer.Key;
        Project = project;
        HasNoThumbnail.Value = project.ThumbnailVersion is null;
        Show(computer, project);
    }

    public string FullName { get; }

    public string Name { get; }

    public string? DirectoryName { get; }

    // What stands below the name where there is room for one thing: the folder, or when a project that is not here was edited.
    internal ReactivePropertySlim<string?> PlaceText { get; } = new();

    internal Guid? UnclonedRepositoryId { get; }

    internal DateTimeOffset? ThumbnailUpdatedAt { get; }

    // The computer that has the project, unless it is this one, and what that computer tells of it.
    internal RemotePublicKey? Computer { get; }

    internal RemoteProject? Project { get; private set; }

    // There is no file here that one could open.
    internal bool IsRemoteOnly => UnclonedRepositoryId.HasValue || Computer is not null;

    internal string OpeningKey => UnclonedRepositoryId is { } id ? $"beutl://repo/open?id={id:D}"
        : Computer is { } computer ? ProjectSyncOverview.GetKey(computer, Project!.Id) : FullName;

    internal string ToolTipText => Project?.Path ?? (IsRemoteOnly ? Name : FullName);

    // Whether the project is only in the cloud, which the heading above it says.
    internal bool IsInCloud => UnclonedRepositoryId.HasValue;

    internal string OpenLabel => UnclonedRepositoryId.HasValue ? Strings.HostedGit_CloneMenu : Strings.Open;

    // Whether the project here is a copy of one in the cloud.
    internal ReactivePropertySlim<bool> IsLocalCopy { get; } = new();

    public ReactivePropertySlim<Bitmap?> Thumbnail { get; } = new();

    // False until the entry is read, so a project with a picture does not flash the placeholder first.
    public ReactivePropertySlim<bool> HasNoThumbnail { get; } = new();

    public ReactivePropertySlim<bool> ShowRemotePlaceholder { get; } = new();

    public ReactivePropertySlim<string?> Status { get; } = new();

    public ReactivePropertySlim<bool> IsMissing { get; } = new();

    // Whether the project is loaded in memory now. Only the project list keeps it up to date.
    internal ReactivePropertySlim<bool> IsLoaded { get; } = new();

    // What there is to say about the computers that share the project, in place of its folder. Null for one that nobody shares.
    internal ReactivePropertySlim<ProjectSyncLine?> Sync { get; } = new();

    // The computer that has the project is away.
    internal ReactivePropertySlim<bool> IsAway { get; } = new();

    // FullName resolved off the UI thread with the rest of the entry; null until it is read.
    internal ReactivePropertySlim<string?> CanonicalFile { get; } = new();

    // Reads the entry from disk, again when its picture is renewed. Called on the UI thread.
    public async Task LoadAsync()
    {
        CancellationToken token = _disposal.Token;
        int version = ++_loadVersion;
        ((Bitmap? Thumbnail, DateTime? LastEdited) read, string canonical) = await Task.Run(
            () => (Read(FullName, _thumbnailDecodeWidth), ProjectSession.Canonicalize(FullName)));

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

    // Takes what the computer that has the project tells of it now. Returns whether it has another picture.
    internal bool Show(OtherComputer computer, RemoteProject project)
    {
        bool hasOtherPicture = project.ThumbnailVersion != Project!.ThumbnailVersion;
        Project = project;
        IsAway.Value = !computer.IsOnline;
        PlaceText.Value = project.LastEditedAt is { } at ? ExportFormat.Day(at) : null;
        Status.Value = project.LastEditedAt is { } edited ? RelativeTimeText.Format(edited, DateTimeOffset.Now) : null;
        return hasOtherPicture;
    }

    // The picture of a project of another computer. The one before stays until there is a new one.
    internal async Task LoadPictureAsync(OtherProjects source, SemaphoreSlim concurrencyGate)
    {
        CancellationToken token = _disposal.Token;
        int version = ++_loadVersion;
        try
        {
            string? file;
            await concurrencyGate.WaitAsync(token);
            try
            {
                file = await source.GetThumbnailAsync(Computer!, Project!, token);
            }
            finally
            {
                concurrencyGate.Release();
            }

            Bitmap? bitmap = file is null ? null : await Task.Run(() => ReadBitmap(() => File.OpenRead(file), _thumbnailDecodeWidth), token);
            if (token.IsCancellationRequested || version != _loadVersion)
            {
                bitmap?.Dispose();
                return;
            }

            if (bitmap is not null || Project!.ThumbnailVersion is null)
            {
                Bitmap? previous = Thumbnail.Value;
                Thumbnail.Value = bitmap;
                previous?.Dispose();
            }

            HasNoThumbnail.Value = Thumbnail.Value is null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    internal async Task LoadRemoteThumbnailAsync(
        HostedGitRepositoryService service,
        AuthenticatedUser owner,
        SemaphoreSlim? concurrencyGate = null)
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
                ? await Task.Run(() => ReadBitmap(() => new MemoryStream(bytes, writable: false), _thumbnailDecodeWidth), token)
                : null;

            if (token.IsCancellationRequested)
            {
                bitmap?.Dispose();
                return;
            }

            Thumbnail.Value = bitmap;
            ShowRemotePlaceholder.Value = bitmap is null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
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
            DateTime lastEdited = info.LastWriteTimeUtc > thumbnail.LastWriteTimeUtc
                ? info.LastWriteTimeUtc
                : thumbnail.LastWriteTimeUtc;
            return (ReadBitmap(() => File.OpenRead(thumbnail.FullName), decodeWidth), lastEdited);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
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
        if (info.Width <= 0 || info.Height <= 0
            || info.Width > MaxThumbnailDimension || info.Height > MaxThumbnailDimension
            || (long)info.Width * info.Height > MaxThumbnailPixels)
        {
            return null;
        }

        stream.Position = 0;
        return decodeWidth is { } width && width < info.Width
            ? Bitmap.DecodeToWidth(stream, width)
            : new Bitmap(stream);
    }
}
