using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using Beutl.AgentToolkit.Sessions;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Tools;

/// <summary>What get_started says about the project that is open: the scene, and the Elements it holds, one line each.</summary>
/// <param name="Scene">The scene's name.</param>
/// <param name="Size">The frame size, such as 1920x1080.</param>
/// <param name="Duration">The scene's length as a TimeSpan string.</param>
/// <param name="ElementCount">How many Elements the scene holds, listed or not.</param>
/// <param name="Elements">
/// Up to <see cref="GettingStartedGuide.MaxElements"/> Elements by start time, each as one line: name, the seconds it covers, its
/// row, what it holds and its Id. A scene that holds more is shown by a spread over the time its Elements start in.
/// </param>
/// <param name="OmittedElements">How many Elements the list leaves out.</param>
/// <param name="SceneInputs">The names of the scene's inputs, the values that its properties can be linked to.</param>
public sealed record ProjectOverview(
    string Scene,
    string Size,
    string Duration,
    int ElementCount,
    IReadOnlyList<string> Elements,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int OmittedElements = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? SceneInputs = null
);

// What get_started says about the ways of making visuals in Beutl, and the summary of the project that is open. The texts
// describe what each way is good at and how it works; none of them orders the ways or forbids one. QueryTools puts them
// together in the order that suits the project: for an empty one the HTML clip workflow comes first, and for one that
// holds Elements the summary of them and how to edit them come first.
internal static class GettingStartedGuide
{
    // The longest list of Elements get_started carries, so that a project of hundreds of Elements still answers in a size
    // that a client shows. read_document_summary and search_elements list the rest.
    internal const int MaxElements = 40;

    // Descriptions are constants, so they state the limit as text. A test holds it to MaxElements.
    internal const string MaxElementsText = "40";

    // A stretch of less than a flick, the unit of MediaTime, in seconds. Two Elements start together or at least a flick apart,
    // so below it a stretch admits every Element that does not start together with a listed one, and halving it again changes
    // nothing.
    private const double MinimumStretch = 1e-9;
    private const int MaxSceneInputs = 12;
    private const int MaxObjectsShown = 3;

    public const string Options =
        "Everything you place on the timeline is part of the Beutl project, whatever made it. You can write new visuals as HTML clips (HTML, CSS and JavaScript, seeked through the HyperFrames window.__hf.seek(t) contract), build them from Beutl elements, or use what the installed extensions offer, and mix them freely. HTML gives you the whole web platform for bespoke graphics; Beutl and its extensions bring ready-made features such as synthesized voices, lip-synced characters, 3D and audio effects. Elements already in the project can be edited where they are.";

    // How an HTML clip works, for an agent that has never met one.
    public static IReadOnlyList<string> HtmlClips { get; } =
    [
        "An HTML clip draws a page that you write in HTML, CSS and JavaScript. Add it as you add any media: an Element whose object is an HtmlClip with Source set to the page's absolute path, through apply_edit (get_schema(type: \"HtmlClip\") lists its properties, and get_examples(name: \"insert-html-clip\") shows the shape). The Element's Length is the clip's length.",
        "A Beutl project is what a person keeps editing after the export: they move, trim, restack and adjust Elements on the timeline. What a person can edit there is what is an Element. A page is one Element, so what it draws inside changes only when someone edits the HTML or its variables, and a scene that a page draws as one piece can be moved, trimmed and restacked only as a whole. A part that a person may want to change on its own, such as a title, a logo, a caption or a diagram, can be edited on the timeline when it is a clip of its own in a composition (below).",
        "The page follows the HyperFrames contract: window.__hf = { duration, seek(t) }. For each frame Beutl calls seek(t), with t in seconds from the start of the Element (for an Element that draws part of a composition, below, t is the time on the scene's timeline, the clock of data-start and of the Elements' Start), waits for what the call leaves pending (a returned promise, fonts, images, media that are seeking) and draws what the page then shows. What the page leaves empty is transparent, so an HTML clip composes with the other Elements like any picture. The page runs in Chromium (CEF) without network access and can read only files below its own folder, so keep its scripts, fonts and images beside it.",
        "To make values editable, declare them in data-composition-variables and use them with data-var-text, data-var-src, var(--id) or window.__hyperframes.getVariables(). The HtmlClip you add gets a variable for each: a property-panel row people edit or link to a scene input. Wording, colors, sizes, amounts and speeds with no variable have no row, and change only in the HTML.",
        "A file with several timed clips, written as HyperFrames compositions are (top-level elements with an id, data-start, data-duration and data-track-index), gives a person one Element per clip, each on the layer its data-track-index asks for, and Beutl writes a person's moves, trims, layer changes and variable values back into the HTML (data-start, data-duration, data-track-index, and a variable's default in data-composition-variables). It is placed as any other page is: add one Element whose HtmlClip has the file as Source (get_examples(name: \"insert-html-composition\") shows it), and when apply_edit returns the scene holds an Element for each clip, at the start and length the file gives and on the layer its data-track-index asks for, counted up from the layer of your Element, as when a person adds the file to the timeline; createdIds names them. Your Element is the page without its clips, which is its background and whatever is outside the clips. HtmlClip.ClipId names the clip an Element draws, at the scene's time. A clip you add to the file later gets its Element at the next reload_from_disk, which also reads the scene's saved files, so save first.",
        "render_still, render_storyboard and export_video draw HTML clips with the rest of the scene. A clip whose page cannot be drawn (a missing file, a browser that fails) is left empty, and the reason comes back among the render's warnings. A page without window.__hf (a script that fails before it defines it, for one) is drawn as it is at every time, and a seek(t) that throws leaves the page as the throw left it; the render reports neither. The first render that needs Chromium downloads it, which takes a moment and is said once.",
    ];

