using Avalonia.Media;
using Avalonia.Media.Immutable;
using Beutl.Agents;
using Beutl.Controls;
using Beutl.Editor.Components.VersionControlTab.ViewModels;
using Beutl.Editor.VersionControl.Changes;
using PixelSize = Beutl.Media.PixelSize;

namespace Beutl.Editor.Components.AgentTab.ViewModels;

// A row of what a turn changed: a scene, where it is not only that of the tab, an element, or a change under it. A click goes
// to the place that the target names.
internal abstract class AgentTurnChangeRow(VersionChangeTarget? target, Action<VersionChangeTarget> open)
{
    public bool HasTarget => target is not null;

    public void Open()
    {
        if (target is not null)
            open(target);
    }

    public static IReadOnlyList<AgentTurnChangeRow> Create(
        IReadOnlyList<AgentTurnSceneEdits>? scenes,
        string? ownScene,
        Action<VersionChangeTarget> open
    )
    {
        var rows = new List<AgentTurnChangeRow>();
        SceneChanges[] changed =
        [
            .. (scenes ?? [])
                .Select(AgentTurnChanges.FromRecord)
                .OfType<SceneChanges>()
                .Where(scene => scene.SceneItems.Count + scene.Elements.Count > 0),
        ];
        foreach (SceneChanges scene in changed)
        {
            if (changed.Length > 1 || scene.SceneName != ownScene)
                rows.Add(new AgentChangedSceneRow(scene.SceneName, open));
            if (scene.SceneItems.Count > 0)
            {
                rows.Add(new AgentChangedElementRow(Strings.VersionChange_SceneSection, open));
                rows.AddRange(
                    scene.SceneItems.Select(item => new AgentChangeRow(new(scene.ScenePath, null, item), item, open))
                );
            }
            foreach (ElementChanges element in scene.Elements)
            {
                rows.Add(new AgentChangedElementRow(new(scene.ScenePath, element, null), element, open));
                // That the element came or went stands beside its name.
                rows.AddRange(
                    element
                        .Items.Where(item =>
                            item.Kind is not (ProjectChangeKind.ElementAdded or ProjectChangeKind.ElementRemoved)
                        )
                        .Select(item => new AgentChangeRow(new(scene.ScenePath, element, item), item, open))
                );
            }
        }
        return rows;
    }
}

internal sealed class AgentChangedSceneRow(string name, Action<VersionChangeTarget> open)
    : AgentTurnChangeRow(null, open)
{
    public string Name { get; } = name;
}

internal sealed class AgentChangedElementRow : AgentTurnChangeRow
{
    // What stands for the scene itself.
    public AgentChangedElementRow(string name, Action<VersionChangeTarget> open)
        : base(null, open) => Name = name;

    public AgentChangedElementRow(VersionChangeTarget target, ElementChanges element, Action<VersionChangeTarget> open)
        : base(target, open)
    {
        Name = element.Name;
        Span =
            $"{AgentReviewNoteItem.FormatTime(element.Start.ToSeconds())}–"
            + AgentReviewNoteItem.FormatTime((element.Start + element.Length).ToSeconds());
        IsAdded = element.Status == ElementChangeStatus.Added;
        IsRemoved = element.Status == ElementChangeStatus.Removed;
    }

    public string Name { get; }
    public string? Span { get; }
    public bool IsAdded { get; }
    public bool IsRemoved { get; }
    public bool HasBadge => IsAdded || IsRemoved;
    public string? Badge =>
        IsAdded ? Strings.VersionChange_Added
        : IsRemoved ? Strings.VersionChange_Removed
        : null;
}

internal sealed class AgentChangeRow : AgentTurnChangeRow
{
    public AgentChangeRow(VersionChangeTarget target, ProjectChange change, Action<VersionChangeTarget> open)
        : base(target, open)
    {
        Count = change.Count;
        Label = change.Path;
        if (
            change.Kind
                is ProjectChangeKind.PropertyChanged
                    or ProjectChangeKind.ElementSettingChanged
                    or ProjectChangeKind.SceneSettingChanged
            && Label is not null
            && Count == 1
        )
        {
            // What it is called and its values say all.
        }
        else
        {
            Title = Count > 1 ? $"{change.Title} ×{Count.ToString(CultureInfo.CurrentCulture)}" : change.Title;
            if (Label is not null)
            {
                // Such as "Size" beside "Added an animation to Size".
                int last = Label.LastIndexOf(ElementChangeClassifier.PathSeparator, StringComparison.Ordinal);
                if (
                    change.Title.Contains(
                        last < 0 ? Label : Label[(last + ElementChangeClassifier.PathSeparator.Length)..],
                        StringComparison.Ordinal
                    )
                )
                    Label = last < 0 ? null : Label[..last];
            }
        }
        // The last two names tell a property from the others of its element, and leave room for the values.
        if (Label?.Split(ElementChangeClassifier.PathSeparator) is { Length: > 2 } names)
            Label = string.Join(ElementChangeClassifier.PathSeparator, names[^2..]);
        (OldText, OldSwatch) = Describe(change.OldValue);
        (NewText, NewSwatch) = Describe(change.NewValue);
    }

    public int Count { get; }

    // Which property it is, or whose.
    public string? Label { get; }

    // What was done to it, where that is not to give it another value.
    public string? Title { get; }
    public string? OldText { get; }
    public IBrush? OldSwatch { get; }
    public string? NewText { get; }
    public IBrush? NewSwatch { get; }
    public bool HasArrow => OldText is not null && NewText is not null;
    public string Description =>
        string.Join(" ", new[] { Label, Title, OldText, HasArrow ? "→" : null, NewText }.OfType<string>());

    private static (string? Text, IBrush? Swatch) Describe(ProjectChangeValue? value) =>
        value is null
            ? default
            : (
                value.Time is { } time
                    ? AgentReviewNoteItem.FormatTime(time.ToSeconds())
                    : value.Text.ReplaceLineEndings(" "),
                value.Color is { } color ? new ImmutableSolidColorBrush(color.ToAvaColor()) : null
            );
}

// The frame that shows best what a turn changed, before and after it.
internal sealed class AgentTurnPictures(PixelSize size) : IDisposable
{
    public AgentTurnPicture Before { get; } = new(size, AgentStrings.SurfaceCompareBefore);
    public AgentTurnPicture After { get; } = new(size, AgentStrings.SurfaceCompareAfter);
    public IReadOnlyList<AgentTurnPicture> Both => [Before, After];

    public void Show(AgentTurnFrames frames)
    {
        Before.Show(frames.Before, Before.Label);
        After.Show(frames.After, $"{After.Label} · {AgentReviewNoteItem.FormatTime(frames.Seconds)}");
    }

    public void Dispose()
    {
        Before.Dispose();
        After.Dispose();
    }
}

// Until it is drawn, a box in the shape of the frame keeps its place.
internal sealed class AgentTurnPicture(PixelSize size, string label) : AgentBindable, IDisposable
{
    public double FrameWidth => size.Width;
    public double FrameHeight => size.Height;
    public string Label
    {
        get;
        private set => Set(ref field, value);
    } = label;
    public AgentImagePreview? Preview
    {
        get;
        private set
        {
            if (Set(ref field, value))
                Notify(nameof(IsDrawn));
        }
    }
    public bool IsDrawn => Preview is not null;

    public void Show(byte[] data, string shownLabel)
    {
        Label = shownLabel;
        Preview = AgentImagePreview.FromData(data, shownLabel);
    }

    public void Dispose()
    {
        var preview = Preview;
        // The view lets go of it first.
        Preview = null;
        preview?.Dispose();
    }
}
