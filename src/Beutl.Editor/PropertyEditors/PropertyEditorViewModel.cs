using System.Diagnostics.CodeAnalysis;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Api.Services;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.Logging;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Beutl.Reactive;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.PropertyEditors;

// An item that the host of a row adds to the row's menu while isAvailable says so.
internal sealed record PropertyEditorHostCommand(string Text, Action Run, Func<bool> IsAvailable);

// The view model of a property editor, without Avalonia: the host binds its control and adds the menu.
public abstract class PropertyEditorViewModel : IPropertyEditorContext, IServiceProvider, IOptionalEditor
{
    protected readonly ILogger Logger;
    private readonly BehaviorSubject<MediaTime> _currentTime;
    private readonly string? _unitSymbol;
    private readonly SynchronizationContext? _synchronizationContext = SynchronizationContext.Current;
    protected CompositeDisposable Disposables = [];
    private IDisposable? _currentFrameRevoker;
    private bool _skipKeyFrameIndexSubscription;
    private Element? _element;
    private Scene? _scene;
    private GraphNode? _node;
    private IDisposable? _elementEditabilitySubscription;
    private readonly ReactivePropertySlim<bool> _isElementEditable = new(true);
    private IDisposable? _animationRepairSubscription;
    private readonly ReactivePropertySlim<bool> _canReplaceAnimation = new(true);
    private IEditorClock? _clock;
    private IPropertyEditorMirror? _mirror;
    private IDisposable? _differenceSubscription;
    private readonly ReactivePropertySlim<string?> _valueDifference = new();
    private readonly ReactivePropertySlim<int> _differingComponents = new();
    private IServiceProvider? _parentServices;
    private IPropertyEditorControlHost? _propertyEditorControlHost;
    // The ExtensionProvider Accept injects; editors that build child contexts wait for it.
    private readonly ReactivePropertySlim<ExtensionProvider?> _extensionProvider = new();
    private readonly ReactivePropertySlim<bool> _editsSeveralElements = new();
    private readonly ReactivePropertySlim<PropertyEditorViewModel?> _linkedFrom = new();
    private readonly ReactivePropertySlim<bool> _isPreviewing = new();
    private readonly ReactivePropertySlim<bool> _tellsType = new(true);
    // Only for a property that other settings of its object can leave without an effect.
    private readonly ReactivePropertySlim<bool>? _isUsed;
    private IDisposable? _useSubscription;
    private readonly string _header;
    private readonly string _displayName;

    protected PropertyEditorViewModel(IPropertyAdapter property)
    {
        Logger = Log.CreateLogger(GetType());
        PropertyAdapter = property;

        Attribute[] attributes = property.GetAttributes();
        _unitSymbol = FindUnitSymbol(attributes);
        if (attributes.Any(attribute => attribute is UsedWhenAttribute)) _isUsed = new(true);
        _displayName = property.DisplayName;
        _header = FormatHeader(_displayName);
        Description = new ReactivePropertySlim<string?>(property.Description).AddTo(Disposables);
        Type propertyType = property.PropertyType;
        HoverInfo = new ReactivePropertySlim<string?>().AddTo(Disposables);
        Description
            .CombineLatest(_tellsType, (description, tellsType) => tellsType
                ? PropertyHoverInfoFormatter.Format(propertyType, description, attributes)
                : description)
            .Subscribe(value => HoverInfo.Value = value)
            .DisposeWith(Disposables);

        // Keeps the clock's last time for a value subscribed after Accept; completes during disposal so stale clock
        // writes are ignored.
        _currentTime = new BehaviorSubject<MediaTime>(MediaTime.Zero);
        CurrentTime = _currentTime.AsObservable();

        SeparatedComponents = property.GetEngineProperty() is { } engineProperty
            ? Observable.FromEventPattern(h => engineProperty.Edited += h, h => engineProperty.Edited -= h)
                .Select(_ => engineProperty.GetPropertyAnimation() as IComponentAnimation)
                .StartWith(engineProperty.GetPropertyAnimation() as IComponentAnimation)
                .DistinctUntilChanged().ToReadOnlyReactivePropertySlim().AddTo(Disposables)
            : Observable.ReturnThenNever<IComponentAnimation?>(null).ToReadOnlyReactivePropertySlim().AddTo(Disposables);

        IObservable<bool> hasAnimation = property is IAnimatablePropertyAdapter anm
            ? anm.ObserveAnimation.Select(x => x != null)
            : Observable.ReturnThenNever(false);

        IObservable<bool> hasExpression = property is IExpressionPropertyAdapter expr
            ? expr.ObserveExpression.Select(x => x != null)
            : Observable.ReturnThenNever(false);

        IObservable<bool> hasLink = property switch
        {
            IJoinedPropertyAdapter joined => joined.ObserveIsLinked,
            IExpressionPropertyAdapter expressionProperty
                => expressionProperty.ObserveExpression.Select(_ => PropertyLinks.IsLinked(property.GetEngineProperty())),
            _ => Observable.ReturnThenNever(false),
        };

        HasLink = hasLink
            .CombineLatest(_editsSeveralElements, (linked, several) => linked && !several)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(Disposables);

        IObservable<bool> linkedCanEdit = _linkedFrom
            .Select(linkedFrom => linkedFrom is null
                ? (IObservable<bool>)Observable.Return(true)
                : linkedFrom.CanEditProperty)
            .Switch();

        CanEditProperty = _isElementEditable
            .Select(editable => editable && !property.IsReadOnly)
            .CombineLatest(linkedCanEdit, (editable, linkedEditable) => editable && linkedEditable)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(Disposables);

        HasExpression = hasExpression
            .ToReadOnlyReactiveProperty()
            .AddTo(Disposables);

        IsLinked = HasLink.CombineLatest(_linkedFrom, (linked, linkedFrom) => linked || linkedFrom != null)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(Disposables);

        CanEdit = CanEditProperty
            .CombineLatest(HasExpression, HasLink,
                (canEdit, hasExpr, linked) => canEdit && (!hasExpr || (CanEditUnderExpression && !linked)))
            .ToReadOnlyReactivePropertySlim()
            .AddTo(Disposables);

        HasAnimation = hasAnimation
            .ToReadOnlyReactiveProperty()
            .AddTo(Disposables);

        CanRemoveAnimation = _canReplaceAnimation
            .CombineLatest(hasAnimation, (canReplace, has) => canReplace && has && !property.IsReadOnly)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(Disposables);

        if (property is IAnimatablePropertyAdapter animatableProperty)
        {
            KeyFrameCount = animatableProperty.ObserveAnimation
                .Select(x => (x as IKeyFrameAnimation)?.KeyFrames.ObserveProperty(y => y.Count) ?? Observable.ReturnThenNever(0))
                .Switch()
                .ToReadOnlyReactiveProperty()
                .DisposeWith(Disposables);

            KeyFrameIndex
                .CombineLatest(animatableProperty.ObserveAnimation
                    .Select(x => (x as IKeyFrameAnimation)?.KeyFrames)
                    .Select(x => x?.CollectionChangedAsObservable()
                        .Do(_ => _skipKeyFrameIndexSubscription = true)
                        .Select(_ => x)
                        .Publish(x)
                        .RefCount())
                    .Select(x => x ?? Observable.ReturnThenNever<IListProperty<IKeyFrame>?>(default))
                    .Switch())
                .CombineWithPrevious()
                .Subscribe(SyncEditingKeyFrame)
                .DisposeWith(Disposables);
        }
        else
        {
            KeyFrameCount = new ReadOnlyReactiveProperty<int>(Observable.ReturnThenNever(0));
        }
    }

