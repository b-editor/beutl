using System.Reactive.Subjects;
using Beutl.Configuration;
using Beutl.Editor.Html;
using Beutl.Editor.Operations;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.ViewModels;

// The HTML compositions that the scene holds elements of, and their files: what is done to the elements is written to the
// attributes of the clips in the file, and what is done to the file, by an agent or by hand, is read into the elements.
public sealed partial class EditViewModel
{
    // Each reading of a composition. What follows from an edit changes the scene there without a step of history: it is saved, and its old frames
    // are dropped, as after a step.
    private readonly Subject<System.Reactive.Unit> _htmlCompositionsRead = new();
    private HtmlCompositionSync? _htmlCompositions;
    private bool _isWritingBetweenSteps;

    // For tests, and for what has to be written before the scene is saved.
    internal HtmlCompositionSync? HtmlCompositions => _htmlCompositions;

    private void StartHtmlCompositions()
    {
        var sync = new HtmlCompositionSync(Scene, new HtmlCompositionHost(this));
        _htmlCompositions = sync;
        sync.DisposeWith(_disposables);
        try
        {
            sync.Start();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The scene opens without its compositions followed, rather than not at all.
            _logger.LogError(ex, "Following the HTML compositions of scene ({SceneId}) failed.", SceneId);
        }

        // What opening the scene has changed is not saved by itself. It comes from the HTML, which is read each time the scene is opened.
        sync.Reconciled += OnHtmlCompositionRead;
    }

    private void OnHtmlCompositionRead(object? sender, EventArgs e)
    {
        // An edit that is going on is not saved half-way. What was read is saved with it when it is over, and what is written between two steps of the
        // history is saved with the step that was made or replayed.
        if (!_disposed && !_isWritingBetweenSteps && !HistoryManager.HasPendingOperations)
        {
            _htmlCompositionsRead.OnNext(System.Reactive.Unit.Default);
        }
    }

    // What follows from an edit is not in the history. The next step has to find it there, whether it is made or replayed.
    private void FlushHtmlCompositionsBetweenSteps()
    {
        // Off the UI thread, and in the middle of an edit, it is left to the timer of the sync.
        if (_htmlCompositions is not { } sync || !Avalonia.Threading.Dispatcher.UIThread.CheckAccess() || HistoryManager.HasPendingOperations)
        {
            return;
        }

        _isWritingBetweenSteps = true;
        try
        {
            sync.FlushBetweenSteps();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogError(ex, "Writing the HTML compositions of scene ({SceneId}) failed.", SceneId);
        }
        finally
        {
            _isWritingBetweenSteps = false;
        }
    }

