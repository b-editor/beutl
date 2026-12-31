using System.Collections.Concurrent;
using Beutl.Speech;

namespace Beutl.AgentToolkit.Tools;

// The transcriptions that agents have asked for, one for each scene. They go on between the calls, as an hour of speech takes longer than a
// call may.
public sealed class TranscriptionJobs(TranscriptionService service) : IDisposable
{
    private readonly ConcurrentDictionary<Guid, TranscriptionJob> _jobs = new();

    internal TranscriptionJob? Find(Guid scene) => _jobs.GetValueOrDefault(scene);

    // In place of another one of the same scene, which stops. What it has written down stays.
    internal async Task<TranscriptionJob> StartAsync(
        Guid scene, string request, string project, string language, IReadOnlyList<TranscriptionRequest> parts,
        (string Media, Transcript? Transcript)[] before)
    {
        if (_jobs.TryRemove(scene, out TranscriptionJob? other))
            await other.StopAsync().ConfigureAwait(false);
        var job = new TranscriptionJob(service, request, project, language, parts, before);
        _jobs[scene] = job;
        return job;
    }

    internal void Remove(Guid scene, TranscriptionJob job)
    {
        if (_jobs.TryRemove(KeyValuePair.Create(scene, job)))
            job.Dispose();
    }

    public void Dispose()
    {
        foreach (TranscriptionJob job in _jobs.Values)
            job.Cancel();
        _jobs.Clear();
    }
}

internal sealed class TranscriptionJob : IProgress<double>, IDisposable
{
    private readonly CancellationTokenSource _cancellation = new();
    private readonly TranscriptionService _service;
    private double _progress;
    private int _recorded;

    public TranscriptionJob(
        TranscriptionService service, string request, string project, string language, IReadOnlyList<TranscriptionRequest> parts,
        (string Media, Transcript? Transcript)[] before)
    {
        (_service, Request, Language, Before) = (service, request, language, before);
        Task = System.Threading.Tasks.Task.Run(async () =>
        {
            if (service.GetModelStatus(language).State != SpeechModelState.Ready
                && !await service.InstallModelAsync(language, _cancellation.Token).ConfigureAwait(false))
            {
                throw new IOException(service.GetModelStatus(language).Failure?.Message ?? "The models could not be downloaded.");
            }

            await service.TranscribeAsync(project, parts, language, this, _cancellation.Token).ConfigureAwait(false);
        });
    }

    // What was asked for, by which another call finds it.
    public string Request { get; }

    public string Language { get; }

    // What was known of the media files that are listened to again.
    public (string Media, Transcript? Transcript)[] Before { get; }

    public Task Task { get; }

    // From 0 to 1, of the download or of the sound.
    public (string Phase, double Progress) Status
        => _service.GetModelStatus(Language) is { State: not SpeechModelState.Ready } models
            ? ("downloading_models", models.BytesTotal > 0 ? (double)models.BytesDone / models.BytesTotal : 0)
            : ("transcribing", Volatile.Read(ref _progress));

    // Whether this is the call that puts the end of it into the history.
    public bool TryRecord() => Interlocked.Exchange(ref _recorded, 1) == 0;

    public void Report(double value) => Volatile.Write(ref _progress, value);

    public void Cancel()
    {
        try
        {
            _cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public async Task StopAsync()
    {
        Cancel();
        await Task.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        Dispose();
    }

    public void Dispose() => _cancellation.Dispose();
}
