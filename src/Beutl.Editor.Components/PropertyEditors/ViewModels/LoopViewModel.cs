using System.Reactive;
using Beutl.Animation;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Media;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

// What the window of a field's loop shows: how the value goes on before and after its keyframes, and how it could. The loop
// is an expression over the keyframes, which the expression editor shows as text.
internal sealed class LoopViewModel : IDisposable
{
    private readonly CompositeDisposable _disposables = [];
    private readonly PropertyEditorViewModel _editor;
    private readonly IEditorClock? _clock;
    private readonly IReadOnlyList<IProperty> _properties;

    public LoopViewModel(PropertyEditorViewModel editor)
    {
        _editor = editor;
        _clock = editor.GetService<IEditorClock>();
        _properties = editor.EngineProperties;
        Title = string.Format(CultureInfo.CurrentCulture, Strings.Loop_TitleFormat, editor.HeaderWithoutUnit);
        CanEdit = editor.CanEditProperty;
        CanCarryOn = ComponentAnimations.IsScaledDeltaSupported(editor.PropertyAdapter.PropertyType);
        _disposables.Add(Observe(editor).Subscribe(_ => Refresh()));
        _disposables.Add(editor.CurrentTime.Subscribe(time =>
        {
            _time = time;
            Playhead.Value = Curve.Value?.Position(time);
        }));
    }

    private MediaTime _time;

    public PropertyEditorViewModel Editor => _editor;

    public string Title { get; }

    public IReadOnlyReactiveProperty<bool> CanEdit { get; }

    // Whether the kinds that go on from the last value have something to go on with, which a value that is no number has not.
    public bool CanCarryOn { get; }

    // Null without a loop, and while another expression is there.
    public ReactivePropertySlim<KeyFrameLoop?> Loop { get; } = new();

    // The side stays while there is no loop, for the next one.
    public ReactivePropertySlim<LoopSide> Side { get; } = new(LoopSide.After);

    // An expression that does something else than to loop.
    public ReactivePropertySlim<string?> OtherExpression { get; } = new();

    public ReactivePropertySlim<LoopCurve?> Curve { get; } = new();

    // Where the playhead is on the curve, from 0 to 1 while it is within it.
    public ReactivePropertySlim<double?> Playhead { get; } = new();

    // Raised when the value has no movement any more that could be repeated.
    public event EventHandler? Ended;

    // Whether the editor's property takes a loop once it has something to repeat. The copy that stands for several elements has
    // the keyframes of one, and a link leads to another property's.
    public static bool IsOffered(PropertyEditorViewModel editor)
        => editor is { LinkedFrom: null, HasLink.Value: false, EditsSeveralElements: false, EngineProperties.Count: > 0 }
           && editor.SupportsTextExpression;

    // Whether the editor's row shows a property that has something to repeat.
    public static bool CanLoop(PropertyEditorViewModel editor) => LoopCurve.FindKeyTimes(editor.EngineProperties).Length > 1;

    public void SetMode(LoopMode? mode)
    {
        if (!CanEdit.Value || mode == Loop.Value?.Mode) return;

        if (mode is { } chosen)
            Write(new KeyFrameLoop(chosen, Side.Value, Loop.Value?.KeyFrameCount ?? 0));
        else
            _editor.RemoveExpression();
    }

    public void SetSide(LoopSide side)
    {
        if (!CanEdit.Value || side == Side.Value) return;

        Side.Value = side;
        if (Loop.Value is { } loop) Write(loop with { Side = side });
    }

    // In place of an expression that does something else.
    public void Replace()
    {
        if (CanEdit.Value) Write(new KeyFrameLoop(LoopMode.Cycle, Side.Value));
    }

    public void Seek(double position)
    {
        if (Curve.Value is not { } curve) return;

        MediaTime time = curve.TimeAt(position);
        _clock?.Seek(_editor.GetService<Scene>() is { } scene
            ? time.RoundToFrame(scene.GetFrameRate(), MidpointRounding.ToNegativeInfinity)
            : time);
    }

    public void Dispose() => _disposables.Dispose();

    // Each change of the properties' keyframes and expressions, and of the element's place, whose start is that of its
    // keyframes too.
    private static IObservable<Unit> Observe(PropertyEditorViewModel editor)
        => LoopCurve.Observe(editor.EngineProperties)
            .CombineLatest(
                editor.GetService<Element>() is { } element
                    ? element.Start.GetObservable().CombineLatest(element.Length.GetObservable(), (_, _) => Unit.Default)
                    : Observable.ReturnThenNever(Unit.Default),
                (_, _) => Unit.Default);

    private void Write(KeyFrameLoop loop)
    {
        // The new kind shows at once, before the edit's own notification.
        if (_editor.SetOwnExpression(loop.ToExpression(), out _)) Refresh();
    }

    private void Refresh()
    {
        if (_editor.IsDisposed || !CanLoop(_editor))
        {
            Ended?.Invoke(this, EventArgs.Empty);
            return;
        }

        string? expression = _editor.GetExpressionString();
        KeyFrameLoop? loop = KeyFrameLoop.Find((_editor.PropertyAdapter as IExpressionPropertyAdapter)?.Expression);
        OtherExpression.Value = loop is null && !string.IsNullOrWhiteSpace(expression) ? expression : null;
        if (loop is { } found) Side.Value = found.Side;
        Loop.Value = loop;
        // No curve is shown beside another expression, which can take long at each of its many times.
        Curve.Value = OtherExpression.Value is null ? LoopCurve.Create(_properties, loop, AvailableRange()) : null;
        Playhead.Value = Curve.Value?.Position(_time);
    }

    private TimeRange AvailableRange()
        => _editor.GetService<Element>() is { } element ? element.Range
            : _editor.GetService<Scene>() is { } scene ? new TimeRange(MediaTime.Zero, scene.Duration.Value)
            : new TimeRange(MediaTime.Zero, MediaTime.MaxValue);
}
