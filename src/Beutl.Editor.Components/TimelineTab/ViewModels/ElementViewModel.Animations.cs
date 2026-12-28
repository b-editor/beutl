using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.TimelineTab.ViewModels;

// What the clip shows of its objects' animations, and the inline layers its "Animation" menu opens. The marks are read
// only while the clip is on screen.
public sealed partial class ElementViewModel
{
    private ElementKeyTimes? _keyTimes;

    public ReactivePropertySlim<IReadOnlyList<MediaTime>> KeyFrameMarkTimes { get; } = new([]);

    // Where loops repeat the keyframes.
    public ReactivePropertySlim<IReadOnlyList<MediaTime>> KeyFrameRepeatTimes { get; } = new([]);

    // How many times the marks were read, for tests that check that an edit reads only its own element's.
    internal int AnimationMarksReadCount => _keyTimes?.ReadCount ?? 0;

    private void InitializeAnimationMarks()
    {
        _keyTimes = new ElementKeyTimes(Model).AddTo(_disposables);
        _keyTimes.Times.Subscribe(times => KeyFrameMarkTimes.Value = times).AddTo(_disposables);
        _keyTimes.Repeats.Subscribe(times => KeyFrameRepeatTimes.Value = times).AddTo(_disposables);
        _keyTimes.IsShown = _timelineViewAttached;
    }

    private void OnAnimationMarksViewAttached(bool attached)
    {
        if (_keyTimes is not null && !_isDisposed)
            _keyTimes.IsShown = attached;
    }

    // The rows of the clip's "Animation" menu, read when the menu opens.
    internal List<AnimationMenuItem> GetAnimationMenu() => ElementAnimations.ReadMenu(Model);

    internal bool HasInlines => Timeline.Inlines.Any(x => x.Element == this);

    internal bool IsInlineShown(IAnimatablePropertyAdapter property) => Timeline.FindInline(Model, property) != null;

    // Opens the property's inline layer, or closes it when it is open.
    internal void ToggleInline(IAnimatablePropertyAdapter property)
    {
        if (!IsEditable.Value) return;

        if (Timeline.FindInline(Model, property) is { } shown)
            Timeline.DetachInline(shown);
        else
            Timeline.AttachInline(property, Model);
    }

    internal void ShowAllInlines(IEnumerable<IAnimatablePropertyAdapter> properties)
    {
        if (!IsEditable.Value) return;

        foreach (IAnimatablePropertyAdapter property in properties)
        {
            if (Timeline.FindInline(Model, property) is null)
                Timeline.AttachInline(property, Model);
        }
    }
}