    // Editing what a project already holds.
    public static IReadOnlyList<string> ExistingElements { get; } =
    [
        "Elements already in the project can be edited where they are. apply_edit takes an Id-based merge patch: name an Element by its Id and give only the properties to change, such as {\"Elements\": [{\"Id\": \"<element id>\", \"Start\": 3.5}]} to start it at 3.5 seconds; unmentioned siblings stay as they are. The wording, color and timing of a title are properties of its Element and of the objects in it (get_schema(type: ...) names them, and search_elements(text: ...) finds a TextBlock by its words). A value that a scene input drives is changed at the input. An HtmlClip Element's timing is written to its HTML file as you edit it; the page's own text, colors and layout are in the HTML (or in the clip's Variables, where the page declares them), which you can edit like any file.",
    ];

    public const string ExtensionsPresent =
        "Installed extensions offer ready-made features as tools, such as synthesizing a voice or posing a lip-synced character: the extensions field of this answer lists each one with a line on what it can make and its tool names. A tool that makes media writes a standard file (WAV, WebVTT, PNG, WebM) and returns its path; apply_edit places the file in the scene, and an HTML clip's page can read it from beside the page, such as WebVTT cue timings for captions.";

    public const string NoProject =
        "This call has no project to summarize. With one open (in live MCP, with sceneId), this answer also lists the Elements it holds under project.";

