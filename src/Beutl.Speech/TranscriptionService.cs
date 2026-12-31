using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Beutl.Audio;
using Beutl.Audio.Graph;
using Beutl.Logging;
using Beutl.Matting;
using Beutl.Media.Decoding;
using Beutl.RuntimeComponents;
using Beutl.Serialization;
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
    private readonly ConcurrentDictionary<(string Project, string Key), KnownTranscript> _transcripts = new();
    // The key of each media file when it was last looked at, empty for one that cannot be read.
    private readonly ConcurrentDictionary<(string Project, string Media), string> _known = new();
    private readonly ConcurrentDictionary<(string Project, string Media), byte> _looking = new();
    private readonly Lock _writing = new();
    private readonly Func<DecoderRegistry> _decoders;
    // Japanese has a model of its own, which writes down more filler words and is more exact there.
    private readonly (TranscriptionModelComponent Model, ModelInstallation Installation)? _japanese;
    private readonly (TranscriptionModelComponent Model, ModelInstallation Installation)? _multilingual;

    // With how its file was when it was read or written last.
    private sealed record KnownTranscript(TranscriptFile File, FileStamp Stamp);

    // No file has it, so one that could not be read is read the next time.
    private static readonly FileStamp s_unread = new(-1, default);

    private TranscriptionService(RuntimeComponentManager components, Func<DecoderRegistry> decoders, string homeDirectory)
    {
        _decoders = decoders;
        _japanese = Register(new JapaneseModelComponent(homeDirectory));
        _multilingual = Register(new MultilingualModelComponent(homeDirectory));

        (TranscriptionModelComponent, ModelInstallation)? Register(TranscriptionModelComponent model)
        {
            if (ModelInstallation.Create(components, model, model.DownloadSize, () => model.InstalledDirectory) is not { } installation)
                return null;
            installation.StatusChanged += () => ModelStatusChanged?.Invoke();
            return (model, installation);
        }
    }

    /// <summary>Raised on any thread when <see cref="GetModelStatus"/> says something else of a language.</summary>
    public event Action? ModelStatusChanged;

    /// <summary>
    /// Raised on any thread when more of a media file is written down, when a word was corrected, or when another version of the project has
    /// taken the place of the one that was there.
    /// </summary>
    public event Action<string>? Changed;

    /// <summary>Whether this computer can listen at all. There is no ONNX Runtime for Macs with an Intel processor.</summary>
    public bool IsAvailable => _japanese != null;

    /// <summary>Creates the service. The models are listed among the components from the start.</summary>
    /// <param name="components">Has ONNX Runtime already, which the removal of backgrounds registers.</param>
    /// <param name="decoders">Reads the sound.</param>
    public static TranscriptionService Create(RuntimeComponentManager components, Func<DecoderRegistry> decoders)
    {
        ArgumentNullException.ThrowIfNull(components);
        ArgumentNullException.ThrowIfNull(decoders);
        return Create(components, decoders, BeutlEnvironment.GetHomeDirectoryPath());
    }

    internal static TranscriptionService Create(RuntimeComponentManager components, Func<DecoderRegistry> decoders, string homeDirectory)
        => new(components, decoders, homeDirectory);

    private (TranscriptionModelComponent Model, ModelInstallation Installation)? FindModel(string language)
        => language == SpeechLanguages.Japanese ? _japanese : _multilingual;

    /// <summary>Whether the models for a language are there, or how far their download is.</summary>
    /// <param name="language">One of <see cref="SpeechLanguages.All"/>.</param>
    public SpeechModelStatus GetModelStatus(string language)
    {
        if (FindModel(language) is not (_, { } installation))
            return new SpeechModelStatus(SpeechModelState.Missing, 0, 0);

        ModelStatus status = installation.GetStatus();
        SpeechModelState state = status.State switch
        {
            ModelState.Downloading => SpeechModelState.Downloading,
            ModelState.Failed => SpeechModelState.Failed,
            ModelState.Ready => SpeechModelState.Ready,
            _ => SpeechModelState.Missing,
        };
        return new SpeechModelStatus(state, status.BytesDone, status.BytesTotal, status.Failure);
    }

    /// <summary>Downloads the models for a language when they are not there. Returns whether they are.</summary>
    /// <remarks>When the last that waits for them is canceled, the downloads that were started for them stop.</remarks>
    public Task<bool> InstallModelAsync(string language, CancellationToken cancellationToken)
        => FindModel(language)?.Installation.InstallAsync(cancellationToken) ?? Task.FromResult(false);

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
        transcript = isKnown ? _transcripts.GetValueOrDefault((project, key!))?.File.Transcript : null;
        if (_looking.TryAdd((project, media), 0))
            _ = Task.Run(() => Look(project, media));
        return isKnown;
    }

    private void Look(string project, string media)
    {
        bool isOther;
        try
        {
            bool isKnown = _known.TryGetValue((project, media), out string? key);
            Transcript? before = isKnown ? _transcripts.GetValueOrDefault((project, key!))?.File.Transcript : null;
            isOther = !ReferenceEquals(Find(project, media), before) || !isKnown || _known.GetValueOrDefault((project, media)) != key;
        }
        finally
        {
            _looking.TryRemove((project, media), out _);
        }

        if (isOther)
            Changed?.Invoke(media);
    }

    // Reads the media file and the transcript where they are not known, or not as they are now.
    internal Transcript? Find(string project, string media)
    {
        string key = GetKey(media) ?? "";
        Transcript? transcript = key.Length > 0 ? Read(project, key).File.Transcript : null;
        _known[(project, media)] = key;
        return transcript;
    }

    // The file can be another one than it was: from an earlier version of the project, or from another computer.
    private KnownTranscript Read(string project, string key)
    {
        if (IsCurrent(out KnownTranscript? known))
            return known;
        lock (_writing)
        {
            if (IsCurrent(out known))
                return known;
            FileStamp stamp = TranscriptFiles.GetStamp(project, key);
            return TranscriptFiles.Read(project, key) is { } file ? _transcripts[(project, key)] = new KnownTranscript(file, stamp)
                : new KnownTranscript(new TranscriptFile(known?.File.Transcript, IsKept: true), s_unread);
        }

        bool IsCurrent([NotNullWhen(true)] out KnownTranscript? there)
            => _transcripts.TryGetValue((project, key), out there) && there.Stamp == TranscriptFiles.GetStamp(project, key);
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
            (TranscriptFile file, FileStamp stamp) = Read(project, key);
            Transcript before = file.Transcript ?? Transcript.Empty;
            Transcript after = change(before);
            if (ReferenceEquals(before, after))
                return;
            if (!file.IsKept)
            {
                TranscriptFiles.Write(project, key, after);
                stamp = TranscriptFiles.GetStamp(project, key);
            }

            _transcripts[(project, key)] = new KnownTranscript(file with { Transcript = after }, stamp);
            _known[(project, media)] = key;
        }

        Changed?.Invoke(media);
    }

    /// <summary>Listens to parts of media files. What is done stays when this is canceled.</summary>
    /// <param name="project">The folder of the project that the transcripts are kept in.</param>
    /// <param name="requests">What to listen to, first things first.</param>
    /// <param name="language">The language that is spoken there.</param>
    /// <param name="progress">From 0 to 1.</param>
    /// <param name="cancellationToken">Stops it.</param>
    public async Task TranscribeAsync(
        string project, IReadOnlyList<TranscriptionRequest> requests, string language, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        if (FindModel(language) is not (var model, { } installation))
            throw new InvalidOperationException("The models are not installed.");

        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Task.Run(() =>
            {
                string directory = installation.Load();
                // More than a gigabyte in memory, so it is there only while it listens.
                using SpeechTranscriber transcriber = model.CreateTranscriber(directory, language);
                Transcribe(project, requests, language, transcriber, progress, cancellationToken);
            }, cancellationToken).ConfigureAwait(false);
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
        string project, IReadOnlyList<TranscriptionRequest> requests, string language, SpeechTranscriber transcriber,
        IProgress<double>? progress, CancellationToken cancellationToken)
    {
        double total = Math.Max(0.001, requests.Sum(static request => request.Range.End - request.Range.Start));
        double before = 0;
        foreach (TranscriptionRequest request in requests)
        {
            using MediaReader reader = MediaReader.Open(request.Media, new MediaOptions(MediaMode.Audio), _decoders());
            if (reader.HasAudio && reader.AudioInfo.SampleRate > 0)
            {
                foreach ((SpeechRange range, IReadOnlyList<SpeechWord> words) in Listen(reader, request.Range, transcriber, cancellationToken))
                {
                    Update(project, request.Media, known => known.With(range, words) with { Language = language });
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
        MediaReader reader, SpeechRange range, SpeechTranscriber transcriber, CancellationToken cancellationToken)
    {
        var waiting = new List<float>();
        double at = range.Start;
        double read = range.Start;
        bool isOver = false;
        while (true)
        {
            while (!isOver && waiting.Count <= transcriber.MaximumLength)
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
            int rest = isOver ? all.Length : (int)Math.Min(int.MaxValue, all.Length + (range.End - read) * SpeechFeatures.SampleRate);
            int piece = SpeechTranscriber.FindPieceLength(all, transcriber.MaximumLength, rest);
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
