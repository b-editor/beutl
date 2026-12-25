using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

// A way to get from one keyframe to the next, as the panel offers it.
internal sealed record MovementKind(Func<string> Name, Easing Easing)
{
    public static IReadOnlyList<MovementKind> All { get; } =
    [
        new(() => Strings.Movement_Steady, new LinearEasing()),
        new(() => Strings.Movement_SlowDown, new CubicEaseOut()),
        new(() => Strings.Movement_SpeedUp, new CubicEaseIn()),
        new(() => Strings.Movement_Smooth, new CubicEaseInOut()),
        new(() => Strings.Movement_Overshoot, new BackEaseOut()),
        new(() => Strings.Movement_Bounce, new BounceEaseOut()),
    ];

    // Whether easing moves this way. The one a keyframe starts with is a spline that goes straight.
    public bool Matches(Easing? easing)
        => easing?.GetType() == Easing.GetType()
           || (Easing is LinearEasing && easing is SplineEasing { X1: 0, Y1: 0, X2: 1, Y2: 1 });
}

// The stretch of an animation from one keyframe to the next that the playhead is in, or the nearest to it.
internal readonly record struct MovementPart(int Index, IKeyFrame Start, IKeyFrame End, bool HoldsPlayhead)
{
    public static MovementPart? Find(IKeyFrameAnimation? animation, MediaTime time)
    {
        if (animation is not { KeyFrames: { Count: > 1 } keys }) return null;

        MediaTime local = time - AnimationOperations.GetTimeOrigin(animation);
        int index = 0;
        while (index < keys.Count - 2 && local >= keys[index + 1].KeyTime.Value) index++;
        return new MovementPart(
            index, keys[index], keys[index + 1],
            local >= keys[0].KeyTime.Value && local <= keys[^1].KeyTime.Value);
    }

    // The part of the editor's animation, now and whenever the playhead, a keyframe or an easing changes it.
    public static IObservable<MovementPart?> Observe(PropertyEditorViewModel editor)
        => ((IAnimatablePropertyAdapter)editor.PropertyAdapter).ObserveAnimation
            .Select(animation => animation is null
                ? Observable.Return<IKeyFrameAnimation?>(null)
                : AnimationOperations.ObserveChanges(animation).Select(IKeyFrameAnimation? (_) => animation))
            .Switch()
            .CombineLatest(editor.CurrentTime, Find);
}

// What the window beside a moving field shows: the values that the part around the playhead goes from and to, how it gets
// there, and how long it takes.
internal sealed class MovementViewModel : IDisposable
{
    private readonly CompositeDisposable _disposables = [];
    private readonly PropertyEditorViewModel _editor;
    private readonly IEditorClock? _clock;
    private readonly IPreviewPlayer? _player;
    private MovementPart? _part;

    public MovementViewModel(PropertyEditorViewModel editor)
    {
        _editor = editor;
        _clock = editor.GetService<IEditorClock>();
        _player = editor.GetService<IPreviewPlayer>();
        Title = string.Format(CultureInfo.CurrentCulture, Strings.Movement_TitleFormat, editor.HeaderWithoutUnit);
        CanEdit = editor.CanEdit;
        _disposables.Add(MovementPart.Observe(editor).Subscribe(Show));
    }

    public string Title { get; }

    public IReadOnlyReactiveProperty<bool> CanEdit { get; }

    public ReactivePropertySlim<IPropertyEditorContext?> Start { get; } = new();

    public ReactivePropertySlim<IPropertyEditorContext?> End { get; } = new();

    public ReactivePropertySlim<Easing?> Easing { get; } = new();

    // Which part this is, of how many; null when there is one.
    public ReactivePropertySlim<string?> Position { get; } = new();

    public ReactivePropertySlim<string> Length { get; } = new("");

    public ReactivePropertySlim<bool> HasPrevious { get; } = new();

    public ReactivePropertySlim<bool> HasNext { get; } = new();

