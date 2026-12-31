using System.Collections.Concurrent;
using Beutl.Audio;
using Beutl.Audio.Graph;
using Beutl.Logging;
using Beutl.Matting;
using Beutl.Media.Decoding;
using Beutl.RuntimeComponents;
using Microsoft.Extensions.Logging;

namespace Beutl.Speech;

/// <summary>Whether the models that listen are there.</summary>
public enum SpeechModelState
{
    /// <summary>They have to be downloaded first.</summary>
    Missing,

    /// <summary>They are being downloaded.</summary>
    Downloading,

    /// <summary>The download failed.</summary>
    Failed,

    /// <summary>They are there.</summary>
    Ready,
}

/// <summary>How far the download of the models is.</summary>
public readonly record struct SpeechModelStatus(SpeechModelState State, long BytesDone, long BytesTotal, RuntimeComponentFailure? Failure = null);

/// <summary>A part of a media file whose words are wanted.</summary>
public sealed record TranscriptionRequest(string Media, SpeechRange Range);

/// <summary>Writes down what is said in media files, on this computer alone, and keeps it with the project.</summary>
public sealed class TranscriptionService : IDisposable
{
    private static readonly ILogger s_logger = Log.CreateLogger<TranscriptionService>();
    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly MediaKeys _keys = new();
    private readonly ConcurrentDictionary<(string Project, string Key), Transcript> _transcripts = new();
    // The key of each media file when it was last looked at, empty for one that cannot be read.
    private readonly ConcurrentDictionary<(string Project, string Media), string> _known = new();
    private readonly ConcurrentDictionary<(string Project, string Media), byte> _looking = new();
    private readonly Lock _writing = new();
    private readonly Func<DecoderRegistry> _decoders;
    private readonly ModelInstallation? _installation;

    private TranscriptionService(RuntimeComponentManager components, Func<DecoderRegistry> decoders, SpeechModelComponent model)
    {
        _decoders = decoders;
        _installation = ModelInstallation.Create(components, model, SpeechModelComponent.DownloadSize, () => model.InstalledDirectory);
        if (_installation != null)
            _installation.StatusChanged += () => ModelStatusChanged?.Invoke();
    }

    /// <summary>Raised on any thread when <see cref="GetModelStatus"/> says something else.</summary>
    public event Action? ModelStatusChanged;

    /// <summary>Raised on any thread when more of a media file is written down, or a word was corrected.</summary>
    public event Action<string>? Changed;

    /// <summary>Whether this computer can listen at all. There is no ONNX Runtime for Macs with an Intel processor.</summary>
    public bool IsAvailable => _installation != null;

    /// <summary>Creates the service. The models are listed among the components from the start.</summary>
    /// <param name="components">Has ONNX Runtime already, which the removal of backgrounds registers.</param>
    /// <param name="decoders">Reads the sound.</param>
    public static TranscriptionService Create(RuntimeComponentManager components, Func<DecoderRegistry> decoders)
    {
        ArgumentNullException.ThrowIfNull(components);
        ArgumentNullException.ThrowIfNull(decoders);
        return Create(components, decoders, new SpeechModelComponent());
    }

    internal static TranscriptionService Create(RuntimeComponentManager components, Func<DecoderRegistry> decoders, SpeechModelComponent model)
        => new(components, decoders, model);

    /// <summary>Whether the models are there, or how far their download is.</summary>
    public SpeechModelStatus GetModelStatus()
    {
        if (_installation == null)
            return new SpeechModelStatus(SpeechModelState.Missing, 0, 0);

        ModelStatus status = _installation.GetStatus();
        SpeechModelState state = status.State switch
        {
            ModelState.Downloading => SpeechModelState.Downloading,
            ModelState.Failed => SpeechModelState.Failed,
            ModelState.Ready => SpeechModelState.Ready,
            _ => SpeechModelState.Missing,
        };
        return new SpeechModelStatus(state, status.BytesDone, status.BytesTotal, status.Failure);
    }

