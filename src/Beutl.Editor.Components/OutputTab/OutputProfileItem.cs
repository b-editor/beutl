using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;
using Beutl.Api.Services;
using Beutl.Logging;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.Editor.Components.OutputTab;

public sealed class OutputProfileItem : IDisposable, IOutputExecutionController, IRunningOutput
{
    private const string CheckedKey = "Checked";

    // Of an output that does not tell how far it is, as one of an extension.
    private static readonly ReactivePropertySlim<OutputProgress> s_unknownProgress = new(
        new OutputProgress(OutputStage.Running)
    );

    private readonly ILogger<OutputProfileItem> _logger = Log.CreateLogger<OutputProfileItem>();
    private readonly IOutputRunHost _runHost;
    private readonly object _outputOperationSync = new();
    private readonly ReactivePropertySlim<bool> _isRunning = new();
    private CancellationTokenSource? _executionCancellation;
    private Task? _executionTask;
    private string? _runningDestination;
    private bool _disposeRequested;
    private bool _contextDisposed;

    internal OutputProfileItem(IOutputContext context, IEditorContext editorContext, IOutputRunHost runHost)
    {
        Context = context;
        EditorContext = editorContext;
        _runHost = runHost;

        _logger.LogInformation(
            "OutputProfileItem created. File: {File}, Context: {Context}",
            Context.Object.Uri,
            Context
        );
    }

    public IOutputContext Context { get; }

    public IEditorContext EditorContext { get; }

    public IReadOnlyReactiveProperty<bool> IsRunning => _isRunning;

    // Whether Export Checked Profiles exports this profile. It is saved with the profile.
    internal ReactivePropertySlim<bool> IsChecked { get; } = new();

    // The run of the checked profiles that is exporting this profile now, or null. Set and read on the UI thread.
    internal OutputBatchRun? BatchRun { get; set; }

    // The destination the current execution writes, which the context can no longer change.
    string? IRunningOutput.DestinationFile => Volatile.Read(ref _runningDestination);

    public bool TryStart([NotNullWhen(true)] out Task? execution)
    {
        IDisposable? outputOperation;
        IRunningOutput? destinationConflict = null;
        CancellationTokenSource? executionCancellation = null;
        TaskCompletionSource? completion = null;
        string? destination;
        lock (_outputOperationSync)
        {
            ObjectDisposedException.ThrowIf(_disposeRequested || _contextDisposed, this);
            if (_executionTask is not null)
            {
                execution = _executionTask;
                return true;
            }

            // The file this profile writes, when its context names one. The run host keeps another export off it.
            destination = (Context as IOutputDestination)?.DestinationFile;
            if (destination is not null)
            {
                destinationConflict = _runHost.FindRunningOutputWriting(destination);
            }

            outputOperation = destinationConflict is null ? _runHost.TryBeginOutputOperation() : null;
            if (outputOperation is not null)
            {
                executionCancellation = new CancellationTokenSource();
                completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _executionCancellation = executionCancellation;
                _executionTask = completion.Task;
                Volatile.Write(ref _runningDestination, destination);
            }
        }

        if (destinationConflict is not null)
        {
            _logger.LogWarning(
                "Could not start output for {File} because another export is writing {Destination}.",
                Context.Object.Uri,
                destination
            );
            EditorContext
                .GetRequiredService<INotificationService>()
                .ShowWarning(
                    Strings.Output,
                    string.Format(CultureInfo.CurrentCulture, Strings.Output_DestinationBusy, destination)
                );
            execution = null;
            return false;
        }

        if (outputOperation is null)
        {
            _logger.LogWarning(
                "Could not reserve the workspace before starting output for {File}.",
                Context.Object.Uri
            );
            EditorContext
                .GetRequiredService<INotificationService>()
                .ShowWarning(Strings.Output, Strings.Output_WorkspaceBusy);
            execution = null;
            return false;
        }

        _ = RunOutputAsync(outputOperation, executionCancellation!, completion!);
        execution = completion!.Task;
        return true;
    }

