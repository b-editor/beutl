using Beutl.Graphics;
using Beutl.Html;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Rendering;

internal static class HtmlClipDiagnostics
{
    // That the headless host downloaded CEF while this render waited for it, said once; null when it did not.
    public static string? TakeInstallNote(DecoderRegistry? decoders)
        => decoders?.HtmlPages is CefHtmlPageProvider { InstallPolicy: { } policy }
            ? policy.TakeInstallSummary()
            : null;

    // The reasons the HTML clips of a scene that was just rendered could not draw their pages, one line each.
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
