using Beutl.Audio;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.FileBrowserTab.ViewModels;

// Gives the selected elements another file.
public sealed partial class FileBrowserTabViewModel
{
    internal bool CanReplaceSelected(FileSystemItemViewModel item) => item.IsFile && FindSources(item.Kind, withSound: false).Any();

    // The elements keep their length and their place, which are what one has edited around.
    internal async Task ReplaceSelectedAsync(FileSystemItemViewModel item)
    {
        if (_disposed || !_editorContext.IsEnabled.Value) return;

        string path = item.FullPath;
        try
        {
            bool hasSound = item.Kind == FileKind.Video && await Task.Run(() => HasSound(path));
            // What is selected can have changed in the meantime, or the editor closed.
            if (_disposed || !_editorContext.IsEnabled.Value) return;

            Action<string>[] sources = [.. FindSources(item.Kind, hasSound)];
            if (sources.Length == 0) return;

            _editorContext.GetRequiredService<HistoryManager>().ExecuteInTransaction(
                () =>
                {
                    foreach (Action<string> source in sources)
                        source(path);
                },
                Strings.FileBrowser_ReplaceSelected, EditNames.Expression);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to replace the media of the selected elements.");
            _editorContext.GetRequiredService<INotificationService>().ShowError(Strings.FileBrowser_ReplaceSelected, MessageStrings.OperationFailed);
        }
    }

    // What opens a file in the selected elements that show or play one of its kind. With a video goes its sound, where that
    // is selected too, as it is an element of its own.
    private IEnumerable<Action<string>> FindSources(FileKind? kind, bool withSound)
    {
        if (kind is not (FileKind.Video or FileKind.Image or FileKind.Audio)
            || _editorContext.GetService<Scene>() is not { } scene
            || _editorContext.GetService<IEditorSelection>() is not { } selection)
            yield break;

        EngineObject[] objects = [.. selection.SelectedElements.Where(element => ElementEditability.IsEditable(element, scene)).SelectMany(element => element.Objects)];
        SourceVideo[] videos = [.. objects.OfType<SourceVideo>().Where(video => IsPlain(video.Source))];
        foreach (EngineObject target in objects)
        {
            switch (target)
            {
                case SourceVideo video when kind == FileKind.Video && IsPlain(video.Source):
                    yield return path => video.Source.Value = VideoSource.Open(path);
                    break;
                case SourceImage image when kind == FileKind.Image && IsPlain(image.Source):
                    yield return path => image.Source.Value = ImageSource.Open(path);
                    break;
                case SourceSound sound when IsPlain(sound.Source)
                    && (kind == FileKind.Audio || withSound && videos.Any(video => HaveSameFile(video.Source.Value, sound.Source.Value))):
                    yield return path => sound.Source.Value = SoundSource.Open(path);
                    break;
            }
        }

        // An expression or keyframes would go on giving the old file.
        static bool IsPlain<T>(IExpressionProperty<T> property) => property.Expression is null;

        static bool HaveSameFile(MediaSource? first, MediaSource? second)
            => first is { HasUri: true } && second is { HasUri: true } && first.Uri == second.Uri;
    }

    private bool HasSound(string path)
    {
        try
        {
            using MediaReader? reader = _thumbnails.Decoders.OpenMediaFile(path, new MediaOptions(MediaMode.Audio) { IsBackground = true });
            return reader is { HasAudio: true };
        }
        catch (Exception)
        {
            return false;
        }
    }
}
