using Beutl.ProjectSystem;

namespace Beutl.Editor.Html;

/// <summary>What the host of an <see cref="HtmlCompositionSync"/> gives it: a place to change the scene, and a way to say what happened.</summary>
internal interface IHtmlCompositionHost
{
    /// <summary>Runs <paramref name="action"/> where the scene may be read and changed, and returns when it has run.</summary>
    void Invoke(Action action);

    /// <summary>
    /// As <see cref="Invoke"/> for a change that is not the person's own, which waits until the edit they are making is over, and
    /// need not be done by the time this returns.
    /// </summary>
    void InvokeEdit(Action action);

    /// <summary>
    /// Runs <paramref name="read"/>, which is called from inside <see cref="InvokeEdit"/> and reads a file that somebody else has changed, as an
    /// edit of whoever that is.
    /// </summary>
    void ReadFileChange(Action read) => read();

    /// <summary>
    /// Runs <paramref name="action"/>, which is called from inside <see cref="Invoke"/> or <see cref="InvokeEdit"/>, as one step of
    /// the scene's history with the name, where there is a history.
    /// </summary>
    void Edit(Action action, string name);

    /// <summary>
    /// Records a change outside the scene so that undo and redo put it back and forward with the step that is being made, where there is
    /// a history. Nothing is run now. The callbacks keep no values of their own, so the operation retains none for the history's reader of
    /// references.
    /// </summary>
    void Record(Action apply, Action revert);

    /// <summary>The file that an element is saved to, or null when the scene has none to put it beside yet.</summary>
    Uri? GetElementUri(Element element);

    /// <summary>Whether a scene that is too short for what is added to it grows.</summary>
    bool AutoAdjustDuration { get; }

    /// <summary>The length of a media file in seconds, or null when it cannot be told.</summary>
    double? GetMediaLength(string path);

    /// <summary>
    /// What it takes to lay out the images and the videos that a reload adds as the page lays them out, which is a browser to ask and the
    /// size of their pictures; null for a host that has none, whose new images stay drawn by the page and whose new videos are drawn
    /// without that layout.
    /// </summary>
    HtmlCompositionServices? Services => null;

    /// <summary>Says that something happened that the person or the agent at the other end should know.</summary>
    void Report(HtmlCompositionReport report);
}

internal enum HtmlCompositionReportKind
{
    /// <summary>Clips left the file, and so did their elements; some of them had something of Beutl's own on them.</summary>
    ClipsRemoved,

    /// <summary>What the person did could not be written to the file.</summary>
    WriteFailed,

    /// <summary>The file is gone, so its clips are left as they are.</summary>
    FileMissing,

    /// <summary>The file could not be read.</summary>
    FileUnreadable,

    /// <summary>
    /// Clips were added whose images or videos are not drawn as the page draws them, or whose images are drawn by the page; the message
    /// says which.
    /// </summary>
    MediaLayout,

    /// <summary>Elements that are copies of the element of a clip (duplicated or pasted) stay as they are and do not follow the file.</summary>
    CopiedElements,

    /// <summary>File edits that must wait until their elements or layers are unlocked.</summary>
    LockedElements,

    /// <summary>Undo or redo has left the text of the file as it is, as somebody else has written it since.</summary>
    TextKept,
}

/// <summary>A clip that left its file, and what of Beutl's own was on its element.</summary>
internal sealed record HtmlRemovedClip(string ClipId, string Name, IReadOnlyList<string> Additions);

/// <summary>An element that is a copy of the element of a clip, which another element already stands for.</summary>
internal sealed record HtmlCopiedElement(string ClipId, string Name);

internal sealed record HtmlCompositionReport(
    string Path, HtmlCompositionReportKind Kind, IReadOnlyList<HtmlRemovedClip> Clips, string? Message = null);

/// <summary>What reading a composition again changed in a scene.</summary>
internal sealed record HtmlCompositionChanges(
    string Path,
    IReadOnlyList<string> Added,
    IReadOnlyList<string> Removed,
    IReadOnlyList<string> Updated,
    IReadOnlyList<HtmlRemovedClip> LostAdditions,
    IReadOnlyList<string> Notes)
{
    /// <summary>
    /// The elements that are copies of the element of a clip, which were found this time and not before: they are left as they are, not
    /// updated and not removed, and do not follow the file.
    /// </summary>
    public IReadOnlyList<HtmlCopiedElement> Copies { get; init; } = [];

    public static HtmlCompositionChanges None(string path) => new(path, [], [], [], [], []);

    public bool IsEmpty => Added.Count == 0 && Removed.Count == 0 && Updated.Count == 0;
}
