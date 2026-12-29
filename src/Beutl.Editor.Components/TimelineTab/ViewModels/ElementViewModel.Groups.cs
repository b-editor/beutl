using Avalonia;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Media;
using Beutl.ProjectSystem;
using Reactive.Bindings;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Editor.Components.TimelineTab.ViewModels;

public sealed partial class ElementViewModel
{
    // What the timeline shows of the groups on this element. It sets these after every change of the groups, and during a drag
    // as the drag would leave them.
    internal ReactivePropertySlim<GroupBoxLayout?> Group { get; } = new();

    internal ReactivePropertySlim<(double Start, double End)[]> TimeOutsideGroup { get; } = new([]);

    // Set while a drag would put something into this group or take it out.
    internal ReactivePropertySlim<bool> IsGroupHighlighted { get; } = new();

    internal ReactivePropertySlim<Icon?> GroupIcon { get; } = new();

    internal ReadOnlyReactivePropertySlim<bool> IsGroup { get; private set; } = null!;

    // The row that an empty group has to drop on says what to do in place of the mark. The tooltip has the details.
    internal ReadOnlyReactivePropertySlim<bool> ShowsFlowInputWarning { get; private set; } = null!;

    // The name stands on a plate of the element's color where the hatching of the part before the group would run through it.
    internal ReadOnlyReactivePropertySlim<bool> IsNameOnHatching { get; private set; } = null!;

    // What the bar shows while this group is folded.
    internal ReactivePropertySlim<FoldedGroup?> Fold { get; } = new();

    // Where the element shows beside the bar of the folded group it is in.
    internal ReactivePropertySlim<FoldedTail?> Tail { get; } = new();

    // Whether the element shows nowhere but in the bar of a folded group.
    internal ReactivePropertySlim<bool> IsFoldedAway { get; } = new();

    // How far the element still is from its place while its group folds or opens.
    internal ReactivePropertySlim<double> FoldOffset { get; } = new();

    // A drag shows the whole element.
    internal ReactivePropertySlim<bool> IsDragged { get; } = new();

    internal ReadOnlyReactivePropertySlim<FoldedTail?> ShownTail { get; private set; } = null!;

    internal ReadOnlyReactivePropertySlim<bool> IsTail { get; private set; } = null!;

    internal ReadOnlyReactivePropertySlim<bool> IsFolded { get; private set; } = null!;

    internal ReadOnlyReactivePropertySlim<(double Start, double End)[]> HatchedParts { get; private set; } = null!;

    internal ReadOnlyReactivePropertySlim<string?> HatchingToolTip { get; private set; } = null!;

    // The height of the element's view: its row, with the lines below it for the bar of a folded group.
    internal ReadOnlyReactivePropertySlim<double> ViewHeight { get; private set; } = null!;

    // The name and the marks before it keep the place they have on a row that is no higher, and so do those of the keyframes.
    internal ReadOnlyReactivePropertySlim<Thickness> ContentMargin { get; private set; } = null!;

    internal ReadOnlyReactivePropertySlim<Thickness> KeyFrameMarksMargin { get; private set; } = null!;

    internal ReadOnlyReactivePropertySlim<Thickness> AnalysisLineMargin { get; private set; } = null!;

    internal ReadOnlyReactivePropertySlim<Thickness> PickMarksMargin { get; private set; } = null!;

    // What the element is called where there is no box to type a name in.
    internal string Label => ElementKind.GetLabel(Model);

