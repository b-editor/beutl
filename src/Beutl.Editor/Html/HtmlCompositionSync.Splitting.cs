using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Html;

/// <summary>What an element that an agent added was made into, when the page it holds is a composition.</summary>
/// <param name="Page">The element that was added, which is the page of the composition from now on.</param>
/// <param name="Path">The file of the composition.</param>
/// <param name="Clips">
/// The elements made for the clips of the file, in the order of the file; empty when the page stays one element.
/// </param>
/// <param name="Notes">What the file says of how it was read, and why a page stays one element.</param>
internal sealed record HtmlCompositionSplit(Element Page, string Path, IReadOnlyList<Element> Clips, IReadOnlyList<string> Notes);

/// <summary>Where the element that is made for a clip is put: its layer, and the time it plays.</summary>
/// <param name="ClipId">The <c>id</c> of the clip.</param>
/// <param name="Name">The name of the element.</param>
/// <param name="Layer">The layer, counted from the layer of the page element.</param>
/// <param name="Range">The time it plays, which is the time the composition gives the clip.</param>
internal readonly record struct HtmlSplitPlacement(string ClipId, string Name, int Layer, TimeRange Range);

/// <summary>Where the elements that a split would make are put, before any of them is made.</summary>
/// <param name="Path">The file of the composition.</param>
/// <param name="Placements">One for each element that would be made; empty when the page would stay one element.</param>
internal sealed record HtmlSplitPlan(string Path, IReadOnlyList<HtmlSplitPlacement> Placements);

// An element that an agent adds and that holds a composition gets the elements of its clips at once, as a person's add of the file does.
internal sealed partial class HtmlCompositionSync
{
    /// <summary>
    /// Makes what a person gets by adding a composition's file to the timeline out of an element that an agent has just added. An element
    /// that holds a page with timed clips and no clip id becomes the page of the composition (its clip id is empty), and gets an element
    /// for each clip: at the start and the length that the file gives, and on the layer that its track asks for, counted from the layer of
    /// the page element.
    /// </summary>
    /// <returns>
    /// What the element was made into; null when it holds no such page. A page whose file is placed in the scene already stays one
    /// element, which the notes of the result say, as a scene holds one placement of a file.
    /// </returns>
    /// <remarks>
    /// <para>
    /// Run it inside the step of history that added the element, where the scene may be changed: the elements of the clips are part of
    /// that step, so undo takes them away with the page and redo brings them back. The clip id and the size that the composition gives
    /// its page are not a step of their own, so redo brings back the page as it is now.
    /// </para>
    /// <para>
    /// No browser is asked where the page puts its images and its videos, which could keep the editor waiting: an image stays drawn by
    /// the page, which draws it as it is, and a video is Beutl's own element without that layout. The notes say so.
    /// </para>
    /// </remarks>
    public HtmlCompositionSplit? SplitAddedPage(Element element)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(element);
        if (FindSplit(element) is not { } found)
        {
            return null;
        }

        (HtmlClip page, string path, string text, HtmlCompositionPlan plan) = found;
        if (HtmlCompositionElements.Find(_scene, path).Count > 0)
        {
            return new HtmlCompositionSplit(
                element,
                path,
                [],
                [$"The composition '{Path.GetFileName(path)}' is placed in the scene already, and a scene holds one placement of a file, so this element stays one page."]);
        }

        string[] declared = [.. page.Variables.Select(variable => variable.Name.Value)];
        // The page is the element as it was added, and is not changed after: what makes it the page of a composition is not a step of its
        // own, as it is not in an element that a person adds.
        using (HistoryReplay.Enter())
        {
            page.ClipId.Value = string.Empty;
            if (plan.Composition.Width is { } width && IsPlain(page.Width) && page.Width.Value == 0)
            {
                page.Width.Value = width;
            }

            if (plan.Composition.Height is { } height && IsPlain(page.Height) && page.Height.Value == 0)
            {
                page.Height.Value = height;
            }
        }

        // The element holds the clip that ties it to its file now, which follows the file from here on.
        Untrack(element);
        Track(element);
        Placement placement;
        lock (_gate)
        {
            placement = _placements[path];
        }

        // The first reading of the file makes the elements of the clips, as a step of the history that is running.
        HtmlCompositionPlan laid = WithoutMediaLayout(plan);
        lock (_gate)
        {
            placement.Prepared = (text, laid);
        }

        if (!TryReadText(placement, out string current))
        {
            throw new IOException($"The composition '{path}' could not be read.");
        }

        HtmlCompositionChanges changes = ApplyText(placement, current);
        placement.LastText = current;
        List<HtmlCompositionElements.TiedElement> clips =
            [.. HtmlCompositionElements.Find(_scene, path).Where(tied => !ReferenceEquals(tied.Element, element))];

        // The elements of one page show the same values: what the agent set on the page is what each clip is drawn with.
        GiveVariablesToClips(page, clips);

