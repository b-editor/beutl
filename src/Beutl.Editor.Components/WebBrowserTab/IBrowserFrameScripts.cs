namespace Beutl.Editor.Components.WebBrowserTab;

/// <summary>A frame as the engine knows it, whatever its page says of itself.</summary>
/// <param name="Id">A number no other frame gets, in any tab. The engine can hand out one frame under several.</param>
/// <param name="RunScriptAsync">
/// Runs a script in the document the frame shows and returns what it evaluated to. A frame that is no longer there returns
/// null, fails or never answers.
/// </param>
internal sealed record BrowserFrameScript(int Id, Func<string, Task<string?>> RunScriptAsync)
{
    private static int s_lastId;

    internal static int NextId() => Interlocked.Increment(ref s_lastId);
}

/// <summary>
/// The frames of the page in a web view, whatever site they are from. A page cannot reach into a frame of another site,
/// so each is asked by the engine itself and never through the page around it, which could listen in.
/// </summary>
internal interface IBrowserFrameScripts
{
    /// <summary>The frames, the newest last.</summary>
    IReadOnlyList<BrowserFrameScript> Frames { get; }
}
