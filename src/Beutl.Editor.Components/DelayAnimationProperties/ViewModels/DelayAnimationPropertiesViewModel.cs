using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Threading;
using Beutl.Animation;
using Beutl.Composition;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Graphics.Effects;
using Beutl.PropertyAdapters;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.DelayAnimationProperties.ViewModels;

// The rows of Delay Animation with a chart above them that shows when each part moves. A drag on the chart edits the number
// editor that the row of the delay shows.
public sealed class DelayAnimationPropertiesViewModel : IPropertyEditorContext, ISharedEditorViewModel, IServiceProvider
{
    private readonly IReadOnlyList<IPropertyAdapter> _props;
    private readonly DelayAnimationEffect? _effect;
    private readonly CompositeDisposable _subscriptions = [];
    private readonly ReactivePropertySlim<DelayChart?> _chart = new();
    private readonly ReactivePropertySlim<bool> _isCurrent = new(true);
    private readonly ReactivePropertySlim<double> _time = new();
    // Adding or removing a key raises no Edited, so the animations that the chart's length was read from are watched.
    private readonly Dictionary<IKeyFrameAnimation, IDisposable> _watched = new(ReferenceEqualityComparer.Instance);
    private IServiceProvider? _parentServices;
    private MediaTime _playhead;
    private float _delay;
    private bool _editorsCreated;
    private bool _refreshQueued;
    private bool _isDisposed;
    private DragSession? _drag;

    public DelayAnimationPropertiesViewModel(IReadOnlyList<IPropertyAdapter> props)
    {
        _props = props;
        _effect = props.FirstOrDefault()?.GetEngineProperty()?.GetOwnerObject() as DelayAnimationEffect;
        if (_effect is null) return;

        _effect.ShownPartsChanged += OnChanged;
        _effect.Edited += OnChanged;
    }

    public PropertyEditorExtension Extension => DelayAnimationPropertiesExtension.Instance;

    public CoreList<IPropertyEditorContext> Properties { get; } = [];

    public NumberEditorViewModel<float>? DelayEditor { get; private set; }

    // Null while the effect moves nothing, or one part alone.
    internal IReadOnlyReactiveProperty<DelayChart?> Chart => _chart;

    // False while the chart shows an order that has been changed since, as a preview that does not show the element has not
    // drawn the new one.
    internal IReadOnlyReactiveProperty<bool> IsCurrent => _isCurrent;

    // The time of the playhead in seconds, on the clock that DelayChart.First is on.
    internal IReadOnlyReactiveProperty<double> Time => _time;

    public object? GetService(Type serviceType) => _parentServices?.GetService(serviceType);

    public void Accept(IPropertyEditorContextVisitor visitor)
    {
        visitor.Visit(this);
        if (visitor is not IServiceProvider services) return;

        _parentServices = services;
        CreateEditors();
        var childVisitor = new ChildVisitor(this);
        foreach (IPropertyEditorContext item in Properties)
        {
            item.Accept(childVisitor);
        }
    }

    public void ReadFromJson(JsonObject json)
        => NestedEditorContextHelper.ReadEditorArray(json, nameof(Properties), Properties);

    public void WriteToJson(JsonObject json)
        => NestedEditorContextHelper.WriteEditorArray(json, nameof(Properties), Properties);

    // A drag is one history session, as a number editor's is.
    public bool BeginDrag(Control owner)
    {
        EndDrag();
        if (DelayEditor is not { CanEdit.Value: true, HasExpression.Value: false } editor) return false;

        _drag = DragSession.Begin(
            this, owner, editor.EditName,
            confirm: () => _drag = null,
            cancel: () => _drag = null,
            expression: EditNames.Expression);
        if (_drag is null) return false;

        _drag.EndPreview = editor.EndPreview;
        return true;
    }

    public float Delay => _delay;

    public void SetDelay(float milliseconds)
    {
        if (_drag is null || DelayEditor is null) return;

        using (_drag.Enter())
        {
            DelayEditor.PreviewEdit(milliseconds, new ValueEditRequest());
        }
    }