    /// <summary>Downloads the models when they are not there. Returns whether they are. Canceling it stops the downloads that it started.</summary>
    public Task<bool> InstallModelAsync(CancellationToken cancellationToken)
        => _installation?.InstallAsync(cancellationToken) ?? Task.FromResult(false);

    /// <summary>
    /// Gets what is known of a media file without waiting for its disk, which may be one that does not answer. The file is looked at
    /// meanwhile, and <see cref="Changed"/> tells when that finds something else.
    /// </summary>
    /// <param name="project">The folder of the project that the transcripts are kept in.</param>
    /// <param name="media">The path of the media file.</param>
    /// <param name="transcript">The transcript, or null when nobody has listened to the file.</param>
    /// <returns>Whether the file was looked at before.</returns>
    public bool TryFind(string project, string media, out Transcript? transcript)
    {
        bool isKnown = _known.TryGetValue((project, media), out string? key);
        transcript = isKnown ? _transcripts.GetValueOrDefault((project, key!)) : null;
        if (_looking.TryAdd((project, media), 0))
            _ = Task.Run(() => Look(project, media));
        return isKnown;
    }

    private void Look(string project, string media)
    {
        bool isOther;
        try
        {
            isOther = !_known.TryGetValue((project, media), out string? before);
            _ = Find(project, media);
            isOther |= _known.GetValueOrDefault((project, media)) != before;
        }
        finally
        {
            _looking.TryRemove((project, media), out _);
        }

        if (isOther)
            Changed?.Invoke(media);
    }

    // Reads the media file and the transcript where they are not known.
    internal Transcript? Find(string project, string media)
    {
        string key = GetKey(media) ?? "";
        Transcript? transcript = null;
        if (key.Length > 0 && !_transcripts.TryGetValue((project, key), out transcript) && TranscriptFiles.Read(project, key) is { } read)
            transcript = _transcripts.GetOrAdd((project, key), read);
        _known[(project, media)] = key;
        return transcript;
    }

    /// <summary>
    /// Changes what is known of a media file. Someone may correct a word while more of the file is being written down, so say what is to
    /// change, and not how all of it is to be.
    /// </summary>
    public void Update(string project, string media, Func<Transcript, Transcript> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        string key = _known.GetValueOrDefault((project, media)) is { Length: > 0 } known ? known : GetKey(media) ?? "";
        if (key.Length == 0)
            return;
        lock (_writing)
        {
            Transcript before = _transcripts.GetValueOrDefault((project, key)) ?? TranscriptFiles.Read(project, key) ?? Transcript.Empty;
            Transcript after = change(before);
            if (ReferenceEquals(before, after))
                return;
            _transcripts[(project, key)] = after;
            _known[(project, media)] = key;
            TranscriptFiles.Write(project, key, after);
        }

        Changed?.Invoke(media);
    }