    // What was done to the elements in the last moments is written to the files before the scene is saved or closed: the files are
    // where the clips are kept, and the next time the scene opens it takes the times of its elements from them.
    internal void FlushHtmlCompositions()
    {
        if (_htmlCompositions is not { } sync)
        {
            return;
        }

        try
        {
            if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
            {
                sync.Flush();
            }
            else
            {
                Avalonia.Threading.Dispatcher.UIThread.Invoke(sync.Flush);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogError(ex, "Writing the HTML compositions of scene ({SceneId}) failed.", SceneId);
        }
    }

    // What was done to the files until now is read, rather than after a moment. In the middle of an edit of the user it is left to the watcher.
    internal async Task ReadHtmlCompositionsAsync()
    {
        if (_htmlCompositions is not { } sync)
        {
            return;
        }

        await Task.Run(sync.PrepareAll);
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (!_disposed && !HistoryManager.IsEditing)
            {
                sync.ReadChanged();
            }
        });
    }

    // A composition that an edit added is read before that edit is saved, so that the file of the scene remembers what was read of it
    // also when nothing else is done before the project is closed. Returns what the reading changed in the scene, for the same save: a
    // clip that the file has gained since is remembered as one that the scene has, and would count as deleted without its element.
    private List<ChangeOperation> ReadAddedHtmlCompositions()
    {
        var changes = new List<ChangeOperation>();
        try
        {
            using IDisposable collecting = _operations.Subscribe(changes.Add);
            _htmlCompositions?.ReadAdded();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogError(ex, "Reading the added HTML compositions of scene ({SceneId}) failed.", SceneId);
        }

        return changes;
    }

    private sealed class HtmlCompositionHost(EditViewModel editor) : IHtmlCompositionHost
    {
        public bool AutoAdjustDuration
            => editor.GetRequiredService<GlobalConfiguration>().EditorConfig.AutoAdjustSceneDuration.Value;

        public void Invoke(Action action)
        {
            if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
            {
                action();
            }
            else
            {
                Avalonia.Threading.Dispatcher.UIThread.Invoke(action);
            }
        }

        public void InvokeEdit(Action action)
        {
            void Run()
            {
                if (editor._disposed)
                {
                    return;
                }

                // Now when the person is not in the middle of an edit, and when they are done with it when they are.
                Task queued = editor.HistoryManager.RunAfterEditAsync(() =>
                {
                    try
                    {
                        action();
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        editor._logger.LogError(ex, "Reading the HTML compositions of scene ({SceneId}) again failed.", editor.Scene.Id.Value);
                    }
                });
                _ = queued.ContinueWith(
                    static task => _ = task.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted,
                    TaskScheduler.Default);
            }

            if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
            {
                Run();
            }
            else
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(Run);
            }
        }

        public void ReadFileChange(Action read)
        {
            if (editor.EditorService.AgentHost?.TurnHistory is { } turns)
                turns.ReadFileChange(editor.HistoryManager, editor.Scene, read);
            else
                read();
        }

        public void Edit(Action action, string name)
            => editor.HistoryManager.ExecuteInTransaction(action, name);

        public void Record(Action apply, Action revert) => editor.HistoryManager.Record(
            new CustomOperation(apply, revert)
            {
                RetainsNoValues = true,
                SequenceNumber = editor.HistoryManager.GetNextSequenceNumber()
            });

        public Uri GetElementUri(Element element) => ElementAdderImpl.CreateElementUri(editor.Scene, element);

        public double? GetMediaLength(string path)
            => HtmlCompositionFiles.GetMediaLength(editor.GetRequiredService<DecoderRegistry>(), path);

        // The images and the videos that a reload adds are laid out as the page lays them out, as they are when a composition is added.
        public HtmlCompositionServices? Services
        {
            get
            {
                var decoders = editor.GetRequiredService<DecoderRegistry>();
                return new HtmlCompositionServices(
                    path => HtmlCompositionFiles.GetMediaLength(decoders, path),
                    (path, kind) => HtmlCompositionFiles.GetMediaSize(decoders, path, kind),
                    decoders.HtmlPages,
                    (editor.Scene.FrameSize.Value.Width, editor.Scene.FrameSize.Value.Height),
                    HtmlCompositionFiles.IsAnimatedImage);
            }
        }

        public void Report(HtmlCompositionReport report)
        {
            void Show()
            {
                if (editor._disposed)
                {
                    return;
                }

                INotificationService notifications = editor.GetRequiredService<INotificationService>();
                string title = Path.GetFileName(report.Path);
                switch (report.Kind)
                {
                    case HtmlCompositionReportKind.ClipsRemoved:
                        notifications.ShowWarning(title, string.Format(Strings.HtmlCompositionClipsRemovedFormat, Describe(report.Clips)));
                        break;
                    case HtmlCompositionReportKind.WriteFailed:
                        notifications.ShowError(title, Strings.HtmlCompositionWriteFailed);
                        break;
                    case HtmlCompositionReportKind.FileMissing:
                        notifications.ShowWarning(title, Strings.HtmlCompositionFileMissing);
                        break;
                    case HtmlCompositionReportKind.FileUnreadable:
                        notifications.ShowWarning(title, Strings.HtmlCompositionFileUnreadable);
                        break;
                    case HtmlCompositionReportKind.MediaLayout:
                        notifications.ShowInformation(title, string.Format(Strings.HtmlCompositionLayoutNotesFormat, report.Message));
                        break;
                    case HtmlCompositionReportKind.LockedElements:
                        notifications.ShowWarning(title, string.Format(Strings.HtmlCompositionLockedElementsFormat, report.Message));
                        break;
                    case HtmlCompositionReportKind.TextKept:
                        notifications.ShowWarning(title, Strings.HtmlCompositionTextKept);
                        break;
                    case HtmlCompositionReportKind.CopiedElements:
                        notifications.ShowInformation(title, string.Format(Strings.HtmlCompositionCopiedElementsFormat, report.Message));
                        break;
                }
            }

            if (report.Message is { Length: > 0 } message)
            {
                editor._logger.LogWarning("HTML composition {Path}: {Kind}: {Message}", report.Path, report.Kind, message);
            }

            if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
            {
                Show();
            }
            else
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(Show);
            }
        }

        // 'title (FilterEffect, Markers); intro (Transition)': each clip that went and what had been added to it.
        private static string Describe(IReadOnlyList<HtmlRemovedClip> clips)
            => string.Join(
                "; ",
                clips.Select(clip => $"{clip.ClipId} ({string.Join(", ", clip.Additions.Select(a => a.Contains('.') ? a[(a.IndexOf('.') + 1)..] : a))})"));
    }
}
