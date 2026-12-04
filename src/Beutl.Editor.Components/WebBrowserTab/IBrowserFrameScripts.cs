namespace Beutl.Editor.Components.WebBrowserTab;

/// <summary>
/// The frames of the page in a web view, whatever site they are from. A page cannot reach into a frame of another site,
/// so each is asked by the engine itself and never through the page around it, which could listen in.
/// </summary>
internal interface IBrowserFrameScripts
{
    /// <summary>
    /// Runs a script in one frame each and returns what it evaluated to. A frame that is no longer there returns null,
    /// fails or never answers, and one frame can be listed more than once.
    /// </summary>
    IReadOnlyList<Func<string, Task<string?>>> Frames { get; }
}