    ~PropertyEditorViewModel()
    {
        if (IsDisposed) return;

        Logger.LogWarning("Finalizer called on {TypeName}", GetType().Name);
        // Disposed on the thread that created it, as its subscriptions expect.
        _synchronizationContext?.Post(_ =>
        {
            Dispose(false);
            IsDisposed = true;
        }, null);
    }

    public bool IsDisposed { get; private set; }

    IReadOnlyReactiveProperty<bool>? IOptionalEditor.HasContent => _isUsed;

    public IPropertyAdapter PropertyAdapter { get; private set; }

    public ReadOnlyReactivePropertySlim<IComponentAnimation?> SeparatedComponents { get; }

    // The properties this editor edits, for those that look a row up by its property.
    internal virtual IReadOnlyList<IPropertyAdapter> EditedProperties => [PropertyAdapter];

    // The engine properties of EditedProperties, or an empty list when one of them has none.
    internal IReadOnlyList<IProperty> EngineProperties
    {
        get
        {
            IReadOnlyList<IPropertyAdapter> edited = EditedProperties;
            var properties = new IProperty[edited.Count];
            for (int i = 0; i < edited.Count; i++)
            {
                if (edited[i].GetEngineProperty() is not { } property) return [];
                properties[i] = property;
            }

            return properties;
        }
    }

    // Whether the row's properties can follow an input of its scene, as the property menu offers.
    internal virtual bool CanLinkToSceneInput()
    {
        IReadOnlyList<IProperty> properties = EngineProperties;
        return !IsDisposed
            && !EditsSeveralElements
            && PropertyAdapter is IExpressionPropertyAdapter
            && PropertyAdapter.GetEngineProperty() is not IExpressionProperty { IsReference: true }
            && SeparatedComponents.Value is null
            && this.GetService<GraphNode>() is null
            && SceneInputOperations.CanLink(EditingScene, properties);
    }

    // The properties nested editors show in place of the combined control, or null while that control shows.
    internal virtual IObservable<IReadOnlyList<IPropertyAdapter>?> SeparatedProperties => SeparatedComponents
        .Select(IReadOnlyList<IPropertyAdapter>? (animation) => animation is CoreObject obj
            ? [.. animation.Components.Select(property => PropertyAdapterFactory.CreateAdapter(property, obj))]
            : null);

    // Whether SeparatedProperties has properties now.
    internal virtual bool IsSeparated => SeparatedComponents.Value is CoreObject;

    // Whether the nested editors have the property's name and menu above them.
    internal virtual bool ShowsSeparatedHeader => true;

    // Whether the menu of each nested editor unseparates them, as no header above them does.
    internal virtual bool UnseparatesFromNestedEditors => false;

    // The editor this one shows a component of, when this one's menu unseparates them.
    internal PropertyEditorViewModel? SeparatedFrom { get; set; }

    // The editor whose value this one edits a part of, while its parts have rows of their own.
    internal PropertyEditorViewModel? PartOf { get; set; }

    // The editor whose property's links end at this one's, when this editor takes its place in the row. The row keeps
    // that editor's name, expression, markers and path; the value, the keyframes and the default are this one's.
    internal PropertyEditorViewModel? LinkedFrom
    {
        get => _linkedFrom.Value;
        set
        {
            _linkedFrom.Value = value;
            if (value is not null)
                Description.Value = value.Description.Value;
        }
    }

    internal virtual string? ExpressionError => (PropertyAdapter.GetEngineProperty() as IExpressionProperty)?.ExpressionError;

    // An expression to show the expression editor with, where what it returns is not the plain type of a property.
    internal virtual string? ExpressionExample => null;

