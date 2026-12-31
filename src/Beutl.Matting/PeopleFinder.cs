using System.Collections.Concurrent;
using Beutl.Composition;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.RuntimeComponents;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Beutl.Matting;

/// <summary>Frames of a video whose people are wanted, or an image.</summary>
/// <param name="Path">The path of the file.</param>
/// <param name="Frames">The frames of the video, or null for an image, whose people are those of the frame 0.</param>
/// <param name="Deinterlace">How the video is read.</param>
public sealed record PeopleRequest(string Path, IReadOnlyList<int>? Frames, VideoDeinterlaceOptions Deinterlace = default);

/// <summary>Finds the people in videos and images, on this computer alone. It knows what it found until the application ends.</summary>
public sealed class PeopleFinder : IDisposable
{
    private static readonly int[] s_still = [0];
    private static readonly ILogger s_logger = Log.CreateLogger<PeopleFinder>();
    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly MediaKeys _keys = new();
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<int, PeopleInPicture>> _found = new(StringComparer.Ordinal);
    private readonly Func<DecoderRegistry> _decoders;
    private readonly ModelInstallation? _installation;
    private readonly Func<IPersonDetector>? _createDetector;

    internal PeopleFinder(Func<DecoderRegistry> decoders, ModelInstallation? installation, Func<IPersonDetector>? createDetector)
    {
        _decoders = decoders;
        _installation = installation;
        _createDetector = createDetector;
        if (installation != null)
            installation.StatusChanged += () => ModelStatusChanged?.Invoke();
    }

    /// <summary>Raised on any thread when <see cref="GetModelStatus"/> says something else.</summary>
    public event Action? ModelStatusChanged;

    /// <summary>Whether this computer can find people at all. There is no ONNX Runtime for Macs with an Intel processor.</summary>
    public bool IsAvailable => _createDetector != null;

    /// <summary>Creates the finder. Its models are listed among the components from the start.</summary>
    /// <param name="components">Has ONNX Runtime already, which the removal of backgrounds registers.</param>
    /// <param name="decoders">Reads the videos and images.</param>
    public static PeopleFinder Create(RuntimeComponentManager components, Func<DecoderRegistry> decoders)
    {
        ArgumentNullException.ThrowIfNull(components);
        ArgumentNullException.ThrowIfNull(decoders);
        var model = new PersonDetectorComponent();
        return ModelInstallation.Create(components, model, PersonDetectorComponent.DownloadSize, () => model.InstalledDirectory) is { } installation
            ? new PeopleFinder(decoders, installation, () => new PersonDetector(
                installation.Load(), new MatteDeviceChoice(Path.Combine(HomeLayout.GetPath(HomeLayout.Mattes), "people-device.txt"))))
            : new PeopleFinder(decoders, installation: null, createDetector: null);
    }

    internal static PeopleFinder Create(Func<DecoderRegistry> decoders, Func<IPersonDetector> createDetector)
        => new(decoders, installation: null, createDetector);

    /// <summary>Whether the models are there, or how far their download is.</summary>
    public ModelStatus GetModelStatus()
        => _installation?.GetStatus() ?? new ModelStatus(IsAvailable ? ModelState.Ready : ModelState.Missing, 0, 0);

    /// <summary>Downloads the models when they are not there. Returns whether they are. Canceling it stops the downloads that it started.</summary>
    public Task<bool> InstallModelAsync(CancellationToken cancellationToken)
        => _installation?.InstallAsync(cancellationToken) ?? Task.FromResult(IsAvailable);

    /// <summary>Looks at pictures. What is known already is not looked at again.</summary>
    /// <param name="requests">What to look at, first things first.</param>
    /// <param name="progress">From 0 to 1.</param>
    /// <param name="cancellationToken">Stops it. What was found until then stays known.</param>
    /// <returns>For each request what was found, by the frame. A frame that cannot be read is left out.</returns>
    public async Task<IReadOnlyList<IReadOnlyDictionary<int, PeopleInPicture>>> FindAsync(
        IReadOnlyList<PeopleRequest> requests, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(requests);
        if (_createDetector == null)
            throw new PlatformNotSupportedException("This computer cannot find people.");

        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => Find(requests, _createDetector, progress, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <inheritdoc/>
    public void Dispose() => _turn.Dispose();

    private IReadOnlyDictionary<int, PeopleInPicture>[] Find(
        IReadOnlyList<PeopleRequest> requests, Func<IPersonDetector> createDetector, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var known = new ConcurrentDictionary<int, PeopleInPicture>[requests.Count];
        var missing = new int[requests.Count][];
        // Two requests can have frames of one file in common.
        var planned = new HashSet<(object, int)>();
        for (int i = 0; i < known.Length; i++)
        {
            (string path, IReadOnlyList<int>? frames, VideoDeinterlaceOptions deinterlace) = requests[i];
            known[i] = _found.GetOrAdd(_keys.Get(path, deinterlace), static _ => new());
            missing[i] = [.. (frames ?? s_still).Where(frame => !known[i].ContainsKey(frame) && planned.Add((known[i], frame))).Order()];
        }

        int total = missing.Sum(static frames => frames.Length);
        int done = 0;
        if (total > 0)
        {
            // A few hundred megabytes in memory, so it is there only while it looks.
            using IPersonDetector detector = createDetector();
            for (int i = 0; i < known.Length; i++)
            {
                foreach ((int frame, SKBitmap? picture) in Read(requests[i], missing[i]))
                {
                    using (picture)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (picture != null)
                            known[i][frame] = detector.Find(picture);
                        progress?.Report(++done / (double)total);
                    }
                }
            }
        }

        return known;
    }

    private IEnumerable<(int Frame, SKBitmap? Picture)> Read(PeopleRequest request, int[] frames)
    {
        if (frames.Length == 0)
            yield break;

        if (request.Frames == null)
        {
            yield return (0, ReadImage(request.Path));
            yield break;
        }

        using MediaReader reader = MediaReader.Open(
            request.Path,
            new MediaOptions(MediaMode.Video)
            {
                IsBackground = true,
                PreferProxy = false,
                Deinterlace = request.Deinterlace,
                // Decoders that can make a video smaller do it. An upright one is as high as what the model looks at then.
                VideoThumbnailHeight = PersonDetector.Side,
            },
            _decoders());
        int unread = 0;
        foreach (int frame in frames)
        {
            if (!reader.ReadVideo(frame, out Ref<Bitmap>? read))
            {
                // The number of frames is an estimate for some files.
                unread++;
                yield return (frame, null);
                continue;
            }

            SKBitmap picture;
            using (read)
                picture = MattePictures.Create(read.Value);
            yield return (frame, picture);
        }

        if (unread == frames.Length)
            throw new InvalidDataException("No frame of a video could be read.");
        if (unread > 0)
            s_logger.LogWarning("{Count} of {Total} frames of a video could not be read", unread, frames.Length);
    }

    private static SKBitmap ReadImage(string path)
    {
        var source = new ImageSource();
        source.ReadFrom(new Uri(path));
        using ImageSource.Resource image = source.ToResource(new CompositionContext(MediaTime.Zero) { DisableResourceShare = true });
        return !image.IsOffline && image.Bitmap is { } bitmap
            ? MattePictures.Create(bitmap)
            : throw new InvalidDataException("An image could not be read.");
    }
}
