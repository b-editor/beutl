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
    private readonly RuntimeComponentInstaller? _runtimeInstaller;
    private readonly RuntimeComponentInstaller? _japaneseInstaller;
    private readonly RuntimeComponentInstaller? _multilingualInstaller;

    private TranscriptionService(RuntimeComponentManager components, Func<DecoderRegistry> decoders, string homeDirectory)
    {
        _decoders = decoders;
        _runtimeInstaller = components.Find("onnxruntime");
        if (_runtimeInstaller?.Component is not OnnxRuntimeComponent)
            return;
        _japaneseInstaller = components.Register(new JapaneseModelComponent(homeDirectory));
        _multilingualInstaller = components.Register(new MultilingualModelComponent(homeDirectory));
        foreach (RuntimeComponentInstaller installer in new[] { _runtimeInstaller, _japaneseInstaller, _multilingualInstaller })
            installer.StatusChanged += _ => ModelStatusChanged?.Invoke();
    }

    /// <summary>Raised on any thread when <see cref="GetModelStatus"/> says something else of a language.</summary>
    public event Action? ModelStatusChanged;

    /// <summary>Raised on any thread when more of a media file is written down, or a word was corrected.</summary>
    public event Action<string>? Changed;

    /// <summary>Whether this computer can listen at all. There is no ONNX Runtime for Macs with an Intel processor.</summary>
    public bool IsAvailable => _japaneseInstaller != null;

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

    // Japanese has a model of its own, which writes down more filler words and is more exact there.
    private RuntimeComponentInstaller? FindInstaller(string language)
        => language == SpeechLanguages.Japanese ? _japaneseInstaller : _multilingualInstaller;

    /// <summary>Whether the models for a language are there, or how far their download is.</summary>
    /// <param name="language">One of <see cref="SpeechLanguages.All"/>.</param>
    public SpeechModelStatus GetModelStatus(string language)
    {
        if (FindInstaller(language) is not { } modelInstaller)
            return new SpeechModelStatus(SpeechModelState.Missing, 0, 0);
        var model = (SpeechModelComponent)modelInstaller.Component;
        var runtime = (OnnxRuntimeComponent)_runtimeInstaller!.Component;
        bool hasRuntime = runtime.InstalledDirectory != null;
        bool hasModel = model.InstalledDirectory != null;
        long total = (hasRuntime ? 0 : runtime.DownloadSize) + (hasModel ? 0 : model.DownloadSize);
        if (hasRuntime && hasModel)
            return new SpeechModelStatus(SpeechModelState.Ready, total, total);

        long done = 0;
        bool isBusy = false;
        RuntimeComponentFailure? failure = null;
        foreach ((RuntimeComponentInstaller installer, bool isThere) in new[] { (_runtimeInstaller, hasRuntime), (modelInstaller, hasModel) })
        {
            if (isThere)
                continue;
            RuntimeComponentStatus status = installer.Status;
            isBusy |= status.IsBusy || installer.IsRunning;
            failure ??= status.Failure;
            if (status.Progress is { Stage: RuntimeComponentInstallStage.Downloading } progress)
                done += progress.BytesDone;
        }

        return new SpeechModelStatus(
            isBusy ? SpeechModelState.Downloading
                : failure is { Kind: not RuntimeComponentFailureKind.Declined } ? SpeechModelState.Failed : SpeechModelState.Missing,
            done, total, failure);
    }

    /// <summary>
    /// Downloads the models for a language when they are not there. Returns whether they are. Canceling it stops the downloads that it started.
    /// </summary>
    public async Task<bool> InstallModelAsync(string language, CancellationToken cancellationToken)
    {
        if (FindInstaller(language) is not { } modelInstaller)
            return false;
        // Either may be on its way already for something that goes on needing it, such as another scene or the removal of a background.
        bool isModelShared = modelInstaller.IsRunning;
        bool isRuntimeShared = _runtimeInstaller!.IsRunning;
        try
        {
            // Both at once, so that the size of the download is known from the start.
            await Task.WhenAll(
                _runtimeInstaller.InstallAsync(reinstall: false, cancellationToken),
                modelInstaller.InstallAsync(reinstall: false, cancellationToken)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Only the waiting has ended. This is not registered with the token: the waits are registered later and so end first, which could
            // take the registration back before its turn.
            if (!isModelShared)
                modelInstaller.Cancel();
            if (!isRuntimeShared)
                _runtimeInstaller.Cancel();
            // Until then, who starts anew would join what is about to end, and be told that it failed. After Cancel, this starts nothing.
            await Task.WhenAll(
                isModelShared ? Task.CompletedTask : modelInstaller.EnsureInstalledAsync(CancellationToken.None),
                isRuntimeShared ? Task.CompletedTask : _runtimeInstaller.EnsureInstalledAsync(CancellationToken.None)).ConfigureAwait(false);
            throw;
        }

        cancellationToken.ThrowIfCancellationRequested();
        return GetModelStatus(language).State == SpeechModelState.Ready;
    }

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
    /// <param name="language">The language that is spoken there.</param>
    /// <param name="progress">From 0 to 1.</param>
    /// <param name="cancellationToken">Stops it.</param>
    public async Task TranscribeAsync(
        string project, IReadOnlyList<TranscriptionRequest> requests, string language, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        if (FindInstaller(language)?.Component is not SpeechModelComponent { InstalledDirectory: { } directory } model
            || (_runtimeInstaller?.Component as OnnxRuntimeComponent)?.InstalledDirectory is not { } runtime)
        {
            throw new InvalidOperationException("The models are not installed.");
        }

        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Task.Run(() =>
            {
                OnnxRuntimeLibrary.Load(runtime);
                ((OnnxRuntimeComponent)_runtimeInstaller.Component).MarkUsed();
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