    // The scene of the session, summarized; null when no scene is open or it cannot be read, which get_started leaves out
    // rather than fails on.
    public static ProjectOverview? Describe(IEditingSession? session)
    {
        if (session is null)
            return null;

        try
        {
            return session.ReadOnSession(() => session.Root is Scene scene ? Describe(scene) : null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    private static ProjectOverview Describe(Scene scene)
    {
        Element[] ordered = scene
            .Children.OrderBy(element => element.Start.Value.ToSeconds())
            .ThenBy(element => element.ZIndex.Value)
            .ThenBy(element => element.Id.Value)
            .ToArray();
        Element[] listed = Spread(ordered);
        string[] inputs = scene
            .Inputs.Select(input => input.Name.Value)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Take(MaxSceneInputs)
            .Select(name => Clip(name, 40))
            .ToArray();
        return new ProjectOverview(
            Clip(scene.Name.Value, 60),
            $"{scene.FrameSize.Value.Width}x{scene.FrameSize.Value.Height}",
            scene.Duration.Value.ToTimeSpan().ToString("c", CultureInfo.InvariantCulture),
            ordered.Length,
            listed.Select(DescribeElement).ToArray(),
            ordered.Length - listed.Length,
            inputs.Length == 0 ? null : inputs
        );
    }

    // The Elements the list shows, by start time. A scene of MaxElements or fewer shows all of them. A longer one gets a spread
    // over the time its Elements start in, so that the list reaches both ends of the timeline instead of its first stretch:
    // - An Element with few look-alikes (the same row and the same kinds of objects) goes first, the longest first among
    //   them. A title among captions or a logo among clips says more about the project than one more of a run, and it is what
    //   a request names, such as "the title at the end". Elements that tie in both go by Id, which is random, so the ones that
    //   a later pass adds are not all taken from the start of the timeline.
    // - An Element is listed when it starts at least a stretch from every Element listed so far, a stretch being the time the
    //   Elements start in divided by MaxElements - 1. No two listed Elements crowd each other, and every Element starts within
    //   a stretch of a listed one.
    // - Where that leaves the list short, as when many Elements start together, the stretch is halved and the Elements are
    //   gone through again, until the list is full.
    // `ordered` is by start time, then row, then Id, so the list comes out the same whatever the order of the scene.
    private static Element[] Spread(Element[] ordered)
    {
        if (ordered.Length <= MaxElements)
            return ordered;

        double[] starts = [.. ordered.Select(element => element.Start.Value.ToSeconds())];
        (int Row, string Objects)[] kinds =
        [
            .. ordered.Select(element =>
                (element.ZIndex.Value, string.Join('+', element.Objects.Select(obj => obj.GetType().Name)))
            ),
        ];
        Dictionary<(int Row, string Objects), int> likeness = kinds
            .GroupBy(kind => kind)
            .ToDictionary(group => group.Key, group => group.Count());
        int[] priority =
        [
            .. Enumerable
                .Range(0, ordered.Length)
                .OrderBy(i => likeness[kinds[i]])
                .ThenByDescending(i => ordered[i].Length.Value.ToSeconds())
                .ThenBy(i => ordered[i].Id.Value),
        ];

        var listed = new List<int>(MaxElements);
        var taken = new bool[ordered.Length];
        double stretch = (starts[^1] - starts[0]) / (MaxElements - 1);
        while (listed.Count < MaxElements)
        {
            foreach (int i in priority)
            {
                if (listed.Count == MaxElements)
                    break;

                if (!taken[i] && listed.All(j => Math.Abs(starts[i] - starts[j]) >= stretch))
                {
                    taken[i] = true;
                    listed.Add(i);
                }
            }

            // What is still left to list starts together with a listed Element.
            if (stretch < MinimumStretch)
                break;

            stretch /= 2;
        }

        foreach (int i in priority)
        {
            if (listed.Count == MaxElements)
                break;

            if (!taken[i])
                listed.Add(i);
        }

        listed.Sort();
        return [.. listed.Select(i => ordered[i])];
    }

    private static string DescribeElement(Element element)
    {
        string name = string.IsNullOrWhiteSpace(element.Name.Value) ? "(no name)" : Clip(element.Name.Value, 40);
        string span = $"{Seconds(element.Start.Value.ToSeconds())}-{Seconds(element.Range.End.ToSeconds())} s";
        return $"{name} | {span} | row {element.ZIndex.Value} | {DescribeObjects(element)} | Id {element.Id.Value}";
    }

    private static string DescribeObjects(Element element)
    {
        var parts = new List<string>();
        foreach (EngineObject obj in element.Objects)
        {
            if (parts.Count == MaxObjectsShown)
            {
                parts.Add("...");
                break;
            }

            parts.Add(DescribeObject(obj));
        }

        return parts.Count == 0 ? "(empty)" : string.Join(", ", parts);
    }

    private static string DescribeObject(EngineObject obj)
    {
        switch (obj)
        {
            case TextBlock block when block.Text.Value is { Length: > 0 } text:
                return $"TextBlock \"{Clip(text, 30)}\"";
            case HtmlClip clip:
                string file =
                    clip.Source.Value is { HasUri: true } source && source.Uri.IsFile
                        ? Path.GetFileName(source.Uri.LocalPath)
                        : string.Empty;
                string clipId = clip.ClipId.Value switch
                {
                    null => string.Empty,
                    { Length: 0 } => " (the page without its clips)",
                    { } id => "#" + id,
                };
                return $"HtmlClip {file}{clipId}".TrimEnd();
            default:
                return obj.GetType().Name;
        }
    }

    private static string Seconds(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    // One line of at most length characters: line breaks and runs of spaces become one space.
    private static string Clip(string? text, int length)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var builder = new StringBuilder(Math.Min(text.Length, length + 3));
        bool space = false;
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                space = builder.Length > 0;
                continue;
            }

            // The space before a word counts, so the cut never leaves one before the "...".
            if (builder.Length + (space ? 1 : 0) >= length)
                return builder.Append("...").ToString();

            if (space)
            {
                builder.Append(' ');
                space = false;
            }

            builder.Append(c);
        }

        return builder.ToString();
    }
}