    // Raised when the value does not move any more, which leaves nothing to show.
    public event EventHandler? Ended;

    public void SetEasing(MovementKind kind)
    {
        if (_part is not { } part || !CanEdit.Value || kind.Matches(part.End.Easing.Value)) return;

        part.End.Easing.Value = (Easing)Activator.CreateInstance(kind.Easing.GetType())!;
        _editor.Commit(CommandNames.ChangeEasing);
    }

    public void GoToPrevious() => GoTo(-1);

    public void GoToNext() => GoTo(1);

    // Plays from the start of this part to its end.
    public async Task PlayAsync()
    {
        if (_part is not { } part || _clock is null || _player is null || ToScene(part.Start) is not { } from
            || ToScene(part.End) is not { } to)
        {
            return;
        }

        await _player.Pause();
        _clock.Seek(from);
        _player.Play();
        await _clock.CurrentTime.Where(time => time >= to).Select(_ => 0)
            .Merge(_player.IsPlaying.SkipWhile(playing => !playing).Where(playing => !playing).Select(_ => 0))
            .Take(1);
        if (_player.IsPlaying.Value) await _player.Pause();
    }

    public void Remove()
    {
        _editor.EndAnimation();
    }

    public void Dispose()
    {
        _disposables.Dispose();
        (Start.Value as IDisposable)?.Dispose();
        (End.Value as IDisposable)?.Dispose();
    }

    private void Show(MovementPart? part)
    {
        if (part is not { } shown || _editor.GetAnimation() is not { } animation)
        {
            Ended?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (!ReferenceEquals(_part?.Start, shown.Start)) Replace(Start, shown.Start, Strings.Movement_Start);
        if (!ReferenceEquals(_part?.End, shown.End)) Replace(End, shown.End, Strings.Movement_End);
        _part = shown;
        Easing.Value = shown.End.Easing.Value;
        int count = animation.KeyFrames.Count - 1;
        Position.Value = count > 1 ? $"{shown.Index + 1} / {count}" : null;
        HasPrevious.Value = shown.Index > 0;
        HasNext.Value = shown.Index < count - 1;
        Length.Value = ElementKind.FormatLength(shown.End.KeyTime.Value - shown.Start.KeyTime.Value);
    }

    // Edits the value of a keyframe as the field edits the one at the playhead.
    private void Replace(ReactivePropertySlim<IPropertyEditorContext?> place, IKeyFrame key, string name)
    {
        IPropertyEditorContext? previous = place.Value;
        var holder = (CoreObject)key;
        IPropertyEditorContext? context = PropertyEditorResolver.CreateContext(
            CoreObjectPropertyEditorBuilder.CreateAdapter(
                holder.Properties.First(property => property.Name == nameof(IKeyFrame.Value)), holder),
            [PropertyEditorExtension.Instance],
            PropertyEditorSurface.Field,
            _editor.GetService<INotificationService>());
        if (context is PropertyEditorViewModel editor)
        {
            editor.RowName = name;
            editor.RowUnit = _editor.UnitSymbol;
        }

        context?.Accept(new ChildVisitor(_editor));
        place.Value = context;
        previous?.Dispose();
    }

    private void GoTo(int offset)
    {
        if (_part is not { } part || _editor.GetAnimation() is not { } animation) return;

        int index = part.Index + offset;
        if (index < 0 || index >= animation.KeyFrames.Count - 1) return;

        MediaTime start = animation.KeyFrames[index].KeyTime.Value;
        MediaTime end = animation.KeyFrames[index + 1].KeyTime.Value;
        _clock?.Seek(AnimationOperations.GetTimeOrigin(animation) + new MediaTime((start.Flicks + end.Flicks) / 2));
    }

    private MediaTime? ToScene(IKeyFrame key)
        => _editor.GetAnimation() is { } animation ? AnimationOperations.GetTimeOrigin(animation) + key.KeyTime.Value : null;
}
