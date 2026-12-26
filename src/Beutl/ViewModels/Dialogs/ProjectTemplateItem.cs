using System.Text.Json.Nodes;
using Avalonia.Media.Imaging;
using Beutl.Controls.PropertyEditors;

namespace Beutl.ViewModels.Dialogs;

/// <summary>
/// A starting point for a new project. A built-in template sets the size, frame rate and audio of an empty
/// project. A user template is a project exported to a package, and the new project is a copy of it.
/// </summary>
public sealed class ProjectTemplateItem
{
    private ProjectTemplateItem(
        string id,
        string name,
        int width,
        int height,
        string frameRate,
        int sampleRate,
        SpeakerLayout channelLayout,
        string? frameLabel,
        string keywords,
        string? packagePath,
        Bitmap? thumbnail,
        JsonObject? dockLayout
    )
    {
        Id = id;
        Name = name;
        Width = width;
        Height = height;
        FrameRate = frameRate;
        SampleRate = sampleRate;
        ChannelLayout = channelLayout;
        FrameLabel = frameLabel;
        PackagePath = packagePath;
        Thumbnail = thumbnail;
        DockLayout = dockLayout;
        Summary = $"{width}×{height} · {frameRate} fps";
        SearchText = FontFamilySearchQuery.Normalize(
            $"{name} {keywords} {width}x{height} {width}×{height} {frameRate}fps"
        );
    }

    /// <summary>Gets the key the dialog remembers the template by: built-in names and user files never collide.</summary>
    public string Id { get; }

    public string Name { get; }

    public int Width { get; }

    public int Height { get; }

    /// <summary>Gets the frame rate as the frame rate box shows it, such as 30 or 29.97.</summary>
    public string FrameRate { get; }

    public int SampleRate { get; }

    public SpeakerLayout ChannelLayout { get; }

    /// <summary>Gets the text a built-in template's frame picture shows, such as 16:9.</summary>
    public string? FrameLabel { get; }

    /// <summary>Gets the package a user template copies, or null for a built-in template.</summary>
    public string? PackagePath { get; }

    public bool IsUserTemplate => PackagePath is not null;

    /// <summary>Gets the picture of a user template, or null when the package has none.</summary>
    public Bitmap? Thumbnail { get; }

    public bool HasThumbnail => Thumbnail is not null;

    /// <summary>Gets the dock layout the package keeps for its first scene, or null.</summary>
    public JsonObject? DockLayout { get; }

    /// <summary>Gets the size and frame rate, such as "1920×1080 · 30 fps".</summary>
    public string Summary { get; }

    // Normalized as FontFamilySearchQuery does, so a search ignores case, width and kana.
    internal string SearchText { get; }

    /// <summary>The id of the template the dialog selects when it remembers none.</summary>
    public const string DefaultId = "builtin:landscape-hd";

    /// <summary>Makes the templates that come with Beutl, named in the current language, in the order the dialog lists them.</summary>
    public static IReadOnlyList<ProjectTemplateItem> CreateBuiltIn() =>
        [
            Create(
                "landscape-hd",
                Strings.ProjectTemplate_LandscapeHd,
                1920,
                1080,
                "30",
                "16:9",
                "youtube landscape hd 1080p"
            ),
            Create(
                "portrait-short",
                Strings.ProjectTemplate_PortraitShort,
                1080,
                1920,
                "30",
                "9:16",
                "shorts tiktok reels portrait vertical"
            ),
            Create("square", Strings.ProjectTemplate_Square, 1080, 1080, "30", "1:1", "instagram square"),
            Create("uhd-4k", Strings.ProjectTemplate_Uhd4K, 3840, 2160, "30", "16:9 · 4K", "4k uhd 2160p"),
            Create(
                "gameplay-60",
                Strings.ProjectTemplate_Gameplay60,
                1920,
                1080,
                "60",
                "16:9 · 60p",
                "game gameplay 60fps"
            ),
            Create("cinema", Strings.ProjectTemplate_Cinema, 2560, 1080, "24", "21:9", "cinema film 24fps"),
        ];

    /// <summary>Makes the template for a project package.</summary>
    public static ProjectTemplateItem FromPackage(
        string packagePath,
        string name,
        int width,
        int height,
        string frameRate,
        int sampleRate,
        SpeakerLayout channelLayout,
        Bitmap? thumbnail,
        JsonObject? dockLayout
    )
    {
        return new ProjectTemplateItem(
            UserIdPrefix + Path.GetFileName(packagePath),
            name,
            width,
            height,
            frameRate,
            sampleRate,
            channelLayout,
            null,
            string.Empty,
            packagePath,
            thumbnail,
            dockLayout
        );
    }

    internal const string UserIdPrefix = "user:";

    /// <summary>Whether every word of <paramref name="normalizedWords"/> occurs in the template's text.</summary>
    internal bool Matches(IReadOnlyList<string> normalizedWords) =>
        normalizedWords.All(word => SearchText.Contains(word, StringComparison.Ordinal));

    private static ProjectTemplateItem Create(
        string key,
        string name,
        int width,
        int height,
        string frameRate,
        string frameLabel,
        string keywords
    )
    {
        // The sample rate and channels are what an empty project has always started with.
        return new ProjectTemplateItem(
            "builtin:" + key,
            name,
            width,
            height,
            frameRate,
            44100,
            SpeakerLayout.Stereo,
            frameLabel,
            keywords,
            null,
            null,
            null
        );
    }
}
