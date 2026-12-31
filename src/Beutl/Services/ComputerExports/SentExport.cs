using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Beutl.Editor;
using Beutl.Editor.Components.OutputTab;
using Beutl.IO;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Models;
using Beutl.RemoteControl;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.Services.ComputerExports;

// Another computer of the account that an export can go to.
internal sealed record ExportComputer(RemotePublicKey Key, string Name);

// What another computer is to export. Output is the entry of the queue that it is for, and SceneId the scene that has the queue.
internal sealed record SentExportRequest(
    Guid Output, ExportComputer Computer, string Destination, Guid SceneId, SentExportSource Source, ComputerExportSettings Settings,
    SentExportChapters? Chapters = null)
{
    // An agent asked for it, in this thread of the Agent tab if any. No queue has its output then.
    public bool IsByAgent { get; init; }

    public Guid? AgentThreadId { get; init; }

    // Nobody allowed to replace a file, so the export fails where one is when it comes back.
    public bool KeepsExistingFiles { get; init; }
}

// They are put into the file here, once it is back. Opening names what comes before the first one.
internal sealed record SentExportChapters(IReadOnlyList<ExportChapter> Items, string Opening);

internal abstract record SentExportSource;

// A scene of this computer, which is sent. Scene is a copy, and Fonts are those of its project.
internal sealed record SceneToSend(SceneSnapshot.SceneCapture Scene, TimeRange? Range, FontManager Fonts, string MinAppVersion) : SentExportSource;

// One that the other computer has itself.
internal sealed record SceneThere(RemoteComputerExportScene Scene) : SentExportSource;

// Why another computer has not made an export, in the words of the user. Detail is what that computer says itself.
internal sealed class SentExportException(string message, string? detail = null, Exception? innerException = null) : Exception(message, innerException)
{
    public string? Detail => detail;
}

// An export that another computer makes for this one: it is sent there, made there, and its files come back. It does not need the
// editor that asked for it, waits for a computer that is away, and once it is there, the next start of Beutl goes on with it.
internal sealed class SentExport : IRunningOutput
{
    // How much of the whole is done once it has been made.
    private const double MadeRatio = 0.9;
    // How often a file may change while it is sent.
    private const int MaxChanges = 3;
    // The list of what an export wrote. A picture takes less than 200 bytes in it.
    private const long LongestList = 100_000_000;
    private static readonly TimeSpan s_interval = TimeSpan.FromSeconds(1);
    // A connection that is gone for a moment needs no word.
    private static readonly TimeSpan s_quiet = TimeSpan.FromSeconds(3);
    // Nor does a transfer that stands still for a moment.
    private static readonly TimeSpan s_standstill = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan s_longestPause = TimeSpan.FromMinutes(1);

    private readonly ILogger _logger = Log.CreateLogger<SentExport>();
    private readonly SentExports _owner;
    private readonly SentExportRequest? _request;
    private readonly string _folder;
    // The same however often the connection asks for it.
    private readonly Guid _requestId = Guid.NewGuid();
    private readonly ReactivePropertySlim<OutputProgress> _progress = new(new OutputProgress(OutputStage.Running));
    private readonly TaskCompletionSource _sent = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<(string File, long Bytes)> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _stop = new();
    // What the other computer tells. Null stands for what it may have told unheard, so that it is asked.
    private readonly Channel<RemoteComputerExport?> _news = Channel.CreateUnbounded<RemoteComputerExport?>();
    // Of _stop, and of Beutl when it closes.
    private CancellationToken _token;
    private bool _wasTakenUp;
    // The other computer may have been asked for it, so it has to be told when nobody wants it any more.
    private bool _isThere;
    // Files have been on their way directly, so the two computers can reach each other.
    private bool _hasHadRoute;

