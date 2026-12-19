using Beutl.Configuration;
using Beutl.Editor.Html;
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
    private HtmlCompositionSync? _htmlCompositions;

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

        public void Edit(Action action, string name)
            => editor.HistoryManager.ExecuteInTransaction(action, name);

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
                    (editor.Scene.FrameSize.Value.Width, editor.Scene.FrameSize.Value.Height));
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