    // What the timeline's inline view shows for this editor.
    internal virtual IAnimatablePropertyAdapter? InlineProperty => PropertyAdapter as IAnimatablePropertyAdapter;

    public virtual bool CanSeparateComponents => ComponentSeparation.CanSeparate(PropertyAdapter.GetEngineProperty());

    public virtual IReadOnlyReactiveProperty<bool> CanUnseparateComponents => CanEditProperty;

    public virtual string UnseparateComponentsDescription => Strings.UnseparateComponents_Description;

    public virtual void SeparateComponents()
    {
        if (Mirrors((editor, _) => editor.SeparateComponents())) return;
        if (!IsElementEditable || PropertyAdapter.IsReadOnly || !CanSeparateComponents || SeparatedComponents.Value != null) return;
        ComponentAnimations.Separate(PropertyAdapter.GetEngineProperty()!);
        Commit();
    }

    public virtual void UnseparateComponents()
    {
        if (Mirrors((editor, _) => editor.UnseparateComponents())) return;
        if (!IsElementEditable || PropertyAdapter.IsReadOnly || SeparatedComponents.Value == null) return;
        ComponentAnimations.Unseparate(PropertyAdapter.GetEngineProperty()!, CurrentTimeValue);
        Commit();
    }

    internal void Own(IDisposable disposable) => Disposables.Add(disposable);

    // What the host of the row adds to its menu, as the element panel does to scale the width and height separately.
    internal PropertyEditorHostCommand? HostCommand { get; set; }

    // These act on the properties of the row itself, which an editor that takes its place in the row leaves to it.
    internal void LinkToSceneInput(SceneInput input)
    {
        IReadOnlyList<IProperty> properties = EngineProperties;
        if (!IsElementEditable || !SceneInputOperations.CanLink(EditingScene, properties)) return;

        SceneInputOperations.Link(input, properties);
        Commit(CommandNames.LinkToSceneInput);
    }

    internal void LinkToNewSceneInput()
    {
        IReadOnlyList<IProperty> properties = EngineProperties;
        if (!IsElementEditable || EditingScene is not { } scene
            || !SceneInputOperations.CanLink(scene, properties) || !SceneInputOperations.CanCreate(properties)) return;

        SceneInput input = SceneInputOperations.Create(scene, properties, CurrentTimeValue, RowName);
        SceneInputOperations.Link(input, properties);
        Commit(CommandNames.CreateSceneInput);
    }

    // The port of a node at the row, where a wire can bring the value of an input. Null where the row is no field of a node, and
    // while no wire can come to it.
    internal IInputPort? FindFreePort()
        => !IsDisposed && SeparatedComponents.Value is null && this.GetService<GraphNode>() is { } node
            ? SceneInputOperations.FindFreePort(node, PropertyAdapter)
            : null;

    internal void ConnectToSceneInput(IProperty property)
    {
        if (!IsElementEditable || FindFreePort() is not { } port) return;

        SceneInputOperations.Connect(port, property);
        Commit(CommandNames.LinkToSceneInput);
    }

    internal void ConnectToNewSceneInput()
    {
        if (IsElementEditable && FindFreePort() is { } port && SceneInputOperations.ConnectNew(port, CurrentTimeValue))
            Commit(CommandNames.CreateSceneInput);
    }

    internal void UnlinkFromSceneInput()
    {
        IReadOnlyList<IProperty> properties = EngineProperties;
        if (!IsElementEditable || properties.Count == 0) return;

        SceneInputOperations.Unlink(properties, CurrentTimeValue);
        Commit(CommandNames.UnlinkSceneInput);
    }

    // Undoes LinkToNewSceneInput: the input goes too, unless other properties follow it.
    internal void ReleaseSceneInput()
    {
        IReadOnlyList<IProperty> properties = EngineProperties;
        if (!IsElementEditable || EditingScene is not { } scene
            || SceneInputOperations.FindFollowed(properties) is not { } input) return;

        bool removed = SceneInputOperations.Release(scene, input, properties, CurrentTimeValue);
        Commit(removed ? CommandNames.DeleteSceneInput : CommandNames.UnlinkSceneInput);
    }

    public bool CanReset => GetDefaultValue() != null;

    // The value that takes the place of the property's default, for a host that knows where this one rests: a pin
    // resets to the point of the picture it holds, not to the origin. It reads the property it gives the default of, so
    // that the editor of another element's property that repeats this one's edits takes it too and finds its own.
    internal Func<IProperty, object?>? DefaultValueOverride { get; set; }

    // The DefaultValueOverride of the editor of one of this editor's separated components: that component of the default
    // this editor's override gives, split as separating the property splits its value. It finds the property from the
    // component, so another element's editor of the same component finds its own. Null while this editor has the
    // property's own default, which the components' defaults already follow.
    internal Func<IProperty, object?>? ComponentDefaultValueOverride
    {
        get
        {
            if (DefaultValueOverride is not { } whole) return null;

            return component => ComponentAnimations.GetSeparatedProperty(component) is { } property
                ? ComponentAnimations.GetComponentValue(component, whole(property))
                : null;
        }
    }

    // The name the host gives the row in place of the property's.
    internal string? RowName { get; set; }

    public string Header => LinkedFrom?.Header ?? (RowName is { } name ? FormatHeader(name) : _header);

    // The row's name without the unit, for a row that shows the unit after the value.
    internal string HeaderWithoutUnit => LinkedFrom?.HeaderWithoutUnit ?? RowName ?? _displayName;

    // What the history calls an edit made here.
    internal string EditName => EditNames.Change(HeaderWithoutUnit);

    // The unit of the value this editor shows, or null for one without.
    internal string? UnitSymbol => _unitSymbol;

