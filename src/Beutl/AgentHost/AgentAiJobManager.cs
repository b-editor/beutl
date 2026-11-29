using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Serialization;
using Avalonia.Threading;
using Beutl.Logging;
using Beutl.Services;
using Microsoft.Extensions.Logging;

namespace Beutl.AgentHost;

// Written by name, as the contract documents it; the Web serializer defaults would emit an ordinal.
[JsonConverter(typeof(JsonStringEnumConverter<AgentAiJobStatus>))]
public enum AgentAiJobStatus
{
    Running,
    Succeeded,
    Failed,
    Cancelled,
}

/// <summary>What an AI job produced: a file, or for a transcription, the transcript.</summary>
public sealed record AgentAiJobOutput(
    string? OutputPath,
    string? MediaKind,
    string? ModelId,
    int? Seed,
    AgentTranscript? Transcript = null);

// SceneId is the scene a generation saves its result for, in that scene's resources/ai folder; a
// transcription has none.
public sealed record AgentAiJobSnapshot(
    string JobId,
    string Operation,
    AgentAiJobStatus Status,
    string? StatusText,
    double ElapsedSeconds,
    AgentAiJobOutput? Output,
    string? ErrorCode,
    string? ErrorMessage,
    string? SceneId = null)
{
    public string? NextStep => Status switch
    {
        AgentAiJobStatus.Running => "Call read_ai_job(jobId, waitSeconds) to wait for the result; generation can take minutes.",
        AgentAiJobStatus.Succeeded when Output?.OutputPath is not null =>
            "The file is saved next to the scene sceneId names. Place it with apply_edit on that scene (SourceImage.Source or SourceVideo.Source set to the file), or use it as an input to another AI tool.",
        _ => null,
    };
}

internal readonly record struct AgentAiRequestKey(string? AccountId, string Operation, string Value);

/// <summary>
/// AI generations started by agents. They run for minutes, longer than an MCP request should
/// wait, so a tool starts a job, waits a while for it, and the agent reads it back by id.
/// </summary>
internal sealed class AgentAiJobManager : IDisposable
{
    // As many finished jobs as the render job manager keeps; running ones are never dropped.
    internal const int RetainedFinishedJobs = 128;
    private static readonly ILogger s_logger = Log.CreateLogger<AgentAiJobManager>();
    private readonly ConcurrentDictionary<string, Job> _jobs = new(StringComparer.Ordinal);
    private readonly Dictionary<AgentAiRequestKey, Job> _jobsByRequest = [];
    // Admission and disposal share it, so no job is added after Dispose has cancelled the others.
    private readonly object _lifetimeSync = new();
    private readonly Func<string?, IDisposable?>? _beginActivity;
    private bool _disposed;

    // beginActivity keeps a project busy for as long as a job it returns a lease for runs. It is given the file of the
    // project the job saves its result for, or null for a job that saves into no project, such as a transcription.
    internal AgentAiJobManager(Func<string?, IDisposable?>? beginActivity = null)
    {
        _beginActivity = beginActivity;
    }

    // The leases of the editor's projects: a job keeps the project of its scene busy, by its file, whichever project
    // is active by then; one without a project keeps the project that was active when it started. The workspace is
    // looked up on the UI thread, where the loaded projects are.
    internal static Func<string?, IDisposable?> ActivityOf(EditorService editorService)
    {
        ArgumentNullException.ThrowIfNull(editorService);
        return projectFile =>
        {
            SessionActivityTracker Resolve() => projectFile is not null
                ? editorService.ActivityOfFile(projectFile)
                : editorService.ActiveWorkspace.Value.Activity;

            SessionActivityTracker activity = Dispatcher.UIThread.CheckAccess() ? Resolve() : Dispatcher.UIThread.Invoke(Resolve);
            return activity.Begin(SessionActivityKind.AgentAiJob);
        };
    }

    public string Start(
        string operation,
        Func<IProgress<string>, CancellationToken, Task<AgentAiJobOutput>> run,
        Guid? sceneId = null)
        => GetOrStart(operation, run, sceneId, requestKey: null).Job.Id;

    public Job? FindReplay(AgentAiRequestKey requestKey)
    {
        lock (_lifetimeSync)
            return FindReplayCore(requestKey);
    }