    public void EndDrag()
    {
        _drag?.Confirm();
        _drag = null;
    }

    public void Dispose()
    {
        _isDisposed = true;
        if (_effect is not null)
        {
            _effect.ShownPartsChanged -= OnChanged;
            _effect.Edited -= OnChanged;
        }

        _drag?.Cancel();
        _drag = null;
        Watch([]);
        _subscriptions.Dispose();
        foreach (IPropertyEditorContext item in Properties)
        {
            item.Dispose();
        }

        _chart.Dispose();
        _isCurrent.Dispose();
        _time.Dispose();
    }

    private void CreateEditors()
    {
        if (_editorsCreated) return;
        _editorsCreated = true;

        if (_parentServices?.GetService<IPropertyEditorFactory>() is not { } factory) return;

        Properties.EnsureCapacity(_props.Count);
        foreach (IPropertyAdapter prop in _props)
        {
            if (factory.CreateEditor(prop) is { } editor)
            {
                Properties.Add(editor);
            }
        }

        if (_effect is null) return;

        DelayEditor = Properties.OfType<NumberEditorViewModel<float>>()
            .FirstOrDefault(editor => ReferenceEquals(editor.PropertyAdapter.GetEngineProperty(), _effect.Delay));
        // An animated delay follows the playhead as its row does. An extension can replace the row's editor.
        (DelayEditor?.Value.Select(value => value) ?? _effect.Delay.GetObservable())
            .Subscribe(value =>
            {
                _delay = value;
                Refresh();
            })
            .AddTo(_subscriptions);
        _parentServices.GetService<IEditorClock>()?.CurrentTime
            .Subscribe(time =>
            {
                _playhead = time;
                _time.Value = time.ToSeconds();
            })
            .AddTo(_subscriptions);
    }

    // The effect tells of its parts on the thread that draws, and an edit of several properties is one change here.
    private void OnChanged(object? sender, EventArgs e)
    {
        if (Interlocked.Exchange(ref _refreshQueued, true)) return;

        Dispatcher.UIThread.Post(() =>
        {
            Volatile.Write(ref _refreshQueued, false);
            Refresh();
        });
    }

    private void Refresh()
    {
        if (_isDisposed || _effect is null) return;

        var context = new EvaluationContext(_playhead);
        // The effect that is drawn, which can be one that an expression takes from elsewhere.
        FilterEffect? effect = _effect.Effect.Evaluate(context);
        DelayAnimationParts? shown = DoesNothing(effect) ? null : _effect.ShownParts;
        var animations = new HashSet<IKeyFrameAnimation>(ReferenceEqualityComparer.Instance);
        var movement = effect is null ? null : ElementAnimations.FindSpan(effect, animation => animations.Add(animation));
        Watch(animations);
        _chart.Value = DelayChart.Create(shown, _delay, movement);
        _isCurrent.Value = shown is null
            || (shown.Mode == _effect.DelayMode.Evaluate(context) && shown.Unit == _effect.Unit.Evaluate(context)
                && shown.Order == _effect.Order.Evaluate(context) && shown.RandomSeed == _effect.RandomSeed.Evaluate(context));
    }

    private void Watch(HashSet<IKeyFrameAnimation> animations)
    {
        foreach (IKeyFrameAnimation animation in _watched.Keys.Where(item => !animations.Contains(item)).ToArray())
        {
            _watched[animation].Dispose();
            _watched.Remove(animation);
        }

        foreach (IKeyFrameAnimation animation in animations)
        {
            if (!_watched.ContainsKey(animation))
                _watched.Add(animation, AnimationOperations.ObserveChanges(animation).Skip(1).Subscribe(_ => OnChanged(this, EventArgs.Empty)));
        }
    }

    // The effect does not draw then, so its parts are those of before.
    private static bool DoesNothing(FilterEffect? effect)
        => effect is null || !effect.IsEnabled.Value
           || (effect is FilterEffectGroup group && group.Children.All(DoesNothing));
}
