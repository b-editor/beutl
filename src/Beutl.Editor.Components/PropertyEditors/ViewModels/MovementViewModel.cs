using System.ComponentModel.DataAnnotations;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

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

    // The part of the editor's animation, now and whenever the playhead, a keyframe, an easing or a move of its object on the
    // timeline changes it.
    public static IObservable<MovementPart?> Observe(PropertyEditorViewModel editor)
        => ((IAnimatablePropertyAdapter)editor.PropertyAdapter).ObserveAnimation
            .Select(animation => animation is null
                ? Observable.Return<IKeyFrameAnimation?>(null)
                : AnimationOperations.ObserveChanges(animation)
                    .CombineLatest(AnimationOperations.ObserveTimeOrigin(animation), IKeyFrameAnimation? (_, _) => animation))
            .Switch()
            .CombineLatest(editor.CurrentTime, Find);
}

// What the window beside a moving field shows: the values that the part around the playhead goes from and to, how it gets
// there, and how long it takes.
internal sealed class MovementViewModel : IDisposable
{
    private readonly CompositeDisposable _disposables = [];
    private readonly TaskCompletionSource _closed = new();
    private readonly PropertyEditorViewModel _editor;
    private readonly IEditorClock? _clock;
    private readonly IPreviewPlayer? _player;
    private MovementPart? _part;
    // Where the playhead was before a part was played, and how often one was started.
    private MediaTime? _playedFrom;
    private int _plays;

    public MovementViewModel(PropertyEditorViewModel editor)
    {
        _editor = editor;
        _clock = editor.GetService<IEditorClock>();
        _player = editor.GetService<IPreviewPlayer>();
        Title = string.Format(CultureInfo.CurrentCulture, Strings.Movement_TitleFormat, editor.HeaderWithoutUnit);
        CanEdit = editor.CanEdit;
        EasingItems = Helpers.EasingItems.CreateEditorItems(typeof(Easing), editor.GetRequiredService<LibraryService>());
        _disposables.Add(MovementPart.Observe(editor).Subscribe(Show));
        if (editor.PropertyAdapter is IExpressionPropertyAdapter expression)
            _disposables.Add(expression.ObserveExpression.Subscribe(_ => ShowLoop(expression.Expression)));
    }

    public PropertyEditorViewModel Editor => _editor;

    public string Title { get; }

    public IReadOnlyReactiveProperty<bool> CanEdit { get; }

    public ReactivePropertySlim<IPropertyEditorContext?> Start { get; } = new();

    public ReactivePropertySlim<IPropertyEditorContext?> End { get; } = new();

    // What the list of easings changes, which is how the value gets to the end.
    public ReactivePropertySlim<KeyFrameEasings?> Easings { get; } = new();

    public IReadOnlyList<EasingItem> EasingItems { get; }

    // Null without a loop, and while another expression is there.
    public ReactivePropertySlim<KeyFrameLoop?> Loop { get; } = new();

    public ReactivePropertySlim<bool> HasOtherExpression { get; } = new();

    // Whether the value can have a loop.
    public ReactivePropertySlim<bool> OffersLoop { get; } = new();

    // Which part this is, of how many; null when there is one.
    public ReactivePropertySlim<string?> Position { get; } = new();

    public ReactivePropertySlim<string> Length { get; } = new("");

    public ReactivePropertySlim<bool> HasPrevious { get; } = new();

    public ReactivePropertySlim<bool> HasNext { get; } = new();

    // Raised when the value does not move any more, which leaves nothing to show.
    public event EventHandler? Ended;

    public void GoToPrevious() => GoTo(-1);

    public void GoToNext() => GoTo(1);

    // Plays from the start of this part to its end, and goes back to where the playhead was, so that the window stays at this
    // part, whose end already belongs to the next one. It ends with the window, and begins again when asked for on the way.
    public async Task PlayAsync()
    {
        if (_part is not { } part || _clock is null || _player is null || ToScene(part.Start) is not { } from
            || ToScene(part.End) is not { } to)
        {
            return;
        }

        // The frame of the last keyframe is shown, too.
        if (_editor.GetService<Scene>()?.GetFrameRate() is { } rate)
            to = MediaTime.FromFrames(to.ToFrame(rate, MidpointRounding.AwayFromZero) + 1, rate);

        MediaTime before = _playedFrom ??= _clock.CurrentTime.Value;
        int play = ++_plays;
        await _player.Pause();
        if (play != _plays || _closed.Task.IsCompleted) return;

        _clock.Seek(from);
        Task<bool> playing = _player.PlayUntilAsync(to);
        // One that is over at once was refused, as by a player that cannot play.
        bool isRefused = playing.IsCompleted;
        await Task.WhenAny(playing, _closed.Task);
        if (play != _plays) return;

        // After a pause on the way the playhead stays where it is.
        if (isRefused || _closed.Task.IsCompleted || await playing)
        {
            await _player.Pause();
            if (play != _plays) return;

            _clock.Seek(before);
        }

        _playedFrom = null;
    }

