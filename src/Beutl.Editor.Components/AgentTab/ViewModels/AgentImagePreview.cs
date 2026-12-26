using Avalonia.Media.Imaging;
using Beutl.Agents;
using Beutl.Editor.Services;

namespace Beutl.Editor.Components.AgentTab.ViewModels;

internal sealed class AgentImagePreview : IDisposable
{
    private const long MaxToolImageBytes = 16 * 1024 * 1024;
    private const int MaxToolThumbnailWidth = 320;
    private const int MaxToolThumbnailHeight = 240;
    private readonly Func<Bitmap?> _loadThumbnail;
    private readonly Func<Bitmap?> _load;
    private Bitmap? _thumbnail;
    private bool _thumbnailLoaded;
    private bool _disposed;

    private AgentImagePreview(Func<Bitmap?> loadThumbnail, string caption, string? path, Func<Bitmap?> load)
    {
        _loadThumbnail = loadThumbnail;
        Caption = caption;
        Path = path;
        _load = load;
    }

    // Decoded when a view first shows it, not when the timeline item is built or restored.
    public Bitmap? Thumbnail
    {
        get
        {
            if (!_thumbnailLoaded)
            {
                _thumbnailLoaded = true;
                if (!_disposed)
                    _thumbnail = _loadThumbnail();
            }
            return _thumbnail;
        }
    }

    // Whether the first access could decode pixels. A header-valid but truncated image answers false, so a view can
    // hide the image tile instead of showing an empty button.
    public bool HasThumbnail => Thumbnail is not null;

    public bool HasNoThumbnail => !HasThumbnail;

    public string Caption { get; }
    public string? Path { get; }

    public Bitmap? Load() => _load();

    public void Dispose()
    {
        _disposed = true;
        _thumbnail?.Dispose();
        _thumbnail = null;
    }

    public static AgentImagePreview? FromFile(string path, string caption, Func<string, bool>? canOpen = null)
    {
        if (canOpen?.Invoke(path) == false || !Validate(() => File.OpenRead(path), AgentAttachment.MaxImageBytes))
            return null;
        return new AgentImagePreview(
            () => canOpen?.Invoke(path) != false ? AgentAttachment.DecodeThumbnail(path) : null,
            caption,
            path,
            () => canOpen?.Invoke(path) != false ? LoadFile(path) : null
        );
    }

    public static Bitmap? LoadFile(string path) => DecodeFile(path);

    internal static Bitmap? DecodeFile(string path, int? maxWidth = null, int? maxHeight = null) =>
        Decode(() => File.OpenRead(path), AgentAttachment.MaxImageBytes, maxWidth, maxHeight);

    public static AgentImagePreview? FromToolOutput(AgentToolOutput output, string caption)
    {
        string? path =
            Uri.TryCreate(output.Uri, UriKind.Absolute, out var uri)
            && uri.IsFile
            && !uri.IsUnc
            && string.IsNullOrEmpty(uri.Host)
                ? uri.LocalPath
                : null;
        Stream? Open()
        {
            if (output.Data is not { Length: > 0 } data)
                return path is null ? null : File.OpenRead(path);
            return data.Length <= (MaxToolImageBytes + 2) / 3 * 4
                ? new MemoryStream(Convert.FromBase64String(data), writable: false)
                : null;
        }

        if (!Validate(Open, MaxToolImageBytes))
            return null;
        return new AgentImagePreview(
            () => Decode(Open, MaxToolImageBytes, MaxToolThumbnailWidth, MaxToolThumbnailHeight),
            caption,
            path,
            () => Decode(Open, MaxToolImageBytes)
        );
    }

    // Of an encoded picture that Beutl drew.
    public static AgentImagePreview? FromData(byte[] data, string caption)
    {
        Stream Open() => new MemoryStream(data, writable: false);
        return Validate(Open, MaxToolImageBytes)
            ? new AgentImagePreview(
                () => Decode(Open, MaxToolImageBytes, MaxToolThumbnailWidth * 2, MaxToolThumbnailHeight * 2),
                caption,
                path: null,
                () => Decode(Open, MaxToolImageBytes)
            )
            : null;
    }

    private static bool Validate(Func<Stream?> open, long maxBytes)
    {
        try
        {
            using Stream? stream = open();
            if (stream is null)
                return false;
            ImageDecodeValidator.ValidateEncoded(stream, maxBytes);
            return true;
        }
        catch (Exception ex) when (IsImageFailure(ex))
        {
            return false;
        }
    }

    private static Bitmap? Decode(Func<Stream?> open, long maxBytes, int? maxWidth = null, int? maxHeight = null)
    {
        try
        {
            using Stream? stream = open();
            if (stream is null)
                return null;
            var (width, height) = ImageDecodeValidator.ValidateEncoded(stream, maxBytes);
            if (maxWidth is null && maxHeight is null)
                return new Bitmap(stream);
            int limitWidth = maxWidth ?? int.MaxValue;
            int limitHeight = maxHeight ?? int.MaxValue;
            if (width <= limitWidth && height <= limitHeight)
                return new Bitmap(stream);
            return (double)width / limitWidth >= (double)height / limitHeight
                ? Bitmap.DecodeToWidth(stream, limitWidth)
                : Bitmap.DecodeToHeight(stream, limitHeight);
        }
        catch (Exception ex) when (IsImageFailure(ex))
        {
            return null;
        }
    }

    private static bool IsImageFailure(Exception ex) =>
        ex
            is IOException
                or InvalidDataException
                or FormatException
                or ArgumentException
                or UnauthorizedAccessException
                or InvalidOperationException
                or NotSupportedException;
}