    public void Cancel()
    {
        CancellationTokenSource? cancellation;
        lock (_outputOperationSync)
        {
            if (_executionTask is null)
            {
                return;
            }

            cancellation = _executionCancellation;
        }

        try
        {
            cancellation?.Cancel();
        }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "An output cancellation callback failed.");
        }
    }

    string IRunningOutput.Name => Context.Name.Value;

    string IRunningOutput.Title
    {
        get
        {
            string name = Context.Name.Value;
            string? file = Context.Object.Uri is { } uri ? Path.GetFileName(uri.LocalPath) : null;
            return string.IsNullOrEmpty(file) ? name : $"{file} - {name}";
        }
    }

    bool IRunningOutput.IsByAgent => false;

    Guid? IRunningOutput.AgentThreadId => null;

    IReadOnlyReactiveProperty<OutputProgress> IRunningOutput.Progress =>
        (Context as IOutputProgressSource)?.Progress ?? s_unknownProgress;

    void IRunningOutput.StopWithItsRun()
    {
        BatchRun?.StopNow();
        Cancel();
    }

    private async Task RunOutputAsync(
        IDisposable outputOperation,
        CancellationTokenSource executionCancellation,
        TaskCompletionSource completion
    )
    {
        bool canceled = false;
        CancellationToken executionToken = executionCancellation.Token;
        List<Exception>? failures = null;
        IDisposable? runningOutput = null;
        try
        {
            _isRunning.Value = true;
            runningOutput = _runHost.TrackRunningOutput(this);

            executionToken.ThrowIfCancellationRequested();
            await Context.RunAsync(executionToken);
        }
        catch (OperationCanceledException) when (executionCancellation.IsCancellationRequested)
        {
            canceled = true;
        }
        catch (Exception ex)
        {
            failures = [ex];
        }
        finally
        {
            if (runningOutput is not null)
            {
                CaptureCleanupFailure(runningOutput.Dispose, ref failures);
            }

            CaptureCleanupFailure(executionCancellation.Dispose, ref failures);

            lock (_outputOperationSync)
            {
                if (ReferenceEquals(_executionCancellation, executionCancellation))
                {
                    _executionCancellation = null;
                }
            }

            CompleteExecution(completion, outputOperation, failures, canceled, executionToken);
        }
    }

    private void CompleteExecution(
        TaskCompletionSource completion,
        IDisposable outputOperation,
        List<Exception>? failures,
        bool canceled,
        CancellationToken cancellationToken
    )
    {
        bool disposeRunningProperty = false;
        while (true)
        {
            bool disposeContext;
            lock (_outputOperationSync)
            {
                disposeContext = TryClaimDeferredContextDisposal_NoLock(completion);
                if (!disposeContext)
                {
                    // Keep admission until any deferred context disposal has finished. The terminal
                    // task is published before releasing the lease so a newly admitted workspace
                    // mutation can never overlap an execution that still appears incomplete.
                    CaptureCleanupFailure(() => _isRunning.Value = false, ref failures);
                    disposeContext = TryClaimDeferredContextDisposal_NoLock(completion);
                    if (!disposeContext)
                    {
                        if (disposeRunningProperty)
                        {
                            CaptureCleanupFailure(_isRunning.Dispose, ref failures);
                        }

                        // Publish the terminal result before clearing the single-flight task. A
                        // concurrent start must either join this execution or observe it as already
                        // complete; it must never enter the context between those two state changes.
                        PublishTerminalResult(completion, failures, canceled, cancellationToken);
                        ReleaseOutputOperation_NoLock(outputOperation);
                        if (ReferenceEquals(_executionTask, completion.Task))
                        {
                            _executionTask = null;
                            Volatile.Write(ref _runningDestination, null);
                        }

                        return;
                    }
                }
            }

            if (disposeContext)
            {
                CaptureCleanupFailure(DisposeOutputContext, ref failures);
                disposeRunningProperty = true;
            }
        }
    }

    // A Dispose that arrived while this execution ran left the context to it; the first caller to
    // see that takes the disposal over.
    private bool TryClaimDeferredContextDisposal_NoLock(TaskCompletionSource completion)
    {
        if (_disposeRequested && !_contextDisposed && ReferenceEquals(_executionTask, completion.Task))
        {
            _contextDisposed = true;
            return true;
        }

        return false;
    }

    private static void PublishTerminalResult(
        TaskCompletionSource completion,
        List<Exception>? failures,
        bool canceled,
        CancellationToken cancellationToken
    )
    {
        if (failures is null)
        {
            if (canceled)
            {
                completion.TrySetCanceled(cancellationToken);
            }
            else
            {
                completion.TrySetResult();
            }
        }
        else if (failures.Count == 1)
        {
            completion.TrySetException(failures[0]);
        }
        else
        {
            completion.TrySetException(new AggregateException(failures));
        }
    }

    private void ReleaseOutputOperation_NoLock(IDisposable outputOperation)
    {
        try
        {
            outputOperation.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The output workspace lease failed during terminal release.");
        }
    }

    private static void CaptureCleanupFailure(Action cleanup, ref List<Exception>? failures)
    {
        try
        {
            cleanup();
        }
        catch (Exception ex)
        {
            (failures ??= []).Add(ex);
        }
    }

    public void Dispose()
    {
        bool disposeContext;
        lock (_outputOperationSync)
        {
            if (_disposeRequested)
            {
                return;
            }

            _disposeRequested = true;
            disposeContext = TryMarkContextDisposed();
        }

        if (disposeContext)
        {
            DisposeContext();
        }
    }

    internal bool TryClaimDisposalIfIdle()
    {
        lock (_outputOperationSync)
        {
            if (_disposeRequested)
            {
                return _contextDisposed;
            }

            if (_executionTask is not null)
            {
                return false;
            }

            _disposeRequested = true;
            return true;
        }
    }

    internal void CompleteClaimedDisposal()
    {
        bool disposeContext;
        lock (_outputOperationSync)
        {
            if (!_disposeRequested)
            {
                throw new InvalidOperationException("Output profile disposal was not claimed.");
            }

            disposeContext = TryMarkContextDisposed();
        }

        if (disposeContext)
        {
            DisposeContext();
        }
    }

    private bool TryMarkContextDisposed()
    {
        if (!_disposeRequested || _contextDisposed || _executionTask is not null)
        {
            return false;
        }

        _contextDisposed = true;
        return true;
    }

    private void DisposeContext()
    {
        Exception? contextFailure = null;
        try
        {
            DisposeOutputContext();
        }
        catch (Exception ex)
        {
            contextFailure = ex;
        }

        try
        {
            _isRunning.Dispose();
        }
        catch (Exception ex) when (contextFailure is not null)
        {
            throw new AggregateException(contextFailure, ex);
        }

        if (contextFailure is not null)
        {
            ExceptionDispatchInfo.Capture(contextFailure).Throw();
        }
    }

    private void DisposeOutputContext()
    {
        _logger.LogInformation("Disposing OutputProfileItem for file: {File}", Context.Object.Uri);
        Context.Dispose();
    }

    public static JsonNode ToJson(OutputProfileItem item)
    {
        var ctxJson = new JsonObject();
        item.Context.WriteToJson(ctxJson);
        var json = new JsonObject
        {
            ["Extension"] = TypeFormat.ToString(item.Context.Extension.GetType()),
            ["ObjectId"] = item.Context.Object.Id.Value,
        };
        // Written only when set, so an unchecked profile is saved as older versions save it.
        if (item.IsChecked.Value)
        {
            json[CheckedKey] = true;
        }

        json[nameof(Context)] = ctxJson;
        return json;
    }

    internal static bool TryClassifyObject(IEditorContext editorContext, JsonObject obj, out bool matchesCurrent)
    {
        // Resolve a legacy filename in the scene directory that contains these profiles.
        // The directory can move, but sibling scene files must keep their own profiles.
        if (obj.TryGetPropertyValue("ObjectId", out JsonNode? objectId))
        {
            if (objectId is JsonValue value)
            {
                if (value.TryGetValue<Guid>(out Guid guid))
                {
                    matchesCurrent = guid == editorContext.Object.Id.Value;
                    return true;
                }
                if (value.TryGetValue<string>(out string? raw) && Guid.TryParse(raw, out Guid parsed))
                {
                    matchesCurrent = parsed == editorContext.Object.Id.Value;
                    return true;
                }
            }
            matchesCurrent = false;
            return false;
        }
        if (
            obj.TryGetPropertyValue("File", out JsonNode? fileNode)
            && fileNode is JsonValue fileValue
            && fileValue.TryGetValue<string>(out string? file)
            && file.Length > 0
            && editorContext.Object.Uri is { IsFile: true } uri
        )
        {
            matchesCurrent = FilePathComparison.AreSameCanonicalPath(
                Path.Combine(Path.GetDirectoryName(uri.LocalPath)!, Path.GetFileName(file.Replace('\\', '/'))),
                uri.LocalPath
            );
            return true;
        }
        matchesCurrent = false;
        return false;
    }

    internal static OutputProfileItem? FromJson(
        IEditorContext editorContext,
        JsonNode json,
        ILogger logger,
        ExtensionProvider extensionProvider,
        IOutputRunHost runHost
    )
    {
        try
        {
            JsonObject obj = json.AsObject();
            JsonNode? contextJson = json[nameof(Context)];

            string extensionStr = obj["Extension"]!.AsValue().GetValue<string>();
            Type? extensionType = TypeFormat.ToType(extensionStr);
            OutputExtension? extension = Array.Find(extensionProvider.GetExtensions<OutputExtension>(), x =>
                x.GetType() == extensionType
            );

            obj.TryGetPropertyValue("ObjectId", out JsonNode? objectId);
            bool matchesObject = TryClassifyObject(editorContext, obj, out bool matchesCurrent) && matchesCurrent;

            if (
                contextJson != null
                && extension != null
                && matchesObject
                && ExtensionGuard.Call(extension, editorContext.GetService<INotificationService>(), () =>
                    extension.TryCreateContext(editorContext, out IOutputContext? created) ? created : null
                )
                    is { } context
            )
            {
                context.ReadFromJson(contextJson.AsObject());
                logger.LogInformation(
                    "OutputProfileItem created from JSON. ObjectId: {ObjectId}, Context: {Context}",
                    context.Object.Id.Value,
                    context
                );
                var item = new OutputProfileItem(context, editorContext, runHost);
                item.IsChecked.Value =
                    obj.TryGetPropertyValue(CheckedKey, out JsonNode? checkedNode)
                    && checkedNode is JsonValue checkedValue
                    && checkedValue.TryGetValue(out bool isChecked)
                    && isChecked;
                return item;
            }
            else
            {
                logger.LogWarning(
                    "Failed to create OutputProfileItem from JSON. ObjectId: {ObjectId}, Extension: {Extension}",
                    objectId,
                    extensionStr
                );
                return null;
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "An exception has occurred while creating OutputProfileItem from JSON.");
            return null;
        }
    }
}