    public void Remove()
    {
        _editor.EndAnimation();
    }

    public void Dispose()
    {
        // The view lets go of the keyframe with them, which would hold on to the closed window.
        Easings.Value = null;
        _disposables.Dispose();
        (Start.Value as IDisposable)?.Dispose();
        (End.Value as IDisposable)?.Dispose();
        _closed.TrySetResult();
    }

    private void Show(MovementPart? part)
    {
        if (part is not { } shown || _editor.GetAnimation() is not { } animation)
        {
            Ended?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (!ReferenceEquals(_part?.Start, shown.Start)) Replace(Start, shown.Start, Strings.Movement_Start);
        if (!ReferenceEquals(_part?.End, shown.End))
        {
            Replace(End, shown.End, Strings.Movement_End);
            // What follows another element's value shows in frames of its own, too.
            Easings.Value = new KeyFrameEasings(
                [shown.End], _editor, () => CanEdit.Value, () => _editor.LinkedFrom?.InvalidateFrameCache());
        }

        _part = shown;
        int count = animation.KeyFrames.Count - 1;
        Position.Value = count > 1 ? $"{shown.Index + 1} / {count}" : null;
        HasPrevious.Value = shown.Index > 0;
        HasNext.Value = shown.Index < count - 1;
        Length.Value = ElementKind.FormatLength(shown.End.KeyTime.Value - shown.Start.KeyTime.Value);
    }

    private void ShowLoop(IExpression? expression)
    {
        Loop.Value = KeyFrameLoop.Find(expression);
        HasOtherExpression.Value = expression is not null && Loop.Value is null;
        OffersLoop.Value = LoopViewModel.IsOffered(_editor);
    }

    // Edits the value of a keyframe as the field edits the one at the playhead, with the same steps and limits, which the
    // keyframe does not know.
    private void Replace(ReactivePropertySlim<IPropertyEditorContext?> place, IKeyFrame key, string name)
    {
        IPropertyEditorContext? previous = place.Value;
        var holder = (CoreObject)key;
        Attribute[] attributes =
        [
            .. _editor.PropertyAdapter.GetAttributes()
                .Where(attribute => attribute is UnitAttribute or NumberStepAttribute or RangeAttribute or DisplayFormatAttribute),
        ];
        IPropertyAdapter value = PropertyAdapterFactory.CreateEngineAdapter(
            holder.Properties.First(property => property.Name == nameof(IKeyFrame.Value)), holder, attributes);
        // A field that shows a part of the value, such as an angle, shows the same part of the keyframe.
        if (_editor.PropertyAdapter is IAdapterForOthers part) value = part.CreateFor(holder, value);
        IPropertyEditorContext? context = PropertyEditorResolver.CreateContext(
            value,
            [PropertyEditorExtension.Instance],
            PropertyEditorSurface.Field,
            _editor.GetService<INotificationService>());
        if (context is PropertyEditorViewModel editor) editor.RowName = name;

        context?.Accept(new ChildVisitor(_editor));
        place.Value = context;
        previous?.Dispose();
    }

    private void GoTo(int offset)
    {
        if (_part is not { } part || _editor.GetAnimation() is not { } animation) return;

        int index = part.Index + offset;
        if (index < 0 || index >= animation.KeyFrames.Count - 1) return;

        // The frame in the middle of the part, unless there is none within it.
        MediaTime origin = AnimationOperations.GetTimeOrigin(animation);
        MediaTime start = origin + animation.KeyFrames[index].KeyTime.Value;
        MediaTime end = origin + animation.KeyFrames[index + 1].KeyTime.Value;
        var middle = new MediaTime((start.Flicks + end.Flicks) / 2);
        MediaTime frame = middle.RoundToFrame(_editor.GetService<Scene>().GetFrameRate(), MidpointRounding.ToNegativeInfinity);
        _clock?.Seek(frame >= start ? frame : middle);
    }

    private MediaTime? ToScene(IKeyFrame key)
        => _editor.GetAnimation() is { } animation ? AnimationOperations.GetTimeOrigin(animation) + key.KeyTime.Value : null;
}