    // The symbol of the unit a property with these attributes is in, or null for one without.
    internal static string? FindUnitSymbol(IEnumerable<Attribute>? attributes)
        => attributes?.OfType<UnitAttribute>().FirstOrDefault()?.Unit switch
        {
            PropertyUnit.Percent => "%",
            PropertyUnit.Degrees => "°",
            PropertyUnit.Ratio => "×",
            PropertyUnit.Pixels => "px",
            PropertyUnit.Megabytes => " MB",
            PropertyUnit.Gibibytes => " GiB",
            PropertyUnit.FramesPerSecond => " fps",
            PropertyUnit.Seconds => string.Format(Strings.PropertyPanel_Seconds, ""),
            PropertyUnit.Milliseconds => " ms",
            _ => null
        };

    public string FormatHeader(string displayName) => _unitSymbol is null ? displayName : $"{displayName} ({_unitSymbol.Trim()})";

    public ReactivePropertySlim<string?> Description { get; }

    public ReactivePropertySlim<string?> HoverInfo { get; }

    // Whether HoverInfo says of which type the value is and what range it has, besides what the property means.
    internal bool TellsType
    {
        set => _tellsType.Value = value;
    }

    public ReadOnlyReactivePropertySlim<bool> CanEdit { get; }

    // Only editors that replace the whole value can edit the value below an expression.
    protected virtual bool CanEditUnderExpression => false;

    // Whether the value below an expression cannot be edited, as an expression that is only a link is another
    // property's value.
    protected bool BlocksValueEdit => HasExpression.Value && (!CanEditUnderExpression || HasLink.Value);

    // Menus can replace an expression even when its result cannot be edited in place.
    public ReadOnlyReactivePropertySlim<bool> CanEditProperty { get; }

    protected internal bool IsElementEditable
        => !IsDisposed && ElementEditability.IsEditable(_element, _scene) && (LinkedFrom?.IsElementEditable ?? true);

    // Replacing or removing content is how the user repairs a recovery-protected element, so those
    // edits check this instead of IsElementEditable: they stay allowed there while the content holds
    // what could not be loaded, or while loading dropped the property's value (see ElementEditability).
    protected internal bool CanReplace(object? content)
        => !IsDisposed && LinkedFrom is not { IsElementEditable: false }
           && ElementEditability.CanReplace(_element, content, PropertyAdapter, _scene);

    // CanReplace for an edit that writes replacement in place of content (see ElementEditability.CanReplace).
    protected internal bool CanReplace(object? content, object? replacement)
        => !IsDisposed && LinkedFrom is not { IsElementEditable: false }
           && ElementEditability.CanReplace(_element, content, replacement, PropertyAdapter, _scene);

    // CanReplace for everything the property holds: its value and its animation.
    protected internal bool CanReplaceContent
        => !IsDisposed && CanReplace(new object?[] { PropertyAdapter.GetValue(), GetAnimation() });

    public ReadOnlyReactiveProperty<bool> HasAnimation { get; }

    // Like CanEditProperty for "Remove animation", but also true on a recovery-protected element while
    // the animation holds an easing that could not be read, because removing it repairs the element.
    public ReadOnlyReactivePropertySlim<bool> CanRemoveAnimation { get; }

    public ReadOnlyReactiveProperty<bool> HasExpression { get; }

    // Whether the property takes an expression that is written as text.
    internal bool SupportsTextExpression
        => SeparatedComponents.Value is null
           && PropertyAdapter is IExpressionPropertyAdapter { SupportsExpression: true }
           && PropertyAdapter.GetEngineProperty() is not IExpressionProperty { IsReference: true };

    // Whether the property is linked to another one, and this editor does not show one of several elements.
    internal ReadOnlyReactivePropertySlim<bool> HasLink { get; }

    // Whether the property is linked, or another editor takes its place in the row because its links end elsewhere.
    public ReadOnlyReactivePropertySlim<bool> IsLinked { get; }

    // True while the playhead sits on a keyframe; the menu fills its keyframe icon.
    public ReactivePropertySlim<bool> IsAtKeyFrame { get; } = new();

    // The keyframe an edit changes. Null while an edit adds one at the playhead (NewKeyTime), and without keyframes.
    public ReactivePropertySlim<IKeyFrame?> EditingKeyFrame { get; } = new();

    // The time, on the clock of the property's keyframes, of the keyframe that an edit adds. Null while no edit adds one.
    private protected ReactivePropertySlim<MediaTime?> NewKeyTime { get; } = new();

    public ReadOnlyReactiveProperty<int> KeyFrameCount { get; }

    public ReactivePropertySlim<float> KeyFrameIndex { get; } = new();

    public IObservable<MediaTime> CurrentTime { get; }

    protected MediaTime CurrentTimeValue => _currentTime.Value;

    // A node member's animation has no parent to find its clock through.
    private protected GraphNode? AnimationOwner => _node;

    // The scene the editor works in, whose frames keyframes go on even when what it edits belongs to no scene, as the
    // copy that stands for several elements does.
    private protected Scene? EditingScene => _scene;

    [AllowNull] public PropertyEditorExtension Extension { get; set; }

    protected void CompleteElementRepair()
    {
        if (_element is not null)
        {
            ElementRecoveryService.TryCompleteRepair(_element, this.GetRequiredService<HistoryManager>());
        }
    }

    public void Dispose()
    {
        if (!IsDisposed)
        {
            Dispose(true);
            IsDisposed = true;
            GC.SuppressFinalize(this);
        }
    }

    public abstract void Reset();

    public virtual void WriteToJson(JsonObject json)
    {
    }