    public (Job Job, bool Started) GetOrStart(
        string operation,
        Func<IProgress<string>, CancellationToken, Task<AgentAiJobOutput>> run,
        Guid? sceneId,
        AgentAiRequestKey? requestKey,
        string? projectFile = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(operation);
        ArgumentNullException.ThrowIfNull(run);
        // Taken outside the lock, and ended unless the job starts.
        IDisposable? activity = _beginActivity?.Invoke(projectFile);
        bool started = false;
        try
        {
            lock (_lifetimeSync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (requestKey is { } key && FindReplayCore(key) is { } existing)
                    return (existing, false);

                var job = new Job(Guid.NewGuid().ToString("N"), operation, sceneId?.ToString(), requestKey);
                _jobs[job.Id] = job;
                if (requestKey is { } newKey)
                    _jobsByRequest[newKey] = job;
                job.Task = Task.Run(() => RunAsync(job, run, activity));
                started = true;
                return (job, true);
            }
        }
        finally
        {
            if (!started)
                activity?.Dispose();
        }
    }

    private Job? FindReplayCore(AgentAiRequestKey key)
        => _jobsByRequest.TryGetValue(key, out Job? job) && job.CanReplay ? job : null;

    /// <summary>The jobs this app session still holds, newest first.</summary>
    public IReadOnlyList<AgentAiJobSnapshot> List()
        => _jobs.Values.OrderByDescending(job => job.StartOrder).Select(job => job.Snapshot()).ToArray();

    public AgentAiJobSnapshot? Get(string jobId)
        => _jobs.TryGetValue(jobId, out Job? job) ? job.Snapshot() : null;

    /// <summary>The job once it has finished or <paramref name="wait"/> has passed, whichever is first.</summary>
    public async Task<AgentAiJobSnapshot?> WaitAsync(string jobId, TimeSpan wait, CancellationToken cancellationToken)
    {
        return _jobs.TryGetValue(jobId, out Job? job)
            ? await job.WaitAsync(wait, cancellationToken).ConfigureAwait(false)
            : null;
    }

    public bool Cancel(string jobId)
    {
        if (!_jobs.TryGetValue(jobId, out Job? job))
            return false;
        job.Cancellation.Cancel();
        return true;
    }

    public void Dispose()
    {
        lock (_lifetimeSync)
        {
            _disposed = true;
            foreach (Job job in _jobs.Values)
                job.Cancellation.Cancel();
        }
    }

    private void Prune()
    {
        // By when they finished, not when they started: a long job that finishes last is the
        // newest result, and dropping it would lose a request the agent just paid for.
        lock (_lifetimeSync)
        {
            Job[] finished = _jobs.Values.Where(job => job.IsFinished).OrderBy(job => job.FinishOrder).ToArray();
            for (int index = 0; index < finished.Length - RetainedFinishedJobs; index++)
            {
                Job job = finished[index];
                _jobs.TryRemove(job.Id, out _);
                if (job.RequestKey is { } key && _jobsByRequest.GetValueOrDefault(key) == job)
                    _jobsByRequest.Remove(key);
            }
        }
    }

    private async Task RunAsync(
        Job job, Func<IProgress<string>, CancellationToken, Task<AgentAiJobOutput>> run, IDisposable? activity)
    {
        try
        {
            await RunCoreAsync(job, run).ConfigureAwait(false);
            // Pruned as each job finishes, so the bound holds even when no later job starts.
            Prune();
        }
        finally
        {
            activity?.Dispose();
        }
    }

    private static async Task RunCoreAsync(Job job, Func<IProgress<string>, CancellationToken, Task<AgentAiJobOutput>> run)
    {
        try
        {
            AgentAiJobOutput output = await run(new Progress(job), job.Cancellation.Token).ConfigureAwait(false);
            job.Finish(AgentAiJobStatus.Succeeded, output, null, null);
        }
        catch (OperationCanceledException) when (job.Cancellation.IsCancellationRequested)
        {
            job.Finish(AgentAiJobStatus.Cancelled, null, null, "The job was cancelled. A request the service had already accepted is still charged; its result can be collected from the AI tab's job history.");
        }
        catch (AgentAiException ex)
        {
            job.Finish(AgentAiJobStatus.Failed, null, ex.Code, ex.Message);
        }
        catch (Exception ex)
        {
            // An unexpected message can carry local paths or service details; it stays in the log.
            s_logger.LogError(ex, "AI job {Operation} failed unexpectedly.", job.Operation);
            job.Finish(
                AgentAiJobStatus.Failed,
                null,
                Beutl.AgentToolkit.Common.ErrorCode.AiGenerationFailed,
                $"The AI job failed unexpectedly ({ex.GetType().Name}). The details are in the Beutl app's log.");
        }
    }

