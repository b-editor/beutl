using System.Runtime.ExceptionServices;
using Beutl.IO;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.AgentToolkit.Rendering;

/// <summary>
/// Writes the still PNGs of a storyboard on the thread pool, while the next frame renders, and keeps one scaled-down
/// copy of each for the contact sheet, so that the sheet is drawn from memory instead of from the files.
/// </summary>
/// <remarks>
/// A still is written as <c>Bitmap.Save</c> writes a PNG: the same 8-bit sRGB pixels, through the same staged file.
/// Only the encoding differs, <see cref="ImagePreviewEncoder.FastPngOptions"/>, so the file is a little larger and holds
/// the same pixels. One caller adds the frames, in the order of the sheet.
/// </remarks>
internal sealed class StoryboardStillWriter : IAsyncDisposable
{
    // What a frame in flight holds until its job ends: the RgbaF16 snapshot, its 8-bit sRGB copy and the encoded PNG.
    private const long BytesPerPixelInFlight = 8 + 4 + 4;
    private const long InFlightBudget = 256L * 1024 * 1024;
    private const int MaxParallelStills = 4;

    private readonly CancellationToken _token;
    private readonly string[] _labels;
    private readonly SKBitmap?[] _cells;
    private readonly List<Task> _jobs = [];
    private SemaphoreSlim? _slots;
    private ExceptionDispatchInfo? _failure;
    private int _count;
    private bool _disposed;

    // capacity is how many stills will be added at most.
    public StoryboardStillWriter(int capacity, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(capacity);
        _token = token;
        _labels = new string[capacity];
        _cells = new SKBitmap?[capacity];
    }

    /// <summary>
    /// Starts writing a still and returns once a job can take it. The writer owns <paramref name="frame"/> from the
    /// moment this returns and disposes it when its job ends; when this throws, the caller still owns it.
    /// </summary>
    /// <remarks>
    /// The frame must not be read after this returns. Waits while as many stills as fit in memory are being written, and
    /// throws the failure of an earlier still, if any, rather than render more frames the storyboard cannot use.
    /// </remarks>
    public async ValueTask AddAsync(RenderedFrameAnalysis frame, string stillPath, string label)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentException.ThrowIfNullOrWhiteSpace(stillPath);
        ArgumentNullException.ThrowIfNull(label);
        ObjectDisposedException.ThrowIf(_disposed, this);
        Volatile.Read(ref _failure)?.Throw();

        int index = _count;
        if (index >= _cells.Length)
        {
            throw new InvalidOperationException("More stills were added than the writer was made for.");
        }

        SemaphoreSlim slots = _slots ??= new SemaphoreSlim(
            GetMaxParallelStills(frame.Bitmap.Width, frame.Bitmap.Height)
        );
        await slots.WaitAsync(_token).ConfigureAwait(false);
        if (Volatile.Read(ref _failure) is { } failure)
        {
            slots.Release();
            failure.Throw();
        }

        _count++;
        _labels[index] = label;

        // Not cancellable: the job disposes the frame, which a job that never starts could not.
        _jobs.Add(Task.Run(() => Write(slots, index, frame, stillPath), CancellationToken.None));
    }

    /// <summary>Waits for every still to be written and returns the cells, in the order the stills were added.</summary>
    /// <remarks>The cells are the writer's: they stay valid until it is disposed.</remarks>
    public async ValueTask<IReadOnlyList<ContactSheetCell>> CompleteAsync()
    {
        await Task.WhenAll(_jobs).ConfigureAwait(false);
        Volatile.Read(ref _failure)?.Throw();
        _token.ThrowIfCancellationRequested();

        var cells = new ContactSheetCell[_count];
        for (int i = 0; i < cells.Length; i++)
        {
            cells[i] = ContactSheetCell.Held(_labels[i], _cells[i]!);
        }

        return cells;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        // Every job ends on its own and catches what it throws, so this waits only for the stills being written.
        await Task.WhenAll(_jobs).ConfigureAwait(false);
        _slots?.Dispose();
        foreach (SKBitmap? cell in _cells)
        {
            cell?.Dispose();
        }
    }

    // How many frames may be in flight at once: as many as the cores can spare and the memory budget holds, at least one.
    internal static int GetMaxParallelStills(int width, int height)
    {
        long bytesPerFrame = Math.Max(1, (long)width * height * BytesPerPixelInFlight);
        long byMemory = InFlightBudget / bytesPerFrame;
        long byCores = Environment.ProcessorCount / 2;
        return (int)Math.Clamp(Math.Min(byMemory, byCores), 1, MaxParallelStills);
    }

    private void Write(SemaphoreSlim slots, int index, RenderedFrameAnalysis frame, string stillPath)
    {
        try
        {
            if (Volatile.Read(ref _failure) is not null || _token.IsCancellationRequested)
            {
                return;
            }

            Bitmap bitmap = frame.Bitmap;

            // Bitmap.Save converts a color space other than sRGB, such as the linear RgbaF16 of a renderer's snapshot, to
            // 8-bit sRGB before it encodes. Convert once, for both the file and the cell: the sheet then shows what the
            // file holds.
            using Bitmap? converted = bitmap.ColorSpace.IsSrgb
                ? null
                : bitmap.Convert(BitmapColorType.Bgra8888, colorSpace: BitmapColorSpace.Srgb);
            SKBitmap pixels = (converted ?? bitmap).SKBitmap;

            WritePng(pixels, stillPath);
            _cells[index] = StoryboardRenderer.CreateCell(pixels);
        }
        catch (Exception ex)
        {
            Interlocked.CompareExchange(ref _failure, ExceptionDispatchInfo.Capture(ex), null);
        }
        finally
        {
            frame.Dispose();
            slots.Release();
        }
    }

    private static void WritePng(SKBitmap pixels, string path)
    {
        using SKPixmap pixmap = pixels.PeekPixels()
            ?? throw new IOException($"Failed to write storyboard still image to '{path}'.");

        // Encoded in memory and written from managed code, as Bitmap.Save does: an I/O exception thrown inside a stream
        // that native code writes to ends the process instead of reaching the caller.
        using SKData data = pixmap.Encode(ImagePreviewEncoder.FastPngOptions)
            ?? throw new IOException($"Failed to write storyboard still image to '{path}'.");

        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // The destination stays intact until the whole file is written.
        using var output = new StagedOutputFile(path);
        using (var stream = new FileStream(output.TemporaryPath, FileMode.CreateNew))
        {
            stream.Write(data.AsSpan());
        }

        output.Commit(CancellationToken.None);
    }
}