    public virtual void ReadFromJson(JsonObject json)
    {
    }

    public IKeyFrameAnimation? GetAnimation()
    {
        return (PropertyAdapter as IAnimatablePropertyAdapter)?.Animation;
    }

    // Whether there is a playhead to move from one keyframe of this editor to another.
    internal bool HasKeyFramesToVisit => !IsDisposed && _clock != null && KeyFrameCount.Value > 0;

    internal bool CanVisitKeyFrame(bool forward) => FindKeyFrameTime(forward) != null;

    // The time of the keyframe before or after the playhead, for whoever moves it there. An edit being previewed ends
    // first, with the keyframe it began with.
    internal MediaTime? FindAdjacentKeyFrame(bool forward)
    {
        if (IsPreviewing) Commit();
        return FindKeyFrameTime(forward);
    }

    // By time, as the index goes by whole frames and by the first of several keyframes at one time, and so can lead back
    // to where the playhead is.
    private MediaTime? FindKeyFrameTime(bool forward)
        => HasKeyFramesToVisit && GetAnimation() is { } animation
            ? KeyFrameNavigationHelper.FindAdjacentKeyFrame(
                animation, AnimationOperations.GetTimeOrigin(animation, _node), _scene.GetFrameRate(),
                _clock!.CurrentTime.Value, forward)
            : null;

    internal void VisitKeyFrame(bool forward)
    {
        if (FindAdjacentKeyFrame(forward) is { } time) _clock?.Seek(time);
    }

    // Follows the keyframe index slider: when the user moved it, edits the keyframe it points at and seeks the clock to
    // that keyframe. The index also follows the playhead, which decides itself where an edit goes.
    private void SyncEditingKeyFrame(((float First, IListProperty<IKeyFrame>? Second) OldValue, (float First, IListProperty<IKeyFrame>? Second) NewValue) t)
    {
        (float oldIndex, _) = t.OldValue;
        (float newIndex, IListProperty<IKeyFrame>? keyframes) = t.NewValue;
        bool followsPlayhead = _skipKeyFrameIndexSubscription;
        _skipKeyFrameIndexSubscription = false;

        if (GetAnimation() is not { } animation || _clock == null || keyframes is not { Count: > 0 })
        {
            PointEdit(null, null);
        }
        else if (!followsPlayhead && newIndex != oldIndex)
        {
            IKeyFrame keyFrame = keyframes[(int)Math.Clamp(MathF.Ceiling(newIndex), 0, keyframes.Count - 1)];
            // An edit being previewed stays with the keyframe it began with.
            if (!_isPreviewing.Value) PointEdit(keyFrame, null);
            _clock.Seek(keyFrame.KeyTime.Value + AnimationOperations.GetTimeOrigin(animation, _node));
        }
    }

    // Marks the playhead sitting on a keyframe, moves the index slider to it and finds where an edit goes.
    private void UpdateKeyFrameIndicator((MediaTime First, IListProperty<IKeyFrame>? Second) t)
    {
        if (GetAnimation() is { } animation && t.Second is { } keyFrames)
        {
            MediaTime keyTime = AnimationOperations.ConvertKeyTime(animation, t.First, _scene, _node);
            IKeyFrame? atFrame = AnimationOperations.FindKeyFrameAt(animation, t.First, _scene, _node);
            IsAtKeyFrame.Value = atFrame != null;
            float kfIndex = atFrame != null ? keyFrames.IndexOf(atFrame) : keyFrames.IndexAtOrCount(keyTime) - 0.5f;
            if (KeyFrameIndex.Value != kfIndex)
            {
                _skipKeyFrameIndexSubscription = true;
                KeyFrameIndex.Value = kfIndex;
            }

            IKeyFrame? editing = AnimationOperations.FindEditingKeyFrame(animation, t.First, _scene, _node);
            PointEdit(editing, editing is null && keyFrames.Count > 0 ? keyTime : null);
        }
        else
        {
            IsAtKeyFrame.Value = false;
            PointEdit(null, null);
        }
    }

    // What shows the value follows newKeyTime only while no keyframe is edited, so that in this order it goes to the new
    // value at once.
    private void PointEdit(IKeyFrame? keyFrame, MediaTime? newKeyTime)
    {
        if (keyFrame is null) NewKeyTime.Value = newKeyTime;
        EditingKeyFrame.Value = keyFrame;
        NewKeyTime.Value = newKeyTime;
    }

    // The playhead as this editor goes by it: it stands still while an edit is previewed, so that all of the edit goes to
    // the keyframe it began with.
    private IObservable<MediaTime> ObservePlayhead(IEditorClock clock)
        => clock.CurrentTime
            .Do(_ => EndAbandonedPreview())
            .CombineLatest(_isPreviewing, (time, previewing) => (time, previewing))
            .Where(t => !t.previewing)
            .Select(t => t.time);

    // A preview of which nothing is left to confirm, as after an undo, must not keep the editor at the time it began.
    private void EndAbandonedPreview()
    {
        if (_isPreviewing.Value && this.GetService<HistoryManager>() is { HasPendingOperations: false })
            EndPreview(confirmed: false);
    }

    // Whether an edit is being previewed: from the first value it writes to its confirmation or cancellation.
    private protected bool IsPreviewing => _isPreviewing.Value;

    // Says whether an edit is being previewed, at once and at each change. The edit is not committed yet when it ends.
    internal IObservable<bool> ObservePreviewing() => _isPreviewing;

    internal virtual void BeginPreview() => _isPreviewing.Value = true;

    // The keyframes the edit being made has added.
    internal AddedKeyFrames AddedKeyFrames { get; } = new();

