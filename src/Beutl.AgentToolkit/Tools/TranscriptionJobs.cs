using System.Collections.Concurrent;
using Beutl.Speech;

namespace Beutl.AgentToolkit.Tools;

// The transcriptions that agents have asked for, one for each scene of a project. They go on between the calls, as an hour of speech takes
// longer than a call may.
public sealed class TranscriptionJobs(TranscriptionService service) : IDisposable
{
    private readonly ConcurrentDictionary<(string Project, Guid Scene), TranscriptionJob> _jobs = new();

    internal TranscriptionJob? Find((string, Guid) place) => _jobs.GetValueOrDefault(place);

    // finish runs at the end of it, also when it is stopped or fails.
    internal TranscriptionJob Start(
        (string, Guid) place, string request, string project, string language, IReadOnlyList<TranscriptionRequest> parts, Func<Task> finish)
    {
        var job = new TranscriptionJob(service, request, project, language, parts, finish);
        TranscriptionJob? other = null;
        _jobs.AddOrUpdate(place, job, (_, there) =>
        {
            other = there;
            return job;
        });
        // Of a call that came at the same time.
        other?.Cancel();
        return job;
    }

    // Waits for its end. What it has written down stays.
    internal async Task StopAsync((string, Guid) place, TranscriptionJob job)
    {
        job.Cancel();
        await job.Task.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        Remove(place, job);
    }

    internal void Remove((string, Guid) place, TranscriptionJob job) => _jobs.TryRemove(KeyValuePair.Create(place, job));

    public void Dispose()
    {
        foreach (TranscriptionJob job in _jobs.Values)
            job.Cancel();
        _jobs.Clear();
    }
}

internal sealed class TranscriptionJob : IProgress<double>
{
    // It has no timer and no handle, so nothing has to dispose it.
    private readonly CancellationTokenSource _cancellation = new();
    private readonly TranscriptionService _service;
    private double _progress;

    public TranscriptionJob(
        TranscriptionService service, string request, string project, string language, IReadOnlyList<TranscriptionRequest> parts, Func<Task> finish)
    {
        (_service, Request, Language) = (service, request, language);
        Task = System.Threading.Tasks.Task.Run(async () =>
        {
            try
            {
                if (service.GetModelStatus(language).State != SpeechModelState.Ready
                    && !await service.InstallModelAsync(language, _cancellation.Token).ConfigureAwait(false))
                {
                    throw new IOException(service.GetModelStatus(language).Failure?.Message ?? "The models could not be downloaded.");
                }

                await service.TranscribeAsync(project, parts, language, this, _cancellation.Token).ConfigureAwait(false);
            }
            finally
            {
                await finish().ConfigureAwait(false);
            }
        });
        // It can fail while no call waits for it. The next one reports that.
        Task.ContinueWith(static task => task.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    // What was asked for, by which another call finds it.
    public string Request { get; }

    public string Language { get; }

    public Task Task { get; }

    public bool IsStopping => _cancellation.IsCancellationRequested;

    // From 0 to 1, of the download or of the sound.
    public (string Phase, double Progress) Status
        => _service.GetModelStatus(Language) is { State: not SpeechModelState.Ready } models
            ? ("downloading_models", models.BytesTotal > 0 ? (double)models.BytesDone / models.BytesTotal : 0)
            : ("transcribing", Volatile.Read(ref _progress));

    public void Report(double value) => Volatile.Write(ref _progress, value);

    public void Cancel() => _cancellation.Cancel();
}