    // request is null for one that an earlier run of Beutl had sent.
    public SentExport(SentExports owner, string folder, Record record, RemotePublicKey computer, SentExportRequest? request)
    {
        _owner = owner;
        _folder = folder;
        _request = request;
        Info = record;
        Key = computer;
        // Whoever does not wait for it does without.
        _ = _completion.Task.ContinueWith(
            static task => task.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        if (request is null)
        {
            _wasTakenUp = _isThere = true;
            _sent.SetResult();
            if (OutputResult.FromJson(record.Result) is { } result) Complete(result);
        }

        Show(request is null ? OutputStep.Waiting : OutputStep.Preparing, null);
    }

    private void Complete(OutputResult result)
    {
        Loudness = result.Loudness;
        Chapters = result.Chapters;
        if (result.File is { } file) _completion.TrySetResult((file, result.Bytes));
        else _completion.TrySetException(new SentExportException(result.Error ?? ExportStrings.Failed, result.Detail));
    }

    // What the next start of Beutl has to know of it. Media has the names of the media files by their places in the export, Result is
    // there once it has ended, IsSceneThere is set when nothing had to be sent, and IsByAgent when no queue waits for the result.
    internal sealed record Record(
        Guid Id, Guid Output, Guid Scene, string Computer, string ComputerName, string Destination, DateTimeOffset StartedAt,
        IReadOnlyDictionary<string, string>? Media = null, bool IsStopped = false, JsonObject? Result = null, bool IsSceneThere = false,
        bool IsByAgent = false, bool KeepsExistingFiles = false, SentExportChapters? Chapters = null);

    public Record Info { get; private set; }

    // Of the other computer.
    public RemotePublicKey Key { get; }

    // Completes when the other computer has everything. Beutl can be closed from then on.
    public Task Sent => _sent.Task;

    // The first file, and the size of all of them. Canceled when it is stopped, and when Beutl closes.
    public Task<(string File, long Bytes)> Completion => _completion.Task;

    // How loud the sound came out, once it is completed, when a loudness was asked for.
    public double? Loudness { get; private set; }

    // The list of the chapters that the file got, once it is completed, when it was to have any.
    public string? Chapters { get; private set; }

    // It has just been completed, and its file could not take the chapters.
    public bool LacksChapters { get; private set; }

    // How many files came back, once it is completed.
    public int FileCount { get; private set; } = 1;

    // Nobody wants it any more.
    public bool WasStopped => _stop.IsCancellationRequested || Info.IsStopped;

    // It was stopped with those that wait behind it.
    public bool StopsQueue { get; private set; }

    // Its queue knows what came of it. Kept by SentExports, under its lock.
    public bool IsTold { get; set; }

    // Its queue follows it, and tells of its end. Set on the UI thread.
    public bool HasQueue { get; set => Volatile.Write(ref field, value); }

    public string Name => Path.GetFileName(Info.Destination);

    public string Title => Name;

    public string? DestinationFile => Info.Destination;

    public bool IsByAgent => Info.IsByAgent;

    public Guid? AgentThreadId => _request?.AgentThreadId;

    public string Computer => Info.ComputerName;

    public bool IsOfApp => true;

    public bool GoesOnElsewhere => _sent.Task.IsCompletedSuccessfully;

    public Guid? OutputId => IsByAgent ? null : Info.Output;

    public IReadOnlyReactiveProperty<OutputProgress> Progress => _progress;

    // From any thread.
    public void Hear(RemoteComputerExport news) => _news.Writer.TryWrite(news);

    public void Stop() => _stop.Cancel();

    public void StopWithItsQueue()
    {
        StopsQueue = true;
        Stop();
    }

    // Ends in any case, and does not fail.
    public async Task RunAsync()
    {
        long started = Stopwatch.GetTimestamp();
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, _owner.Closing);
        _token = ending.Token;
        try
        {
            if (_request is not null) await SendAsync(_request).ConfigureAwait(false);
            (string file, long bytes) = await ReceiveAsync(await FollowAsync().ConfigureAwait(false)).ConfigureAwait(false);
            End(new OutputResult(OutputEnd.Finished, DateTimeOffset.Now, GetTime(), file, bytes) { Loudness = Loudness, Chapters = Chapters });
            _completion.TrySetResult((file, bytes));
        }
        // The next start goes on with it.
        catch (OperationCanceledException) when (_owner.Closing.IsCancellationRequested && _sent.Task.IsCompleted)
        {
            _completion.TrySetCanceled();
        }
        catch (OperationCanceledException) when (_token.IsCancellationRequested)
        {
            // The other computer may have been about to begin, and hears of it as soon as it is there.
            Info = Info with { IsStopped = true };
            if (_isThere) Save();
            _completion.TrySetCanceled();
        }
        catch (Exception ex)
        {
            Exception failure = Explain(ex);
            _logger.LogError(ex, "An export on another computer failed.");
            End(OutputResult.OfFailure(failure, DateTimeOffset.Now, GetTime(), ExportFailures.Describe(failure), (failure as SentExportException)?.Detail));
            _completion.TrySetException(failure);
        }

        _sent.TrySetCanceled();

        // Nobody knows it when Beutl was closed meanwhile.
        TimeSpan GetTime() => _request is null ? TimeSpan.Zero : Stopwatch.GetElapsedTime(started);
    }