    // Ends the edit being made, which each of several elements made through its own editor. A confirmed one keeps a keyframe
    // it added only when it changed the value there; a host that reverts what the edit did ends it unconfirmed.
    internal void EndPreview(bool confirmed)
    {
        if (IsPreviewing && Mirrors((editor, _) => editor.EndPreview(confirmed), commit: false)) return;

        EndOwnPreview(confirmed);
    }

    private protected virtual void EndOwnPreview(bool confirmed)
    {
        if (confirmed) AddedKeyFrames.RemoveUnchanged();
        AddedKeyFrames.Clear();
        _isPreviewing.Value = false;
    }

    // The value an edit of property, which this editor edits, changes: that of the keyframe it changes, or what the
    // keyframes make at the frame where it adds one, or the property's own.
    private protected TValue? ReadEditingValue<TValue>(IPropertyAdapter<TValue> property)
        => FindEditingKeyFrame(property) is { } keyFrame ? keyFrame.Value.Value
            : NewKeyTime.Value is { } keyTime && FindAnimation(property) is { } animation ? animation.Interpolate(keyTime)
            : property.GetValue();

    // Writes where ReadEditingValue reads.
    private protected void WriteEditingValue<TValue>(IPropertyAdapter<TValue> property, TValue? value)
    {
        if (FindEditingKeyFrame(property) is { } keyFrame)
        {
            if (FindAnimation(property) is { } found) AddedKeyFrames.Hold(found, keyFrame);
            keyFrame.Value.Value = value;
            // That can be the one this edit added with an earlier value.
            AddedKeyFrames.FitEasings();
        }
        else if (NewKeyTime.Value is not { } keyTime || FindAnimation(property) is not { } animation)
        {
            property.SetValue(value);
        }
        else if (IsElementEditable)
        {
            AnimationOperations.SetEditingValue(animation, value, CurrentTimeValue, AddedKeyFrames, Logger, _scene, _node);
        }
        else
        {
            // On an element that recovery protects, an edit only replaces what could not be loaded, which a keyframe
            // beside it would not. The value shown is the next keyframe's then, as nothing lies between two objects.
            (IKeyFrame? previous, IKeyFrame? next) = animation.GetPreviousAndNextKeyFrame(keyTime);
            if ((next ?? previous) is KeyFrame<TValue> held) held.Value.Value = value;
        }
    }

    // A joined row writes through an editor of each property; its own keyframes only view theirs.
    private KeyFrame<TValue>? FindEditingKeyFrame<TValue>(IPropertyAdapter<TValue> property)
        => property is IJoinedPropertyAdapter ? null : EditingKeyFrame.Value as KeyFrame<TValue>;

    private static KeyFrameAnimation<TValue>? FindAnimation<TValue>(IPropertyAdapter<TValue> property)
        => (property as IAnimatablePropertyAdapter<TValue>)?.Animation;

    public virtual void Accept(IPropertyEditorContextVisitor visitor)
    {
        visitor.Visit(this);
        if (visitor is IServiceProvider serviceProvider)
        {
            _parentServices = serviceProvider;
            _propertyEditorControlHost = serviceProvider.GetService<IPropertyEditorControlHost>()?.CreateChildHost(PropertyAdapter);
            _element = serviceProvider.GetService<Element>();
            _scene = serviceProvider.GetService<Scene>();
            _node = serviceProvider.GetService<GraphNode>();
            _elementEditabilitySubscription?.Dispose();
            _elementEditabilitySubscription = ElementEditability.Observe(_element, _scene)
                .Subscribe(editable => _isElementEditable.Value = editable);
            _animationRepairSubscription?.Dispose();
            _animationRepairSubscription = PropertyAdapter is IAnimatablePropertyAdapter animatable
                ? animatable.ObserveAnimation
                    .Select(animation => animation is null
                        ? Observable.Return(false)
                        : ElementEditability.ObserveRepair(_element, animation, _scene))
                    .Switch()
                    .Subscribe(canReplace => _canReplaceAnimation.Value = canReplace)
                : null;
            _clock = serviceProvider.GetService<IEditorClock>();
            _mirror = serviceProvider.GetService<IPropertyEditorMirror>();
            _editsSeveralElements.Value = _mirror != null;
            _differenceSubscription?.Dispose();
            _differenceSubscription = _mirror?.ObserveDifference(this)
                .Subscribe(difference =>
                {
                    _differingComponents.Value = difference?.Components ?? 0;
                    _valueDifference.Value = difference?.Text;
                });
            _extensionProvider.Value = serviceProvider.GetService<ExtensionProvider>();
            if (_isUsed is not null) ObserveUse(_isUsed);

            if (_clock != null)
            {
                _currentFrameRevoker?.Dispose();
                _currentFrameRevoker = null;

                if (PropertyAdapter is IAnimatablePropertyAdapter animatableProperty)
                {
                    IObservable<Rational> frameRate = _scene?.FrameRate.GetObservable()
                        ?? Observable.ReturnThenNever(IFrameRateSource.DefaultFrameRate);
                    MediaTime? lastTime = null;
                    _currentFrameRevoker = ObservePlayhead(_clock)
                        .CombineLatest(animatableProperty.ObserveAnimation
                            .Select(animation => animation == null
                                ? Observable.ReturnThenNever<IListProperty<IKeyFrame>?>(null)
                                // A keyframe that is moved in time can leave the playhead, or come to it.
                                : AnimationOperations.ObserveChanges(animation)
                                    .CombineLatest(AnimationOperations.ObserveTimeRange(animation, _node),
                                        animation.UseGlobalClock.GetObservable(),
                                        (_, _, _) => animation.KeyFrames))
                            .Switch(),
                            frameRate,
                            static (time, keyFrames, _) => (time, keyFrames))
                        .Subscribe(t =>
                        {
                            // Before CurrentTime moves, as what then shows an expression also reads the value below it.
                            UpdateKeyFrameIndicator(t);
                            if (lastTime == t.time) return;

                            lastTime = t.time;
                            _currentTime.OnNext(t.time);
                        });
                }
                else
                {
                    _currentFrameRevoker = ObservePlayhead(_clock)
                        .Subscribe(_currentTime.OnNext);
                }
            }
        }
    }

