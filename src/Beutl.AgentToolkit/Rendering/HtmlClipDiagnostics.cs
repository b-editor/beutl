using Beutl.Graphics;
using Beutl.Html;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Rendering;

internal static class HtmlClipDiagnostics
{
    // That CEF was downloaded while this render waited for it (by the page it drew in the headless host, or before it drew in the editor), said once; null when it was not.
    public static string? TakeInstallNote(DecoderRegistry? decoders)
        => decoders?.HtmlPages is CefHtmlPageProvider { InstallPolicy: { } policy }
            ? policy.TakeInstallSummary()
            : null;

    // Forgets what the HTML clips of a scene reported before, which a render does before its first frame. A clip that is drawn says
    // why it could not draw its page, or that it did, but a clip that is not drawn (it is disabled, or the render is outside its
    // element) says nothing and keeps what it said last, so the render after that would report a failure that is not its own.
    public static void ForgetRenderFailures(Scene scene)
    {
        try
        {
            foreach (object item in ChildObjects.Walk(scene))
            {
                if (item is HtmlClip clip)
                {
                    clip.ReportRenderError(null);
                }
            }
        }
        catch (Exception)
        {
            // As in CollectRenderFailures: a render must not fail on this.
        }
    }

    // The reasons the HTML clips of a scene that was just rendered could not draw their pages, one line each. Only the clips that
    // the render drew have one, if the render began with ForgetRenderFailures.
    public static IReadOnlyList<string> CollectRenderFailures(Scene scene)
    {
        var failures = new List<string>();
        try
        {
            foreach (object item in ChildObjects.Walk(scene))
            {
                if (item is HtmlClip { RenderError: { } error } clip)
                {
                    failures.Add($"HTML clip {clip.Id.Value} could not draw its page: {error}");
                }
            }
        }
        catch (Exception)
        {
            // The warnings are an aid; a render that drew must not fail on reading them.
        }

        return failures;
    }
}
