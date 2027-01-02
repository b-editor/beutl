using System.Collections.Immutable;
using Beutl.Audio;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Media.Source;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Html;

/// <summary>What an element of a composition holds.</summary>
internal enum HtmlElementContent
{
    /// <summary>The page without its clips.</summary>
    Page,

    /// <summary>A clip that the page draws.</summary>
    Drawn,

    Video,

    Image,

    /// <summary>The sound of an <c>audio</c> clip, or of a video.</summary>
    Sound,
}

/// <summary>
/// The elements of a placed composition, and what ties them to its file.
/// </summary>
/// <remarks>
/// <para>
/// An element belongs to a composition when it holds an <see cref="HtmlClip"/> whose <see cref="HtmlClip.ClipId"/> is set: the clip
/// id names the clip of the file that the element stands for, and the clip's source names the file. An element of a page or of a
/// clip that the page draws holds that clip as what it draws. An element of an image, a video or a sound holds Beutl's own media
/// object, and that clip next to it, switched off, so that the file is found by whatever finds the files of a project. Beside a picture
/// it also keeps the opacity and the transform that the page gave the picture (<see cref="HtmlMediaLayout.KeepOn"/>).
/// </para>
/// <para>A scene holds one placement of a file. Which elements of it are which is read from what the elements hold.</para>
/// </remarks>
internal static class HtmlCompositionElements
{
    // Paths are compared as the file system of the platform compares names.
    internal static StringComparison PathComparison { get; } =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    internal static StringComparer PathComparer { get; } = StringComparer.FromComparison(PathComparison);

    /// <summary>The tie of an element: its <see cref="HtmlClip"/> with a clip id, or null when the element belongs to no composition.</summary>
    public static HtmlClip? FindTie(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        foreach (EngineObject obj in element.Objects)
        {
            if (obj is HtmlClip { ClipId.Value: not null } clip)
            {
                return clip;
            }
        }

        return null;
    }

    /// <summary>Whether <paramref name="clip"/> only ties the image, the video or the sound beside it to a page, and shows nothing itself.</summary>
    public static bool IsTieOfMedia(Element element, HtmlClip clip)
        => clip is { IsEnabled.Value: false, ClipId.Value: not null }
           && GetContent(element, clip) is HtmlElementContent.Image or HtmlElementContent.Video or HtmlElementContent.Sound;

    /// <summary>The local file of the page that a tie names, or null.</summary>
    public static string? GetPath(HtmlClip clip)
        => clip.Source.Value is { HasUri: true } source && source.Uri.IsFile ? Normalize(source.Uri.LocalPath) : null;

    public static string Normalize(string path) => Path.GetFullPath(path);

    public static bool SamePath(string? a, string? b)
        => a is not null && b is not null
           && PathComparer.Equals(Normalize(a), Normalize(b));

    /// <summary>The elements of <paramref name="scene"/> that belong to the composition in the file <paramref name="path"/>.</summary>
    public static List<TiedElement> Find(Scene scene, string path)
    {
        ArgumentNullException.ThrowIfNull(scene);
        string full = Normalize(path);
        var found = new List<TiedElement>();
        foreach (Element element in scene.Children)
        {
            if (FindTie(element) is { } tie && PathComparer.Equals(GetPath(tie), full))
            {
                found.Add(new TiedElement(element, tie, tie.ClipId.Value!, GetContent(element, tie)));
            }
        }

        return found;
    }

    /// <summary>The files of the compositions that <paramref name="scene"/> holds elements of.</summary>
    public static List<string> FindPaths(Scene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);
        var paths = new List<string>();
        var seen = new HashSet<string>(PathComparer);
        foreach (Element element in scene.Children)
        {
            if (FindTie(element) is { } tie && GetPath(tie) is { } path && seen.Add(path))
            {
                paths.Add(path);
            }
        }

