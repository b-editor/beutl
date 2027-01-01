namespace Beutl.Editor.Services;

/// <summary>
/// Clipboard format identifiers for Beutl payloads. Mirrors
/// <c>Beutl.Editor.Components.BeutlDataFormats</c> without the Avalonia
/// <c>DataFormat&lt;T&gt;</c> wrapper, so <c>Beutl.Editor</c> services stay
/// UI-free.
/// </summary>
public static class BeutlClipboardFormats
{
    public const string Element = "BeutlElementJson";

    public const string Elements = "BeutlElementsJson";

    /// <summary>
    /// The groups of the clips in <see cref="Elements"/> at the time of the copy, as lists of their IDs.
    /// </summary>
    public const string ElementGroups = "BeutlElementGroupsJson";

    public const string KeyFrame = nameof(Animation.KeyFrame);

    public const string KeyFrameAnimation = nameof(Animation.KeyFrameAnimation<object>);

    public const string KeyFrameSelection = "Beutl.KeyFrameSelection";

    /// <summary>Nodes of a graph with the connections between them, as a graph that holds nothing else.</summary>
    public const string GraphNodes = "Beutl.GraphNodes";

    public const string Files = "Files";

    public const string Bitmap = "Bitmap";

    /// <summary>
    /// Plain-text payload, mapped to the platform's native text slot so a Copy
    /// that exposes JSON also leaves a human-pasteable string for other apps.
    /// </summary>
    public const string Text = "text/plain";
}
