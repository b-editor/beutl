using System.Text.RegularExpressions;
using Beutl.Graphics;
using Beutl.Html;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Rendering;

internal static partial class HtmlClipDiagnostics
{
    // The most characters of what a page reported that a line of a result keeps. The worker keeps an entry to 500 and says so, and a
    // result is read by someone who has no use for more.
    internal const int MaxPageTextLength = 600;

    // That CEF was downloaded while this render waited for it (by the page it drew in the headless host, or before it drew in the editor), said once; null when it was not.
    public static string? TakeInstallNote(DecoderRegistry? decoders)
        => decoders?.HtmlPages is CefHtmlPageProvider { InstallPolicy: { } policy }
            ? policy.TakeInstallSummary()
            : null;

    // Forgets what the HTML clips of a scene reported before, which a render does before its first frame. A clip that is drawn says
    // why it could not draw its page, or what its page reported, but a clip that is not drawn (it is disabled, or the render is outside
    // its element) says nothing and keeps what it said last, so the render after that would report what is not its own.
    public static void ForgetRenderReports(Scene scene)
    {
        try
        {
            foreach (HtmlClip clip in ListClips(scene))
            {
                clip.ReportRenderError(null);
                clip.ReportRenderWarnings([]);
            }
        }
        catch (Exception)
        {
            // As in CollectRenderReports: a render must not fail on this.
        }
    }

    // The HTML clips a render of a scene nothing edits reads reports from; a walk that throws keeps the clips before it.
    public static IReadOnlyList<HtmlClip> ListClips(Scene scene)
    {
        var clips = new List<HtmlClip>();
        try
        {
            foreach (object item in ChildObjects.Walk(scene))
            {
                if (item is HtmlClip clip)
                {
                    clips.Add(clip);
                }
            }
        }
        catch (Exception)
        {
        }

        return clips;
    }

    public static IReadOnlyList<string> CollectRenderReports(Scene scene)
        => CollectRenderReports(ListClips(scene));

    // What the HTML clips of a scene that was just rendered have to say, one line each. Only the clips that the render drew have
    // anything, if the render began with ForgetRenderReports.
    //
    // A clip that could not draw its page says why. A clip that drew it says what the page reported while the browser drew the frame
    // (a script that threw, an error written to the console, a request that was refused), which is the page's and not the clip's: the
    // clips that show one page see the same, and each report of the page is a line of its own, once, however many clips there are.
    public static IReadOnlyList<string> CollectRenderReports(IReadOnlyList<HtmlClip> clips)
    {
        var reports = new List<string>();
        var pageReports = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (HtmlClip clip in clips)
            {
                if (clip.RenderError is { } error)
                {
                    reports.Add($"HTML clip {clip.Id.Value} could not draw its page: {error}");
                }

                IReadOnlyList<string> warnings = clip.RenderWarnings;
                if (warnings.Count == 0)
                {
                    continue;
                }

                string page = DescribePage(clip);
                foreach (string warning in warnings)
                {
                    string line = $"HTML page '{page}' reported: {OneLine(warning)}";
                    if (pageReports.Add(line))
                    {
                        reports.Add(line);
                    }
                }
            }
        }
        catch (Exception)
        {
            // The warnings are an aid; a render that drew must not fail on reading them.
        }

        return reports;
    }

    // What the page wrote is its own and not Beutl's: a line of the list, however many lines it spread over, and not a longer one than a
    // line may be, with what was left out said. The text is the page's to write, so nothing of it is taken for more than a line.
    private static string OneLine(string text)
    {
        string line = LineBreaks().Replace(text.Trim(), " | ");
        if (line.Length <= MaxPageTextLength)
        {
            return line;
        }

        // Not in the middle of a surrogate pair.
        int length = char.IsHighSurrogate(line[MaxPageTextLength - 1]) ? MaxPageTextLength - 1 : MaxPageTextLength;
        return string.Concat(line.AsSpan(0, length), "... (shortened)");
    }

    [GeneratedRegex(@"\s*[\r\n]+\s*")]
    private static partial Regex LineBreaks();

    // The file the clip draws, which is what tells pages apart for whoever has the scene: the same file is one page, whatever size or
    // clips of it are drawn.
    private static string DescribePage(HtmlClip clip)
        => clip.Source.Value is { HasUri: true } source
            ? source.Uri.IsFile ? source.Uri.LocalPath : source.Uri.ToString()
            : "(no file)";
}