    private sealed class Progress(Job job) : IProgress<string>
    {
        public void Report(string value) => job.SetStatus(value);
    }

    internal sealed class Job(string id, string operation, string? sceneId, AgentAiRequestKey? requestKey)
    {
        public string Operation { get; } = operation;

        public AgentAiRequestKey? RequestKey { get; } = requestKey;

        private readonly object _gate = new();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private AgentAiJobStatus _status = AgentAiJobStatus.Running;
        private string? _statusText;
        private AgentAiJobOutput? _output;
        private string? _errorCode;
        private string? _errorMessage;
        private TimeSpan? _elapsed;
        private static long s_startOrder;
        private static long s_finishOrder;
        private long _finishOrder;

        public string Id { get; } = id;

        public long StartOrder { get; } = Interlocked.Increment(ref s_startOrder);

        public long FinishOrder
        {
            get
            {
                lock (_gate)
                    return _finishOrder;
            }
        }

        public bool IsFinished
        {
            get
            {
                lock (_gate)
                    return _status != AgentAiJobStatus.Running;
            }
        }

        public bool CanReplay
        {
            get
            {
                lock (_gate)
                    return _status is AgentAiJobStatus.Running or AgentAiJobStatus.Succeeded;
            }
        }

        public CancellationTokenSource Cancellation { get; } = new();

        public Task? Task { get; set; }

        public async Task<AgentAiJobSnapshot> WaitAsync(TimeSpan wait, CancellationToken cancellationToken)
        {
            if (wait > TimeSpan.Zero && Task is { IsCompleted: false } task)
            {
                try
                {
                    await task.WaitAsync(wait, cancellationToken).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                }
            }

            return Snapshot();
        }

        public void SetStatus(string text)
        {
            lock (_gate)
            {
                if (_status == AgentAiJobStatus.Running)
                    _statusText = text;
            }
        }

        public void Finish(AgentAiJobStatus status, AgentAiJobOutput? output, string? errorCode, string? errorMessage)
        {
            lock (_gate)
            {
                _status = status;
                _statusText = null;
                _output = output;
                _errorCode = errorCode;
                _errorMessage = errorMessage;
                _elapsed = _clock.Elapsed;
                _finishOrder = Interlocked.Increment(ref s_finishOrder);
            }
        }

        public AgentAiJobSnapshot Snapshot()
        {
            lock (_gate)
            {
                return new AgentAiJobSnapshot(
                    Id,
                    Operation,
                    _status,
                    _statusText,
                    Math.Round((_elapsed ?? _clock.Elapsed).TotalSeconds, 1),
                    _output,
                    _errorCode,
                    _errorMessage,
                    sceneId);
            }
        }
    }
}

/// <summary>A failure an AI tool reports with its own error code and a message for the agent.</summary>
internal sealed class AgentAiException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;

    /// <summary>
    /// ai_unavailable when the account cannot pay for the request (signed out, no plan, out of
    /// credits), which retrying will not fix; otherwise ai_generation_failed.
    /// </summary>
    public static string CodeFor(Exception? cause)
        => cause is Beutl.Api.Services.AiUsageLimitExceededException
            or Beutl.Api.Services.AiPlanRequiredException
            or Beutl.Api.Services.AuthenticationRequiredException
            ? Beutl.AgentToolkit.Common.ErrorCode.AiUnavailable
            : Beutl.AgentToolkit.Common.ErrorCode.AiGenerationFailed;

    // The account a request runs on is signed out or was switched.
    public static AgentAiException AuthenticationRequired()
        => new(Beutl.AgentToolkit.Common.ErrorCode.AiUnavailable, Beutl.Language.Strings.AiAuthenticationRequired);
}