    private void InitializeGroupDisplay()
    {
        ShownTail = Tail.CombineLatest(IsDragged, (tail, dragged) => dragged ? null : tail)
            .ToReadOnlyReactivePropertySlim().DisposeWith(_disposables);
        IsTail = ShownTail.Select(tail => tail is not null).ToReadOnlyReactivePropertySlim().DisposeWith(_disposables);
        IsFolded = Fold.Select(fold => fold is not null).ToReadOnlyReactivePropertySlim().DisposeWith(_disposables);
        HatchedParts = TimeOutsideGroup.CombineLatest(ShownTail, (parts, tail) => tail?.Parts ?? parts)
            .ToReadOnlyReactivePropertySlim([]).DisposeWith(_disposables);
        HatchingToolTip = ShownTail.CombineLatest(Model.Name.GetObservable(), (tail, _) => tail is null ? Strings.Group_TimeOutside : DescribeTail(tail))
            .ToReadOnlyReactivePropertySlim().DisposeWith(_disposables);
        ViewHeight = Timeline.LayerRowHeight.CombineLatest(Fold, ShownTail, GetHeight)
            .ToReadOnlyReactivePropertySlim().DisposeWith(_disposables);
        ContentMargin = Group.CombineLatest(Fold, Timeline.LayerRowHeight, (group, fold, row) =>
                new Thickness(group is null ? 0 : FoldButtonWidth, fold is null ? 0 : (row - 2 - ContentHeight) / 2, 0, 0))
            .ToReadOnlyReactivePropertySlim().DisposeWith(_disposables);
        // The marks move up while the line of the analysis of backgrounds is under them.
        KeyFrameMarksMargin = Fold.CombineLatest(AnalyzedParts, (fold, analyzed) => new Thickness(
                -1, 0, -1, (fold is null ? 0 : GetFoldedHeight(fold)) + (analyzed is null ? 0 : Views.ElementAnalysisLine.LineHeight)))
            .ToReadOnlyReactivePropertySlim().DisposeWith(_disposables);
        AnalysisLineMargin = Fold.Select(fold => new Thickness(0, 0, 0, fold is null ? 0 : GetFoldedHeight(fold)))
            .ToReadOnlyReactivePropertySlim().DisposeWith(_disposables);
        // Above the line of the analysis, whether or not it is there, so that they do not move when it goes. Where the element has
        // marks of keyframes, they stand above those.
        PickMarksMargin = Fold.CombineLatest(KeyFrameMarkTimes, KeyFrameRepeatTimes, (fold, keys, repeats) => new Thickness(
                -1, 0, -1, (fold is null ? 0 : GetFoldedHeight(fold)) + Views.ElementAnalysisLine.LineHeight
                    + (keys.Count > 0 || repeats.Count > 0 ? Views.ElementKeyFrameMarks.MarkSize : 0)))
            .ToReadOnlyReactivePropertySlim().DisposeWith(_disposables);
        Fold.DisposeWith(_disposables);
        Tail.DisposeWith(_disposables);
        IsFoldedAway.DisposeWith(_disposables);
        FoldOffset.DisposeWith(_disposables);
        IsDragged.DisposeWith(_disposables);

        IsGroup = Group.Select(group => group is not null).ToReadOnlyReactivePropertySlim().DisposeWith(_disposables);
        ShowsFlowInputWarning = _flowInputWarning.CombineLatest(Group,
                (warning, group) => !string.IsNullOrEmpty(warning) && group is not { ShowsDropRow: true })
            .ToReadOnlyReactivePropertySlim().DisposeWith(_disposables);
        IsNameOnHatching = TimeOutsideGroup.Select(parts => parts is [{ Start: 0 }, ..])
            .ToReadOnlyReactivePropertySlim().DisposeWith(_disposables);
        Group.DisposeWith(_disposables);
        TimeOutsideGroup.DisposeWith(_disposables);
        IsGroupHighlighted.DisposeWith(_disposables);
        GroupIcon.DisposeWith(_disposables);
    }

    // The view of a part beside a folded group, with the pixel that an element leaves above and below it.
    private const double TailHeight = 16;

    // The room of the button that folds the group, before the name.
    private const double FoldButtonWidth = 24;

    private const double ContentHeight = 21;