    private void End(OutputResult result)
    {
        Info = Info with { Result = (result with { Computer = Info.ComputerName }).ToJson() };
        Save();
    }

    // False when the next start will not know of it.
    private bool Save()
    {
        try
        {
            Directory.CreateDirectory(_folder);
            JsonHelper.WriteAtomically(
                Path.Combine(_folder, SentExports.RecordFile), writer => JsonSerializer.Serialize(writer, Info, RemoteJson.Options), journal: false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not keep an export on another computer for the next start.");
            return false;
        }
    }

    // ---- the way there

    private async Task SendAsync(SentExportRequest request)
    {
        Directory.CreateDirectory(_folder);
        // One of an earlier attempt would stand for this one at the next start.
        Delete(Path.Combine(_folder, SentExports.RecordFile));
        if (request.Source is SceneToSend scene) await SendAsync(scene, request.Settings).ConfigureAwait(false);
        else await AskAsync((SceneThere)request.Source, request.Settings).ConfigureAwait(false);

        if (Save()) _sent.TrySetResult();
        foreach (string file in (ReadOnlySpan<string>)[ComputerExportPackage.ProjectPath, ComputerExportPackage.JobPath])
            Delete(Path.Combine(_folder, file));
        Show(OutputStep.Waiting, null);
    }

    // The other computer has everything, and takes the scene as it is when it hears of this.
    private Task AskAsync(SceneThere scene, ComputerExportSettings settings) => UseAsync(async connection =>
    {
        _isThere = true;
        return await WatchAsync(connection, connection.RequestAsync<RemoteComputerExportSceneParams, RemoteComputerExport>(
            RemoteComputerExportMethods.SceneCapability, RemoteComputerExportMethods.StartScene, new RemoteComputerExportSceneParams(
                Info.Id, _requestId, scene.Scene, settings.FileName, settings.Format, settings.WriteVideo(), settings.WriteAudio(), settings.FrameFit.ToString(),
                settings.Supersampling, settings.SizeLimit, settings.Loudness?.Lufs, settings.Loudness?.PeakLimitDb), _token)).ConfigureAwait(false);
    });

    private async Task SendAsync(SceneToSend scene, ComputerExportSettings settings)
    {
        ComputerExportPackage package = await Task.Run(() => ComputerExportPackage.Create(
            scene.Scene, scene.Range, settings.Format, scene.Fonts, scene.MinAppVersion)).WaitAsync(_token).ConfigureAwait(false);
        Info = Info with
        {
            Media = package.Files.Where(file => file.Streams is not null).ToDictionary(file => file.Path, file => Path.GetFileName(file.Source)),
        };
        for (int changes = 0; ; changes++)
        {
            (RemoteContent job, IReadOnlyList<RemoteContentFile> files) = await package.PackAsync(
                _folder, settings, _owner.Services.Decoders, _owner.Hashes, _token).ConfigureAwait(false);
            try
            {
                await UseAsync(async connection =>
                {
                    await TransferAsync(OutputStep.Sending, files, connection.SendAsync).ConfigureAwait(false);
                    _isThere = true;
                    await WatchAsync(connection, connection.RequestAsync<RemoteComputerExportStartParams, RemoteComputerExport>(
                        RemoteComputerExportMethods.Capability, RemoteComputerExportMethods.Start, new RemoteComputerExportStartParams(Info.Id, job), _token))
                        .ConfigureAwait(false);
                    return true;
                }).ConfigureAwait(false);
                break;
            }
            // A file was saved again meanwhile, or the other computer has let go of one.
            catch (Exception ex) when (FindChanged(ex) is { } changed && changes < MaxChanges)
            {
                foreach (RemoteContentFile file in files.Where(file => changed.Contains(file.Content.Sha256))) _owner.Hashes.Forget(file.Path);
            }
        }
    }

    private static IReadOnlyList<string>? FindChanged(Exception exception) => exception switch
    {
        RemoteComputerException { Error: RemoteComputerError.ContentsChanged } changed => changed.Contents,
        RemoteRpcException { Code: RemoteErrorCodes.ContentsChanged } changed => RemoteJson.FromElement<RemoteContentsChanged>(changed.ErrorData)?.Contents ?? [],
        _ => null,
    };

    // ---- while it is made

    // Returns the list of what came of it.
    private Task<RemoteContent> FollowAsync() => UseAsync(async connection =>
    {
        EventHandler ask = (_, _) => _news.Writer.TryWrite(null);
        connection.Renewed += ask;
        connection.Lost += ask;
        try
        {
            RemoteComputerExport? state = null;
            while (true)
            {
                state ??= await AskAsync(connection).ConfigureAwait(false);
                switch (state.State)
                {
                    case RemoteComputerExportState.Completed when state.Results is { IsValid: true, Size: <= LongestList } results:
                        return results;
                    case RemoteComputerExportState.Stopped:
                        throw new SentExportException(string.Format(ExportStrings.Computer_Stopped, Computer));
                    case RemoteComputerExportState.Failed or RemoteComputerExportState.Completed:
                        throw Explain(state.Problem ?? new RemoteComputerExportProblem(RemoteComputerExportProblemKind.Other));
                    case RemoteComputerExportState.Waiting:
                        Show(OutputStep.Waiting, null);
                        break;
                    default:
                        Show(OutputStep.Exporting, state.Ratio ?? 0, state.RemainingSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null);
                        break;
                }

                _wasTakenUp = false;
                state = await HearAsync(connection).ConfigureAwait(false);
            }
        }
        finally
        {
            connection.Renewed -= ask;
            connection.Lost -= ask;
        }
    });

    private Task<RemoteComputerExport> AskAsync(RemoteComputerConnection connection)
    {
        // What it has told so far is older than its answer.
        while (_news.Reader.TryRead(out _)) { }
        return WatchAsync(connection, connection.RequestAsync<RemoteComputerExportParams, RemoteComputerExport>(
            RemoteComputerExportMethods.Capability, RemoteComputerExportMethods.Status, new RemoteComputerExportParams(Info.Id), _token));
    }

    // The next news, or null when the other computer has to be asked.
    private async Task<RemoteComputerExport?> HearAsync(RemoteComputerConnection connection)
    {
        await WatchAsync(connection, _news.Reader.WaitToReadAsync(_token).AsTask()).ConfigureAwait(false);
        RemoteComputerExport? last = null;
        while (_news.Reader.TryRead(out RemoteComputerExport? told))
        {
            if (told is null) return null;
            last = told;
        }

        return last;
    }

    // ---- the way back

    private Task<(string File, long Bytes)> ReceiveAsync(RemoteContent made) => UseAsync(async connection =>
    {
        string list = Path.Combine(_folder, "results.json");
        Show(OutputStep.Receiving, 0);
        await connection.ReceiveAsync([new RemoteContentFile(made, list)], null, _token).ConfigureAwait(false);
        RemoteComputerExportResults? results = JsonSerializer.Deserialize<RemoteComputerExportResults>(File.ReadAllBytes(list), RemoteJson.Options);
        if (results is not { Files: { Count: > 0 } files } || files.Any(file => !file.Content.IsValid))
            throw new InvalidDataException("The other computer names no files.");

        Loudness = results.Loudness;

        string[]? names = SequenceNames(files);
        using StagedOutputFile? staged = names is null ? null : Stage();
        RemoteContentFile[] here;
        string directory = Path.GetDirectoryName(Info.Destination)!;
        // Receiving replaces what is there, so where nothing may be replaced, the file has another name until it is complete. The
        // next connection goes on with it.
        string? aside = names is null && Info.KeepsExistingFiles
            ? Path.Combine(directory, $".{Info.Id:N}{Path.GetExtension(Info.Destination)}") : null;
        if (names is null)
        {
            here = [new RemoteContentFile(files[0].Content, aside ?? Info.Destination)];
        }
        else
        {
            string folder = Path.GetDirectoryName(staged!.TemporaryPath)!;
            here = [.. files.Zip(names, (file, name) => new RemoteContentFile(file.Content, Path.Combine(folder, name)))];
        }

        if (Info.KeepsExistingFiles
            && (names is null ? [Info.Destination] : names.Select(name => Path.Combine(directory, name))).FirstOrDefault(Path.Exists) is { } existing)
        {
            // An earlier run of Beutl can have left a part of the file.
            if (aside is not null) Delete(here[0].PartPath);
            throw new SentExportException(MessageStrings.AlreadyExists, existing);
        }

        try
        {
            await TransferAsync(OutputStep.Receiving, here, connection.ReceiveAsync).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            // Nobody goes on with what has arrived.
            foreach (RemoteContentFile file in here) Delete(file.PartPath);
            throw;
        }

        string first;
        try
        {
            first = staged?.Commit([.. here.Select(file => file.Path)], _token)[0] ?? Info.Destination;
            if (aside is not null) File.Move(aside, Info.Destination);
        }
        catch (StagedOutputFile.ExistingOutputException ex)
        {
            throw new SentExportException(MessageStrings.AlreadyExists, ex.ExistingPath);
        }
        catch (IOException) when (aside is not null && Path.Exists(Info.Destination))
        {
            Delete(aside);
            throw new SentExportException(MessageStrings.AlreadyExists, Info.Destination);
        }

        if (names is null && Info.Chapters is { Items.Count: > 0 } chapters)
        {
            // The file is in its place already, so stopping the export does not reach this.
            LacksChapters = !SceneExport.AddChapters(first, chapters.Items, chapters.Opening);
            if (!LacksChapters) Chapters = ExportChapter.ToList(chapters.Items);
        }

        FileCount = here.Length;
        try
        {
            await RemoveThereAsync(connection).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is RemoteComputerException or RemoteRpcException or OperationCanceledException)
        {
            // The other computer deletes it itself after a day.
            _logger.LogInformation(ex, "An export on another computer could not be removed there.");
        }

        long added = Chapters is null ? 0 : new FileInfo(first).Length - here[0].Content.Size;
        return (first, here.Sum(file => file.Content.Size) + added);
    });

    private StagedOutputFile Stage()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Info.Destination)!);
        return new StagedOutputFile(Info.Destination) { KeepsExistingFiles = Info.KeepsExistingFiles };
    }

    // A single file goes to the requested path unless the encoder added a frame number. Numbered files get the names that an export
    // on this computer gives: the requested one with that number before its ending, and nothing else of what the other one says.
    private string[]? SequenceNames(IReadOnlyList<RemoteComputerExportFile> files)
    {
        string requested = Path.GetFileName(Info.Destination);
        string cleaned = CleanUp(requested);
        var ofExport = new Regex(
            $@"^{Regex.Escape(Path.GetFileNameWithoutExtension(cleaned))}([ _.-]?[0-9]+)?{Regex.Escape(Path.GetExtension(cleaned))}\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        // The protocol separates folders with "/", so what has one is not the name of a file.
        Match[] matches = [.. files.Select(file => file.Path is { } path && !path.Contains('/') ? ofExport.Match(CleanUp(path)) : Match.Empty)];
        if (matches is [var only] && !only.Groups[1].Success) return null;

        string stem = Path.GetFileNameWithoutExtension(requested), extension = Path.GetExtension(requested);
        string[] names = [.. matches.Select(match => stem + match.Groups[1].Value + extension)];
        if (!matches.All(match => match.Success) || names.Distinct(StringComparer.OrdinalIgnoreCase).Count() < names.Length)
            throw new InvalidDataException("The other computer names files that are not of this export.");
        return names;

        // The other computer names its files after the requested name as cleaned up by the rules of its own system, which this one
        // cannot know. Cleaned up by the strictest rules, the two can be compared.
        static string CleanUp(string name)
            => RemoteFilePaths.RemoveInvalidCharacters(PortableFileName.RemoveInvalidCharacters(name), "export");
    }

    private Task RemoveThereAsync(RemoteComputerConnection connection) => connection.RequestAsync(
        RemoteComputerExportMethods.Capability, RemoteComputerExportMethods.Remove, new RemoteComputerExportParams(Info.Id), _owner.Closing);

    // For one that nobody wants any more. The other computer can be away, and is told once it is back.
    public async Task RemoveAsync()
    {
        if (_isThere)
        {
            while (!_owner.Closing.IsCancellationRequested && Info.StartedAt + SentExports.Retention > DateTimeOffset.Now)
            {
                try
                {
                    await _owner.WaitUntilOnlineAsync(Key, _owner.Closing).ConfigureAwait(false);
                    using ComputerConnections.Lease lease = await _owner.Connections.OpenAsync(Key, _owner.Closing).ConfigureAwait(false);
                    await RemoveThereAsync(lease.Connection).ConfigureAwait(false);
                    break;
                }
                // It has answered, or there is no link any more, and asking again changes nothing.
                catch (Exception ex) when (ex is RemoteRpcException or RemoteComputerException { Error: not RemoteComputerError.Offline })
                {
                    break;
                }
                catch (Exception ex) when (ex is RemoteComputerException or OperationCanceledException)
                {
                    await Task.Delay(s_longestPause, _owner.Closing).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }
            }

            if (_owner.Closing.IsCancellationRequested) return;
        }

        DeleteFolder();
    }

    public void DeleteFolder()
    {
        try
        {
            if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not delete what is left of an export on another computer.");
        }
    }

    // ---- the connection

    // Does something over a connection with the other computer, and does it again on the next one when that computer goes away. Also
    // when the two do not reach each other directly any more, as when one of them is in another network for a while.
    private async Task<T> UseAsync<T>(Func<RemoteComputerConnection, Task<T>> use)
    {
        for (int failures = 1; ; failures++)
        {
            long begun = Stopwatch.GetTimestamp();
            try
            {
                using ComputerConnections.Lease lease = await _owner.Connections.OpenAsync(Key, _token).ConfigureAwait(false);
                return await use(lease.Connection).ConfigureAwait(false);
            }
            catch (RemoteComputerException ex) when (
                ex.Error == RemoteComputerError.Offline || (ex.Error == RemoteComputerError.NoDirectConnection && (_isThere || _hasHadRoute)))
            {
                _logger.LogInformation(ex, "Another computer that exports is away.");
            }

            ShowCutOff();
            if (Stopwatch.GetElapsedTime(begun) > s_longestPause) failures = 1;
            TimeSpan pause = TimeSpan.FromSeconds(Math.Pow(2, Math.Min(failures, 10)) / 2);
            await Task.Delay(pause < s_longestPause ? pause : s_longestPause, _token).ConfigureAwait(false);
            await _owner.WaitUntilOnlineAsync(Key, _token).ConfigureAwait(false);
        }
    }

    // Waits for what the other computer says, and tells meanwhile whether the two hear each other.
    private async Task<T> WatchAsync<T>(RemoteComputerConnection connection, Task<T> answer)
    {
        long connected = Stopwatch.GetTimestamp();
        while (await Task.WhenAny(answer, Task.Delay(s_interval, CancellationToken.None)).ConfigureAwait(false) != answer)
        {
            if (connection.Session.IsConnected)
            {
                connected = Stopwatch.GetTimestamp();
                ShowConnected();
            }
            else if (Stopwatch.GetElapsedTime(connected) > s_quiet)
            {
                ShowCutOff();
            }
        }

        return await answer.ConfigureAwait(false);
    }

    // Sends or receives the files, and tells how far it is.
    private async Task TransferAsync(
        OutputStep step, IReadOnlyList<RemoteContentFile> files,
        Func<IReadOnlyList<RemoteContentFile>, IProgress<RemoteContentProgress>?, CancellationToken, Task> transfer)
    {
        var progress = new TransferProgress(this, step);
        Task running = transfer(files, progress, _token);
        long moved = Stopwatch.GetTimestamp(), done = 0;
        while (await Task.WhenAny(running, Task.Delay(s_interval, CancellationToken.None)).ConfigureAwait(false) != running)
        {
            if (progress.Done < progress.Total && progress.Done == done)
            {
                if (Stopwatch.GetElapsedTime(moved) > s_standstill) ShowCutOff();
            }
            else
            {
                (moved, done) = (Stopwatch.GetTimestamp(), progress.Done);
                // The last report before a pause does not show by itself.
                if (progress.Total > 0) progress.Show();
            }
        }

        await running.ConfigureAwait(false);
        progress.LearnSpeed();
    }

    // Reports come from the threads that send and receive.
    private sealed class TransferProgress(SentExport export, OutputStep step) : IProgress<RemoteContentProgress>
    {
        private readonly object _gate = new();
        private long _shownAt;
        private long _begun;

        public long Done { get; private set; }

        public long Total { get; private set; }

        public void Report(RemoteContentProgress value)
        {
            lock (_gate)
            {
                if (_begun == 0) _begun = Stopwatch.GetTimestamp();
                (Done, Total) = (value.Done, value.Total);
                if (Done > 0) export._hasHadRoute = true;
                if (value.Done == value.Total || _shownAt == 0 || Stopwatch.GetElapsedTime(_shownAt) >= OutputProgressTracker.PublishInterval) Show();
            }
        }

        public void Show()
        {
            lock (_gate)
            {
                _shownAt = Stopwatch.GetTimestamp();
                export.Show(step, Total > 0 ? (double)Done / Total : 1, done: Done, total: Total);
            }
        }

        public void LearnSpeed()
        {
            lock (_gate)
            {
                if (_begun != 0) export._owner.LearnSpeed(export.Key, Total, Stopwatch.GetElapsedTime(_begun));
            }
        }
    }

    // ---- what the user is told

    private void Show(OutputStep step, double? ratio, TimeSpan? remaining = null, long done = 0, long total = 0)
    {
        double sent = Info.IsSceneThere ? 0 : 0.18;
        double whole = step switch
        {
            OutputStep.Preparing => 0,
            OutputStep.Sending => (ratio ?? 0) * sent,
            OutputStep.Waiting => sent,
            OutputStep.Exporting => sent + ((ratio ?? 0) * (MadeRatio - sent)),
            _ => MadeRatio + ((ratio ?? 0) * (1 - MadeRatio)),
        };
        _progress.Value = new OutputProgress(OutputStage.Running, whole, remaining, new OutputStepProgress(step, ratio, done, total)
        {
            WasMadeMeanwhile = _wasTakenUp && step == OutputStep.Receiving,
        });
    }

    private void ShowCutOff() => Change(cutOff: true);

    private void ShowConnected() => Change(cutOff: false);

    private void Change(bool cutOff)
    {
        OutputProgress progress = _progress.Value;
        if (progress.Elsewhere is { } step && step.IsCutOff != cutOff)
            _progress.Value = progress with { Elsewhere = step with { IsCutOff = cutOff } };
    }

    private Exception Explain(Exception exception) => exception switch
    {
        SentExportException => exception,
        RemoteRpcException { Code: RemoteErrorCodes.ExportNotFound } => new SentExportException(string.Format(ExportStrings.Computer_Gone, Computer), innerException: exception),
        // What was offered is not there any more.
        RemoteComputerException { Error: RemoteComputerError.ContentsChanged } when _sent.Task.IsCompletedSuccessfully
            => new SentExportException(string.Format(ExportStrings.Computer_Gone, Computer), innerException: exception),
        _ when FindChanged(exception) is not null => new SentExportException(ExportStrings.Computer_FilesChanged, innerException: exception),
        RemoteComputerException error => new SentExportException(ComputerExportText.Describe(error, Computer), innerException: exception),
        // Something is wrong with the folder here.
        _ when ExportFailures.Describe(exception) is not null => exception,
        _ => new SentExportException(string.Format(ExportStrings.Computer_Failed, Computer), exception.Message, exception),
    };

    private SentExportException Explain(RemoteComputerExportProblem problem)
    {
        // The other computer knows the files by their places in the export.
        if (problem is { Kind: RemoteComputerExportProblemKind.Media, Names: { } paths })
            problem = problem with { Names = [.. paths.Select(path => Info.Media?.GetValueOrDefault(path) ?? Path.GetFileName(path))] };
        return new SentExportException(ComputerExportText.Describe(problem, Computer, _owner.Services.FindExtension), problem.Message);
    }

    private static void Delete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // It goes with the folder, or stays.
        }
    }
}
