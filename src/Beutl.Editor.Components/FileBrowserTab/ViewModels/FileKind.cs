using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Editor.Html;
using Beutl.Editor.Services.Captions;
using Beutl.Media.Decoding;

namespace Beutl.Editor.Components.FileBrowserTab.ViewModels;

// The kinds that the media of a project are sorted by. Other has what can be put on the timeline too, such as subtitles.
internal enum FileKind
{
    Video,
    Image,
    Audio,
    Scene,
    Other,
}

internal static class FileKinds
{
    public static IReadOnlyList<FileKind> All { get; } = Enum.GetValues<FileKind>();

    // Null for a file that cannot be put on the timeline.
    public static FileKind? Find(FileThumbnailService thumbnails, string path)
        => thumbnails.Decoders.FileExtensions.Classify(path) switch
        {
            MediaFileKind.Video => FileKind.Video,
            MediaFileKind.Image => FileKind.Image,
            MediaFileKind.Audio => FileKind.Audio,
            _ => CaptionFileImport.IsCaptionFile(path) || HtmlCompositionFiles.IsHtml(path) ? FileKind.Other : null,
        };

    public static string GetDisplayName(FileKind kind) => kind switch
    {
        FileKind.Video => Strings.Video,
        FileKind.Image => MissingMediaStrings.Image,
        FileKind.Audio => Strings.Audio,
        FileKind.Scene => Strings.Scene,
        _ => Strings.Others,
    };
}