    /// <summary>Listens to parts of media files. What is done stays when this is canceled.</summary>
    /// <param name="project">The folder of the project that the transcripts are kept in.</param>
    /// <param name="requests">What to listen to, first things first.</param>
    /// <param name="progress">From 0 to 1.</param>
    /// <param name="cancellationToken">Stops it.</param>
    public async Task TranscribeAsync(
        string project, IReadOnlyList<TranscriptionRequest> requests, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        if (_installation == null)
            throw new InvalidOperationException("The models are not installed.");

        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Task.Run(() => Transcribe(project, requests, _installation, progress, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _turn.Release();
        }
    }

    public void Dispose() => _turn.Dispose();

    private string? GetKey(string media)
    {
        try
        {
            return _keys.Get(media, default);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void Transcribe(
        string project, IReadOnlyList<TranscriptionRequest> requests, ModelInstallation installation,
        IProgress<double>? progress, CancellationToken cancellationToken)
    {
        string models = installation.Load();
        // More than a gigabyte in memory, so it is there only while it listens.
        using var transcriber = new JapaneseTranscriber(
            models, Path.Combine(models, SpeechModelComponent.AlignerFile), Path.Combine(models, SpeechModelComponent.DictionaryFolder));
        double total = Math.Max(0.001, requests.Sum(static request => request.Range.End - request.Range.Start));
        double before = 0;
        foreach (TranscriptionRequest request in requests)
        {
            using MediaReader reader = MediaReader.Open(request.Media, new MediaOptions(MediaMode.Audio), _decoders());
            if (reader.HasAudio && reader.AudioInfo.SampleRate > 0)
            {
                foreach ((SpeechRange range, IReadOnlyList<SpeechWord> words) in Listen(reader, request.Range, transcriber, cancellationToken))
                {
                    Update(project, request.Media, known => known.With(range, words));
                    progress?.Report(Math.Min(1, (before + range.End - request.Range.Start) / total));
                }
            }
            else
            {
                s_logger.LogWarning("A media file has no sound that can be read");
            }

            before += request.Range.End - request.Range.Start;
        }
    }

    private static IEnumerable<(SpeechRange, IReadOnlyList<SpeechWord>)> Listen(
        MediaReader reader, SpeechRange range, JapaneseTranscriber transcriber, CancellationToken cancellationToken)
    {
        var waiting = new List<float>();
        double at = range.Start;
        double read = range.Start;
        bool isOver = false;
        while (true)
        {
            while (!isOver && waiting.Count <= JapaneseTranscriber.MaximumLength)
            {
                cancellationToken.ThrowIfCancellationRequested();
                double length = Math.Min(5, range.End - read);
                float[] samples = length > 0.01 ? Read(reader, read, length) : [];
                waiting.AddRange(samples);
                read += length;
                isOver = samples.Length == 0 || read >= range.End - 0.01;
            }

            if (waiting.Count < SpeechFeatures.SampleRate / 10)
            {
                if (range.End > at)
                    yield return (new SpeechRange(at, range.End), []);
                yield break;
            }

            float[] all = [.. waiting];
            int piece = isOver ? JapaneseTranscriber.FindPieceLength(all) : Math.Min(all.Length, JapaneseTranscriber.FindPieceLength(all));
            IReadOnlyList<SpeechWord> words = transcriber.Transcribe(all.AsSpan(0, piece), cancellationToken);
            waiting.RemoveRange(0, piece);
            double start = at;
            at += piece / (double)SpeechFeatures.SampleRate;
            bool isLast = isOver && waiting.Count == 0;
            yield return (
                new SpeechRange(start, isLast ? Math.Max(at, range.End) : at),
                [.. words.Select(word => word with { Start = Math.Round(word.Start + start, 3), End = Math.Round(word.End + start, 3) })]);
            if (isLast)
                yield break;
        }
    }

    // One channel at the rate of the models, empty at the end of the file. Every piece is resampled on its own, which only its first and last
    // sample can tell.
    private static float[] Read(MediaReader reader, double start, double length)
    {
        int rate = reader.AudioInfo.SampleRate;
        // Not the end of the file, or what could not be read would count as heard, without a word in it.
        if (!reader.ReadAudio((int)Math.Round(start * rate), (int)Math.Round(length * rate), out AudioBuffer? buffer))
            throw new IOException("The sound of a media file could not be read.");
        using (buffer)
        {
            var mono = new float[buffer.SampleCount];
            float scale = 1f / Math.Max(1, buffer.ChannelCount);
            for (int channel = 0; channel < buffer.ChannelCount; channel++)
            {
                ReadOnlySpan<float> samples = buffer.GetChannelData(channel)[..mono.Length];
                for (int i = 0; i < mono.Length; i++)
                    mono[i] += samples[i] * scale;
            }

            return SpeechResampler.Resample(mono, rate);
        }
    }
}