    // A row that shows the property its links end at shows that one, whatever its own object does with it.
    private void ObserveUse(ReactivePropertySlim<bool> isUsed)
    {
        Func<CoreObject, IReadOnlyList<CoreObject?>>? others = _mirror is { } mirror ? mirror.FindOthers : null;
        _useSubscription?.Dispose();
        _useSubscription = (PropertyUse.Observe(EngineProperties, others) ?? Observable.ReturnThenNever(true))
            .CombineLatest(_linkedFrom, (used, linkedFrom) => used || linkedFrom is not null)
            .Subscribe(used => isUsed.Value = used);
    }

    // Set while another editor runs this one's edit as part of its own, which it commits as one history entry.
    internal bool DefersCommit { get; set; }

    // The host that repeats this editor's commands on other elements, when it shows one of several.
    internal IPropertyEditorMirror? Mirror => _mirror;

    // Whether the editor shows one of several elements and repeats its edits on the others.
    public bool EditsSeveralElements => _mirror != null;

    // While the editor shows one of several elements: how the values of the others differ from the one it shows, or
    // null when they do not.
    public IReadOnlyReactiveProperty<string?> ValueDifference => _valueDifference;

    // Which numbers of the value differ then, by their bits.
    internal IReadOnlyReactiveProperty<int> DifferingComponents => _differingComponents;

    // Whether MatchOtherElements can write the value shown to the other elements.
    public virtual bool CanMatchOtherElements => false;

    // Writes the value shown to the other elements, so that they all hold it.
    public virtual void MatchOtherElements()
    {
    }

    // Runs command through the mirror, which runs it here and on the other elements; false when there is none, or while
    // it runs a command, so that the caller goes on as it would alone.
    internal bool Mirrors(Action<PropertyEditorViewModel, MediaTime> command, bool commit = true, string? commitName = null)
        => _mirror?.Run(this, command, commit, commitName) == true;

    // Mirrors setting an expression, and gives what setting it on this editor's element returned.
    internal bool MirrorsSetExpression(string expressionString, out bool result, out string? error)
    {
        (bool Set, string? Error) shown = (false, null);
        bool mirrored = Mirrors((editor, _) =>
        {
            bool set = editor.SetExpression(expressionString, out string? failure);
            if (ReferenceEquals(editor, this)) shown = (set, failure);
        });
        result = shown.Set;
        error = mirrored && !shown.Set ? shown.Error ?? MessageStrings.OperationFailed : null;
        return mirrored;
    }

    public void Commit(string? name = null)
    {
        EndPreview(confirmed: true);
        if (!DefersCommit)
        {
            // The history drops the cached frames of the element it changed, not those of the element whose row was used.
            LinkedFrom?.InvalidateFrameCache();
            this.GetRequiredService<HistoryManager>().Commit(name ?? EditName);
        }
    }

    protected object? GetDefaultValue()
    {
        if (DefaultValueOverride is { } defaultValue && PropertyAdapter.GetEngineProperty() is { } property
            && defaultValue(property) is { } value)
        {
            return value;
        }

        return PropertyAdapter.GetDefaultValue();
    }

    protected virtual void Dispose(bool disposing)
    {
        // Stop new clock writes before completing the subject.
        _currentFrameRevoker?.Dispose();
        _currentFrameRevoker = null;
        _elementEditabilitySubscription?.Dispose();
        _elementEditabilitySubscription = null;
        _animationRepairSubscription?.Dispose();
        _animationRepairSubscription = null;
        _currentTime.OnCompleted();
        _differenceSubscription?.Dispose();
        _differenceSubscription = null;
        _useSubscription?.Dispose();
        _useSubscription = null;
        _isUsed?.Dispose();
        _valueDifference.Dispose();
        _differingComponents.Dispose();
        _mirror = null;
        _linkedFrom.Value = null;

        Disposables.Dispose();
        _extensionProvider.Dispose();
        _isElementEditable.Dispose();
        _canReplaceAnimation.Dispose();
        _linkedFrom.Dispose();
        _editsSeveralElements.Dispose();
        _isPreviewing.Dispose();
        _tellsType.Dispose();
        NewKeyTime.Dispose();
        IsAtKeyFrame.Dispose();
        _parentServices = null;
        _propertyEditorControlHost = null;
        SeparatedFrom = null;
        PartOf = null;
        _element = null;
        _scene = null;
        PropertyAdapter = null!;
    }

    public virtual void InsertKeyFrame(MediaTime keyTime)
    {
    }

    public virtual void RemoveKeyFrame(MediaTime keyTime)
    {
    }

    public virtual void PrepareToEditAnimation()
    {
    }

    // Starts the movement of a value that has none: its first keyframe is at keyTime and holds the value it has.
    internal virtual void StartAnimation(MediaTime keyTime)
    {
    }

    // Ends the movement of the value, which stays what the last keyframe made it.
    internal virtual void EndAnimation()
    {
    }

    public virtual void RemoveAnimation()
    {
    }

    public virtual bool SetExpression(string expressionString, [NotNullWhen(false)] out string? error)
    {
        error = null;
        return true;
    }