        return paths;
    }

    /// <summary>What an element of a composition holds, which is what tells its parts apart: the page, a clip the page draws, or media.</summary>
    public static HtmlElementContent GetContent(Element element, HtmlClip tie)
    {
        if (tie.ClipId.Value is { Length: 0 })
        {
            return HtmlElementContent.Page;
        }

        foreach (EngineObject obj in element.Objects)
        {
            switch (obj)
            {
                case SourceVideo:
                    return HtmlElementContent.Video;
                case SourceImage:
                    return HtmlElementContent.Image;
                case SourceSound:
                    return HtmlElementContent.Sound;
            }
        }

        return HtmlElementContent.Drawn;
    }

    /// <summary>Makes the element of one planned item.</summary>
    public static Element Create(HtmlCompositionPlan plan, HtmlPlannedElement item)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(item);
        string folder = Path.GetDirectoryName(plan.Path) ?? string.Empty;
        var element = new Element
        {
            Name = { Value = item.ElementName },
            Start = { Value = item.Start },
            Length = { Value = item.Length },
            ZIndex = { Value = item.Layer },
        };

        EngineObject content = CreateContent(plan, item, folder, out bool needsTie);
        element.AccentColor.Value = ElementAccentColorGenerator.GenerateColor(content.GetType().FullName ?? content.GetType().Name);
        element.AddObject(content);
        if (needsTie)
        {
            var tie = new HtmlClip
            {
                Source = { Value = HtmlSource.Open(plan.Path) },
                ClipId = { Value = item.ClipId },
                IsEnabled = { Value = false },
            };
            item.Layout?.KeepOn(tie);
            element.AddObject(tie);
        }

        return element;
    }

    // What the element of one planned item will show or play, without making it. The tie of a media element counts as well.
    public static FlowInputKind GetOutputKinds(HtmlCompositionPlan plan, HtmlPlannedElement item)
    {
        string folder = Path.GetDirectoryName(plan.Path) ?? string.Empty;
        bool isSound = item.Clip is { Source: { } src } clip
                       && (clip.Kind == HtmlClipKind.Audio || (clip.Kind == HtmlClipKind.Video && item.Role != HtmlElementRole.Clip))
                       && HtmlCompositionPlanner.ResolveLocalPath(folder, src) is not null;
        return isSound ? FlowInputKind.Sound | FlowInputKind.Drawable : FlowInputKind.Drawable;
    }

    private static EngineObject CreateContent(HtmlCompositionPlan plan, HtmlPlannedElement item, string folder, out bool needsTie)
    {
        needsTie = false;
        HtmlClipInfo? clip = item.Clip;
        string? media = clip?.Source is { } src ? HtmlCompositionPlanner.ResolveLocalPath(folder, src) : null;
        // An image is Beutl's own only where the browser has said where the page puts it: without that, it would be drawn in the middle of
        // the scene at the size of its file.
        if (clip is { Kind: HtmlClipKind.Image } && media is not null && item.Layout is { } layout)
        {
            needsTie = true;
            var image = new SourceImage { Source = { Value = ImageSource.Open(media) } };
            layout.ApplyTo(image);
            return image;
        }

        if (clip is { Kind: HtmlClipKind.Video } && media is not null && item.Role == HtmlElementRole.Clip)
        {
            needsTie = true;
            var video = new SourceVideo { Source = { Value = VideoSource.Open(media) } };
            if (clip.MediaStart is { } start && start > 0)
            {
                video.OffsetPosition.Value = MediaTime.FromSeconds(start);
            }

            if (clip.PlaybackRate is { } rate && rate > 0)
            {
                video.Speed.Value = (float)(rate * 100);
            }

            item.Layout?.ApplyTo(video);
            return video;
        }

        if (clip is { Kind: HtmlClipKind.Audio or HtmlClipKind.Video } && media is not null)
        {
            needsTie = true;
            var sound = new SourceSound { Source = { Value = SoundSource.Open(media) } };
            if (clip.MediaStart is { } start && start > 0)
            {
                sound.OffsetPosition.Value = MediaTime.FromSeconds(start);
            }

            if (clip.PlaybackRate is { } rate && rate > 0)
            {
                sound.Speed.Value = (float)(rate * 100);
            }

            if (clip.Volume is { } volume && volume >= 0)
            {
                sound.Gain.Value = (float)(volume * 100);
            }

            return sound;
        }

        // The page draws the page and the clips of it, an image that has no layout among them; a media clip whose file is not local stays
        // in the page, which cannot load it.
        var page = new HtmlClip
        {
            Source = { Value = HtmlSource.Open(plan.Path) },
            ClipId = { Value = item.ClipId },
        };
        if (plan.Composition.Width is { } width)
        {
            page.Width.Value = width;
            page.Sizing.Value = DrawableSizing.Custom;
        }

        if (plan.Composition.Height is { } height)
        {
            page.Height.Value = height;
            page.Sizing.Value = DrawableSizing.Custom;
        }

        // Each element that draws the page holds the values of the page's variables, which start at what the page declares.
        page.SyncVariables(plan.Variables, removeUndeclared: true);
        return page;
    }

    /// <summary>An element of a scene and what ties it to a composition.</summary>
    /// <param name="IsOfAnotherPiece">
    /// Whether it is the sound of a video that does not belong to the picture that follows the file. It is left alone, as a copy is.
    /// </param>
    internal sealed record TiedElement(Element Element, HtmlClip Tie, string ClipId, HtmlElementContent Content, bool IsOfAnotherPiece = false);
}