        // The variables of the elements of a composition are the ones its file declares, which the reading of the file has seen to.
        IEnumerable<string> notes =
        [
            .. changes.Notes,
            .. declared
                .Except(page.Variables.Select(variable => variable.Name.Value), StringComparer.Ordinal)
                .Select(name => $"The variable '{name}' was taken off the page: '{Path.GetFileName(path)}' does not declare it, with that type, in data-composition-variables."),
        ];
        return new HtmlCompositionSplit(element, path, [.. clips.Select(tied => tied.Element)], [.. notes]);
    }

    /// <summary>
    /// Where the elements that <see cref="SplitAddedPage"/> would make for the clips of <paramref name="element"/> would be, which
    /// changes nothing: for whoever has to say whether they may be put there before the element is added. The element need not be
    /// in the scene; the scene is only asked whether the file is placed in it already. Null when <paramref name="element"/> holds no
    /// page of a composition.
    /// </summary>
    public HtmlSplitPlan? PlanSplit(Element element)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(element);
        if (FindSplit(element) is not { } found)
        {
            return null;
        }

        if (HtmlCompositionElements.Find(_scene, found.Path).Count > 0)
        {
            return new HtmlSplitPlan(found.Path, []);
        }

        int pageLayer = element.ZIndex.Value;
        return new HtmlSplitPlan(
            found.Path,
            [
                .. found.Plan.Elements
                    .Where(item => item.Role != HtmlElementRole.Page)
                    .Select(item => new HtmlSplitPlacement(
                        item.ClipId,
                        item.Role == HtmlElementRole.Audio ? item.Name + " (audio)" : item.Name,
                        pageLayer + item.Layer,
                        new TimeRange(item.Start, item.Length))),
            ]);
    }

    // The page that an element holds when it is one of a composition, with its file and the plan of it; null when it holds none.
    private (HtmlClip Page, string Path, string Text, HtmlCompositionPlan Plan)? FindSplit(Element element)
    {
        if (!_started || HtmlCompositionElements.FindTie(element) is not null)
        {
            return null;
        }

        HtmlClip? page = element.Objects.OfType<HtmlClip>().FirstOrDefault(
            clip => clip.IsEnabled.Value && clip.ClipId.Value is null
                    && HtmlCompositionElements.GetPath(clip) is { } candidate && HtmlCompositionFiles.IsHtml(candidate));
        if (page is null || HtmlCompositionElements.GetPath(page) is not { } path || ReadComposition(path) is not { } read)
        {
            return null;
        }

        return (page, path, read.Text, read.Plan);
    }

    // Each clip is drawn with what the page was drawn with before it was split: the value of each variable, and the animation or the
    // expression that drives it, as a copy of its own (a variable is not shared by two elements). What a person does to a variable
    // afterwards is the sync's rule: a plain value is written to the file and given to the others.
    private void GiveVariablesToClips(HtmlClip page, List<HtmlCompositionElements.TiedElement> clips)
    {
        Interlocked.Increment(ref _suppressed);
        using IDisposable unrecorded = HistoryReplay.Enter();
        try
        {
            foreach (HtmlClip target in clips.SelectMany(tied => tied.Element.Objects.OfType<HtmlClip>()).Where(clip => clip.IsEnabled.Value))
            {
                for (int index = 0; index < target.Variables.Count; index++)
                {
                    HtmlVariable own = target.Variables[index];
                    if (page.Variables.FirstOrDefault(variable => variable.Name.Value == own.Name.Value && variable.GetType() == own.GetType()) is not { } source)
                    {
                        continue;
                    }

                    ObjectRegenerator.Regenerate(source, source.GetType(), out ICoreSerializable copy);
                    target.Variables.RemoveAt(index);
                    target.Variables.Insert(index, (HtmlVariable)copy);
                }
            }
        }
        finally
        {
            Interlocked.Decrement(ref _suppressed);
        }
    }

    // The text of a composition's file and its plan; null when the file has no timed clips or cannot be read.
    private (string Text, HtmlCompositionPlan Plan)? ReadComposition(string path)
    {
        try
        {
            if (new FileInfo(path) is not { Exists: true, Length: <= HtmlCompositionPlanner.MaxFileBytes })
            {
                return null;
            }

            (string text, _) = Decode(File.ReadAllBytes(path));
            HtmlCompositionPlan plan = HtmlCompositionPlanner.Plan(path, text, GetMediaLength);
            return plan.Composition.Clips.Count > 0 ? (text, plan) : null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A page that cannot be read or taken apart is added as one element, and does not fail the edit that adds it.
            s_logger.LogWarning(ex, "The page {Path} could not be read as a composition, so it stays one element.", path);
            return null;
        }
    }

    // Where the page puts its images and its videos is not asked of a browser here, so an image stays drawn by the page, which draws it
    // as it is, and a video is drawn without the layout the page gives it.
    private static HtmlCompositionPlan WithoutMediaLayout(HtmlCompositionPlan plan)
    {
        string folder = Path.GetDirectoryName(plan.Path) ?? string.Empty;
        var notes = new List<string>();
        var elements = new List<HtmlPlannedElement>(plan.Elements.Count);
        foreach (HtmlPlannedElement item in plan.Elements)
        {
            if (item is { Role: HtmlElementRole.Clip, Clip: { Kind: HtmlClipKind.Image or HtmlClipKind.Video, Source: { } source } clip }
                && HtmlCompositionPlanner.ResolveLocalPath(folder, source) is not null)
            {
                if (clip.Kind == HtmlClipKind.Image)
                {
                    notes.Add($"The image '{item.ClipId}' stays drawn by the page: the page was not asked where it puts it.");
                    elements.Add(item with { KeepInPage = true });
                    continue;
                }

                notes.Add($"The video '{item.ClipId}' is drawn by Beutl without what the page does to it: the page was not asked where it puts it.");
            }

            elements.Add(item);
        }

        return notes.Count == 0 ? plan : plan with { Elements = elements, Notes = [.. plan.Notes, .. notes], LayoutNotes = notes };
    }
}