    // Captures what writes this property's expression after this editor is disposed, as the element panel does
    // when it shows another element while a link target is picked.
    // Sets an expression over the property's own keyframes. SetExpression keeps to those of the row that the property was
    // separated from while it has the expression of that row.
    internal virtual bool SetOwnExpression(string expressionString, [NotNullWhen(false)] out string? error)
        => SetExpression(expressionString, out error);

    internal virtual PropertyLinkExpressionWriter? CreateLinkExpressionWriter() => null;

    public virtual void RemoveExpression()
    {
    }

    // Whether keyframes can take the place of the row's expression.
    internal bool CanConvertExpression
        => SupportsTextExpression && EngineProperties is { Count: > 0 } properties && properties.All(ExpressionKeyFrames.CanMake);

    // Puts keyframes that move the value as the expression does in its place, over the time that the element lasts. Several
    // elements make their own each, in one step. What takes long is made apart from the window's thread, and again when
    // something was edited meanwhile. Gives the elements whose expression makes no value at some time of them and therefore
    // stays, with why: the one shown without a name.
    internal async Task<IReadOnlyList<(string? Element, string Error)>> ConvertExpressionToKeyFramesAsync()
    {
        int edits = 0;
        EventHandler count = (_, _) => edits++;
        Scene? scene = EditingScene;
        scene?.Edited += count;
        try
        {
            for (ExpressionConversion[]? asked = null; ;)
            {
                List<(string? Element, ExpressionConversion Conversion)> all = PrepareConversions(asked);
                string?[] MakeAll() => [.. all.Select(static item => item.Conversion.Make(out string? error) ? null : error ?? MessageStrings.OperationFailed)];

                int before = edits;
                string?[] errors = [];
                try
                {
                    errors = all.Sum(static item => item.Conversion.Frames) > ExpressionConversion.ShortFrames
                        ? await Task.Run(MakeAll)
                        : MakeAll();
                }
                catch (Exception) when (edits != before)
                {
                    // What it read was edited under it.
                }

                if (IsDisposed) return [];
                if (edits != before)
                {
                    asked = [.. all.Select(static item => item.Conversion)];
                    continue;
                }

                ApplyConversions([.. all.Where((_, i) => errors[i] is null).Select(static item => item.Conversion)]);
                return [.. all.Zip(errors).Where(static item => item.Second is not null).Select(static item => (item.First.Element, item.Second!))];
            }
        }
        finally
        {
            scene?.Edited -= count;
        }
    }

    // For the expressions of asked only, once it is known which ones are meant. The shown element has no name.
    private List<(string? Element, ExpressionConversion Conversion)> PrepareConversions(ExpressionConversion[]? asked)
    {
        var all = new List<(string?, ExpressionConversion)>();
        if (!Mirrors((editor, _) => Prepare(editor), commit: false)) Prepare(this);
        return all;

        void Prepare(PropertyEditorViewModel editor)
        {
            if (editor.PrepareConversion() is { } conversion && (asked is null || asked.Any(conversion.IsOfSameExpression)))
                all.Add((editor == this ? null : editor._element?.Name.Value ?? "", conversion));
        }
    }

    // The editors of the other elements may be others than the ones that prepared them, as these go when the playhead moves.
    private void ApplyConversions(ExpressionConversion[] made)
    {
        if (made.Length > 0 && !Mirrors((editor, _) => Apply(editor))) Apply(this);

        void Apply(PropertyEditorViewModel editor)
        {
            if (editor.PrepareConversion() is { } conversion && Array.Find(made, conversion.IsOfSameExpression) is { } own)
                conversion.ApplyAs(own);
        }
    }

    // Null while the row has no expression that keyframes can take the place of, or cannot be edited.
    private protected virtual ExpressionConversion? PrepareConversion() => null;

    private protected ExpressionConversion? PrepareConversion<T>(
        AnimatableProperty<T>[] properties, Action<KeyFrameAnimation<T>[]> replace)
    {
        if (!IsElementEditable || !CanConvertExpression || properties.Length != EngineProperties.Count) return null;

        // The value of a scene's input is seen for as long as the scene.
        Rational frameRate = EditingScene.GetFrameRate();
        TimeRange range = _element?.Range ?? new TimeRange(MediaTime.Zero, _scene?.Duration.Value ?? MediaTime.Zero);
        return new ExpressionConversion<T>(properties, _element, range, frameRate, AnimationOwner, replace);
    }

    public virtual string? GetExpressionString()
    {
        return null;
    }

    // Connects a control that edits this view model's values; false for any other control.
    internal virtual bool TryConnect(object control) => false;

    public virtual object? GetService(Type serviceType)
    {
        if (serviceType == typeof(IPropertyEditorControlHost))
            return _propertyEditorControlHost;
        if (serviceType.IsAssignableTo(typeof(IPropertyAdapter)))
            return PropertyAdapter;

        return _parentServices?.GetService(serviceType);
    }

    // For editors that build child contexts after Accept. Resolves the ExtensionProvider itself so
    // hosts without an EditViewModel work too.
    protected ExtensionProvider GetExtensionProvider()
    {
        return this.GetRequiredService<ExtensionProvider>();
    }

    // Fires once Accept has injected the ExtensionProvider.
    protected IObservable<ExtensionProvider> ObserveExtensionProvider()
    {
        return _extensionProvider.Where(x => x != null)!;
    }

    public void InvalidateFrameCache()
    {
        if (_element is { } element)
        {
            this.GetService<IFrameCacheInvalidator>()?.Invalidate(element.Range);
        }

        LinkedFrom?.InvalidateFrameCache();
    }
}