    private static double GetFoldedHeight(FoldedGroup fold) => (fold.Lines * TimelineTabViewModel.FoldedLineHeight) - 2;

    internal void ToggleFold() => Timeline.ToggleFold(Model);

    // The top of the element where the timeline shows it.
    internal double GetTop() => Tail.Value is { } tail
        ? Timeline.CalculateLayerTop(tail.Group.ZIndex.Value) + TailOffset
        : Timeline.CalculateLayerTop(Model.ZIndex.Value);

    // The distance from the top of the bar that the element shows beside.
    internal double TailOffset => Tail.Value is { } tail ? GetTailOffset(tail, Timeline.LayerRowHeight.Value) : 0;

    internal double GetHeight() => GetHeight(Timeline.LayerRowHeight.Value, Fold.Value, Tail.Value);

    private static double GetHeight(double row, FoldedGroup? fold, FoldedTail? tail)
        => tail is not null ? TailHeight : row + (fold is null ? 0 : GetFoldedHeight(fold));

    // The row where a drag has the element. One beside a folded group is on the row of the bar, which is not its own: it goes
    // to another row only once it leaves that one, as low as it is there.
    internal int GetShownLayer(bool addHeaders = true)
    {
        if (Tail.Value?.Group.ZIndex.Value is not { } bar) return Timeline.ToLayerNumber(Margin.Value, addHeaders);
        if (Timeline.ToLayerNumber(Margin.Value.Top + (TailHeight / 2), addHeaders: false) == bar) return Model.ZIndex.Value;

        int layer = Timeline.ToLayerNumber(Margin.Value, addHeaders);
        return layer == bar ? Model.ZIndex.Value : layer;
    }

    private IObservable<double> ObserveTop(int layer, FoldedTail? tail) => tail is null
        ? Timeline.GetTrackedLayerTopObservable(layer)
        : Timeline.GetTrackedLayerTopObservable(tail.Group.ZIndex.GetObservable())
            .CombineLatest(Timeline.LayerRowHeight, (top, row) => top + GetTailOffset(tail, row));

    private static double GetTailOffset(FoldedTail tail, double row) => row - 2 + (tail.Line * TimelineTabViewModel.FoldedLineHeight);

    private string DescribeTail(FoldedTail tail)
    {
        var texts = new List<string>();
        foreach ((double start, double end) in tail.Parts)
        {
            // One between two groups starts and ends with neither end of the element.
            if (start == 0) Add(Strings.Group_StartsEarlier, end - start);
            else if (end == 1) Add(Strings.Group_LastsLonger, end - start);
        }

        texts.Add(Strings.Group_NothingAppliesOutside);
        return string.Join("\n", texts);

        void Add(string format, double part)
        {
            var time = new MediaTime((long)(part * Model.Length.Value.Flicks));
            texts.Add(string.Format(CultureInfo.CurrentCulture, format, Label, ElementKind.FormatLength(time, "0.0")));
        }
    }

    internal void ShowGroups(GroupLayout layout, GroupFolding folding)
    {
        GroupBoxLayout? box = layout.Boxes.TryGetValue(Model, out GroupBoxLayout found) ? found : null;
        Group.Value = box;
        GroupIcon.Value = box is null ? null : ElementKind.GetGroupIcon(Model.Objects.LastOrDefault(obj => obj is IFlowOperator));
        Fold.Value = folding.Groups.GetValueOrDefault(Model);
        Tail.Value = folding.Tails.GetValueOrDefault(Model);
        IsFoldedAway.Value = folding.Hides(Model) && Tail.Value is null;
        Scope.ShowRows(Fold.Value is not null || folding.Hides(Model) ? 0 : box?.Rows);

        (double Start, double End)[] parts = layout.TimeOutside.GetValueOrDefault(Model) ?? [];
        if (!parts.AsSpan().SequenceEqual(TimeOutsideGroup.Value)) TimeOutsideGroup.Value = parts;
    }
}