/// <summary>The elements that a composition's file asks for, made and not yet in a scene.</summary>
internal sealed record HtmlCompositionImport(
    HtmlCompositionPlan Plan,
    IReadOnlyList<Element> Elements,
    IReadOnlyList<ImmutableHashSet<Guid>> Groups);

internal static class HtmlCompositionImporter
{
    /// <summary>Reads the file and makes the elements it asks for.</summary>
    /// <param name="path">The HTML file of the composition.</param>
    /// <param name="mediaLength">Gives the length in seconds of a media file by its path; null when it cannot tell.</param>
    public static HtmlCompositionImport Prepare(string path, Func<string, double?>? mediaLength = null)
        => Prepare(path, new HtmlCompositionServices(mediaLength));

    /// <summary>
    /// Reads the file and makes the elements it asks for, with the images and the videos laid out as the page lays them out when the
    /// services can open the page in a browser.
    /// </summary>
    /// <param name="path">The HTML file of the composition.</param>
    /// <param name="services">What the editor can tell about the files and the browser.</param>
    /// <param name="cancellationToken">Cancels the wait for the browser.</param>
    public static HtmlCompositionImport Prepare(string path, HtmlCompositionServices services, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        string full = HtmlCompositionElements.Normalize(path);
        HtmlCompositionPlan plan = HtmlCompositionPlanner.PlanFile(full, services.MediaLength);
        plan = HtmlMediaLayouts.Apply(plan, services, cancellationToken);
        var elements = new List<Element>(plan.Elements.Count);
        var videos = new Dictionary<string, Element>(StringComparer.Ordinal);
        var groups = new List<ImmutableHashSet<Guid>>();
        foreach (HtmlPlannedElement item in plan.Elements)
        {
            Element element = HtmlCompositionElements.Create(plan, item);
            elements.Add(element);
            if (item.Clip is { Kind: HtmlClipKind.Video })
            {
                if (item.Role == HtmlElementRole.Clip)
                {
                    videos[item.ClipId] = element;
                }
                else if (item.Role == HtmlElementRole.Audio && videos.TryGetValue(item.ClipId, out Element? picture))
                {
                    // The picture and its sound move together, as the elements of an imported video do.
                    groups.Add(ImmutableHashSet.Create(picture.Id.Value, element.Id.Value));
                }
            }
        }

        return new HtmlCompositionImport(plan, elements, groups);
    }

    /// <summary>
    /// Puts the elements into <paramref name="scene"/> above what is there, at the times that the composition gives them: a composition
    /// is at the time of the scene, so nothing moves in time.
    /// </summary>
    /// <param name="assignUri">Gives an element the file it is saved to.</param>
    /// <param name="autoAdjustDuration">Whether the scene grows to hold the composition.</param>
    public static void Add(Scene scene, HtmlCompositionImport import, Func<Element, Uri> assignUri, bool autoAdjustDuration)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(import);
        ArgumentNullException.ThrowIfNull(assignUri);
        foreach (Element element in import.Elements)
        {
            element.Uri = assignUri(element);
        }

        ElementPlacementHelper.StackAboveScene(scene, scene.GetFirstFreeLayer(), import.Elements, keepsArrangement: false);
        foreach (Element element in import.Elements)
        {
            scene.AddChild(element, ElementOverlapHandling.Allow, autoAdjustDuration);
        }

        foreach (ImmutableHashSet<Guid> group in import.Groups)
        {
            scene.Groups.Add(group);
        }
    }
}
