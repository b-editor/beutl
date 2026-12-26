using System.Diagnostics.CodeAnalysis;
using System.Reactive;
using System.Reactive.Linq;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Composition;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Beutl.Reactive;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.PropertyEditors;

// A property editor's view model for a TValue property: it writes values, keyframes and expressions.
public abstract class PropertyEditorViewModel<TValue> : PropertyEditorViewModel
{
    private ReadOnlyReactiveProperty<TValue>? _shownValue;
    private bool _previewingExpression;
    private bool _relativePreview;

    // The value the previewed edit began with.
    private TValue? _historyStart;
    private TValue? _previewStart;
    private TValue? _shownStart;
    private TValue? _previewInput;

    protected PropertyEditorViewModel(IPropertyAdapter<TValue> property)
        : base(property)
    {
        // A joined row writes through an editor of each property; its own keyframes only view theirs.
        EditingKeyFrame = base
            .EditingKeyFrame.Select(x => property is IJoinedPropertyAdapter ? null : x as KeyFrame<TValue>)
            .ToReadOnlyReactiveProperty()
            .DisposeWith(Disposables);

        if (typeof(TValue).IsAssignableTo(typeof(CoreObject)))
        {
            PropertyAdapter
                .GetObservable()
                .Subscribe(value =>
                {
                    string? desc = LinkedFrom?.PropertyAdapter?.Description ?? PropertyAdapter.Description;
                    if (value is CoreObject obj)
                    {
                        var typeDesc = TypeDisplayHelpers.GetLocalizedDescription(obj.GetType());
                        if (!string.IsNullOrEmpty(desc) && !string.IsNullOrEmpty(typeDesc))
                        {
                            Description.Value = $"{desc}\n{typeDesc}";
                        }
                        else if (!string.IsNullOrEmpty(typeDesc))
                        {
                            Description.Value = typeDesc;
                        }
                        else
                        {
                            Description.Value = desc;
                        }
                    }
                    else
                    {
                        Description.Value = desc;
                    }
                })
                .DisposeWith(Disposables);
        }
    }

    public new IPropertyAdapter<TValue> PropertyAdapter => (IPropertyAdapter<TValue>)base.PropertyAdapter;

    public new ReadOnlyReactiveProperty<KeyFrame<TValue>?> EditingKeyFrame { get; }

    // What an edit changes: the value of the edited keyframe, or what the keyframes make at the playhead where an edit adds
    // one. An expression is evaluated at the edited keyframe's time, or else at the playhead.
    protected ReadOnlyReactiveProperty<TValue> ShownValue =>
        _shownValue ??= HasExpression
            .CombineLatest(SeparatedComponents, (hasExpression, components) => (hasExpression, components))
            .Select(t =>
                t.hasExpression && PropertyAdapter.GetEngineProperty() is IExpressionProperty<TValue> engineProperty
                    ? ObserveShownValue(engineProperty)
                : t.components is IComponentAnimation<TValue> components
                    ? CurrentTime.CombineLatest(
                        AnimationOperations.ObserveChanges(components),
                        AnimationOperations.ObserveTimeRange(components, AnimationOwner),
                        (time, _, _) =>
                            AnimationOperations.GetEditingValue<TValue>(components, time, EditingScene, AnimationOwner)
                    )
                : EditingKeyFrame.Select(key => key?.Value.GetObservable() ?? ObserveUnkeyedValue()).Switch()
            )
            .Switch()
            .ToReadOnlyReactiveProperty()
            .AddTo(Disposables)!;

    // The value while no keyframe is edited: what the keyframes make where an edit adds one, or the property's own.
    private IObservable<TValue?> ObserveUnkeyedValue() =>
        PropertyAdapter is IAnimatablePropertyAdapter<TValue> property
            ? property
                .ObserveAnimation.CombineLatest(
                    NewKeyTime.Select(time => time is not null).DistinctUntilChanged(),
                    (animation, addsKeyFrame) => addsKeyFrame ? animation : null
                )
                .DistinctUntilChanged()
                .Select(animation =>
                    animation is null
                        ? property.GetObservable()
                        : NewKeyTime
                            .CombineLatest(AnimationOperations.ObserveChanges(animation), (time, _) => time)
                            .Where(time => time is not null)
                            .Select(time => animation.Interpolate(time!.Value))
                )
                .Switch()
            : PropertyAdapter.GetObservable();

    private IObservable<TValue> ObserveShownValue(IExpressionProperty<TValue> property) =>
        ObserveEditingTime()
            .CombineLatest(
                EditingKeyFrame
                    .Select(key => key?.KeyTime.GetObservable() ?? Observable.ReturnThenNever(MediaTime.Zero))
                    .Switch(),
                (time, _) => time
            )
            .CombineLatest(ObservePropertyEdits(property), (time, _) => EvaluateShownValue(property, time));

    // A shared combined expression can read Value from its sibling properties, so edits to a sibling refresh this too.
    private static IObservable<Unit> ObservePropertyEdits(IExpressionProperty<TValue> property)
    {
        IObservable<Unit> edits = AnimationOperations.ObserveChanges(property);

        if (
            property.GetOwnerObject() is { } owner
            && CombinedEditorAttribute.FindMembers(owner, property) is { } members
        )
        {
            foreach (IProperty sibling in members)
            {
                if (ReferenceEquals(sibling, property))
                    continue;

                edits = edits.Merge(AnimationOperations.ObserveChanges(sibling).Skip(1));
            }
        }

        return edits;
    }

    private TValue EvaluateShownValue(IExpressionProperty<TValue> property, MediaTime time)
    {
        if (EditingKeyFrame.Value is { } key && GetAnimation() is { } animation)
            time = key.KeyTime.Value + AnimationOperations.GetTimeOrigin(animation, AnimationOwner);

        return property.Evaluate(new EvaluationContext(time));
    }

    // Moving the owner changes the time an expression sees even if the playhead stays still.
    private IObservable<MediaTime> ObserveEditingTime() =>
        (PropertyAdapter.GetEngineProperty()?.GetOwnerObject() as IHierarchical)?.FindHierarchicalParent<EngineObject>(
            includeSelf: true
        )
            is { } owner
            ? CurrentTime.CombineLatest(owner.TimeRange.GetObservable(), (time, _) => time)
            : CurrentTime;

    public sealed override void Reset()
    {
        if (!IsElementEditable)
            return;
        // Every element goes back to the default of its own editor, which can differ from the one shown, as the rest
        // positions of pins do, and they all take it as one edit.
        if (
            MirrorsValue(
                (editor, own) =>
                {
                    if (editor.GetDefaultValue() is { } value)
                        editor.SetValue(
                            editor.GetEditingValue(),
                            own ? (TValue?)value : CopyForOtherElement((TValue?)value)
                        );
                }
            )
        )
        {
            return;
        }

        if (GetDefaultValue() is { } defaultValue)
        {
            SetValue(GetEditingValue(), (TValue?)defaultValue);
        }
    }

    public void SetValue(TValue? oldValue, TValue? newValue)
    {
        SetValue(oldValue, newValue, null);
    }

    internal void SetValue(TValue? oldValue, TValue? newValue, string? commandName) =>
        SetValue(oldValue, newValue, commandName, matchAll: false);

    // The other elements take the components the edit changes, on their own values; matchAll gives them all of it.
    private void SetValue(TValue? oldValue, TValue? newValue, string? commandName, bool matchAll)
    {
        TValue? mirroredNewValue = _previewingExpression ? GetEditingValue() : newValue;
        TValue? shownValue = GetEditingValue();
        // An edit that ends where it began, as a dismissed picker's does, gives each element its own value back.
        bool endsAtStart = IsPreviewing && EqualityComparer<TValue>.Default.Equals(_historyStart, mirroredNewValue);
        if (
            MirrorsValue(
                (editor, own) =>
                    editor.SetValue(
                        own ? oldValue : editor.GetEditingValue(),
                        own ? newValue
                            : matchAll ? CopyForOtherElement(mirroredNewValue)
                            : endsAtStart && editor.IsPreviewing ? editor._historyStart
                            : ValueForOtherElement(editor, shownValue, mirroredNewValue, null),
                        commandName
                    ),
                commitName: commandName
            )
        )
        {
            return;
        }

        if (BlocksValueEdit)
        {
            EndPreview(confirmed: true);
            return;
        }

        if (_previewingExpression)
        {
            // Controls confirm the displayed result; the preview already wrote the underlying value.
            oldValue = _historyStart;
            newValue = GetEditingValue();
        }
        else if (HasExpression.Value)
        {
            oldValue = GetEditingValue();
        }

        if (!CanReplace(oldValue, newValue))
        {
            EndPreview(confirmed: true);
            return;
        }

        // A control's old value can be the one it confirms, as a picker's when it is dismissed, though the preview has
        // written others since.
        bool changed =
            !EqualityComparer<TValue>.Default.Equals(oldValue, newValue)
            || (IsPreviewing && !EqualityComparer<TValue>.Default.Equals(_historyStart, newValue));
        if (changed || IsPreviewing)
            WriteValue(newValue);
        if (changed)
        {
            CompleteElementRepair();
            Commit(commandName);
        }
        else
        {
            EndPreview(confirmed: true);
        }
    }

    public override bool CanMatchOtherElements => true;

    public override void MatchOtherElements()
    {
        if (IsDisposed || !CanEdit.Value)
            return;

        TValue? value = GetEditingValue();
        SetValue(value, value, null, matchAll: true);
    }

    public void SetValue(TValue? newValue)
    {
        if (MirrorsValue((editor, own) => editor.SetValue(own ? newValue : CopyForOtherElement(newValue))))
        {
            return;
        }

        // Like SetValue(oldValue, newValue): replacing the current value can repair the element, as when a
        // file-backed editor puts a valid file in place of a source that loading dropped.
        if (IsDisposed)
            return;
        if (BlocksValueEdit || !CanReplace(GetEditingValue(), newValue))
        {
            EndPreview(confirmed: true);
            return;
        }

        WriteValue(newValue);

        CompleteElementRepair();
        Commit();
    }

    // Runs edit on this editor and on each other element's editor that takes a value (own: whether it is this one).
    private bool MirrorsValue(
        Action<PropertyEditorViewModel<TValue>, bool> edit,
        bool commit = true,
        string? commitName = null
    ) =>
        Mirrors(
            (editor, _) =>
            {
                var typed = (PropertyEditorViewModel<TValue>)editor;
                bool own = ReferenceEquals(typed, this);
                if (own || !typed.BlocksValueEdit)
                    edit(typed, own);
            },
            commit,
            commitName
        );

    // An object goes to each element as a copy of its own; a value without identity goes as it is.
    private TValue? CopyForOtherElement(TValue? value) =>
        value is null || typeof(TValue).IsValueType ? value : (TValue?)Mirror!.CopyValue(value);

    // The value editor's element takes for an edit from from to to: the changed or marked components, on its own value.
    private TValue? ValueForOtherElement(
        PropertyEditorViewModel<TValue> editor,
        TValue? from,
        TValue? to,
        int? editedComponents
    )
    {
        if (editor.GetEditingValue() is not { } value || from is null || to is null)
            return CopyForOtherElement(to);

        return CopyForOtherElement(
            editedComponents is { } mask
                ? editor.ReplaceUnderExpression(value, from, to, mask)
                : editor.ReplaceUnderExpression(value, from, to)
        );
    }

    // The value an edit changes: that of the edited keyframe, what the keyframes make where an edit adds one, or the
    // property's own.
    protected internal TValue? GetEditingValue() =>
        SeparatedComponents.Value is IComponentAnimation<TValue> components
            ? AnimationOperations.GetEditingValue<TValue>(components, CurrentTimeValue, EditingScene, AnimationOwner)
            : ReadEditingValue(PropertyAdapter);

    // Writes where GetEditingValue reads. Between two keyframes this adds one, unless newValue is the value shown there.
    internal void WriteValue(TValue? newValue)
    {
        if (SeparatedComponents.Value is IComponentAnimation<TValue> components)
        {
            AnimationOperations.SetEditingValue(
                components,
                newValue!,
                CurrentTimeValue,
                AddedKeyFrames,
                Logger,
                EditingScene,
                AnimationOwner
            );
        }
        else
        {
            WriteEditingValue(PropertyAdapter, newValue);
        }
    }

    // Begins an edit that its first preview starts, unless one is being previewed.
    internal void BeginValuePreview()
    {
        if (IsPreviewing)
            return;

        _historyStart = GetEditingValue();
        BeginPreview();
    }

    private protected override void EndOwnPreview(bool confirmed)
    {
        _previewingExpression = false;
        base.EndOwnPreview(confirmed);
    }

    // Adds the keyframe that an edit adds, with the value shown there, for a row whose properties have their keyframes at
    // the same times, when the edit changes another of them.
    internal void AddEditedKeyFrame()
    {
        BeginValuePreview();
        if (IsElementEditable && NewKeyTime.Value is not null && GetAnimation() is { } animation)
            AddedKeyFrames.Add(animation, CurrentTimeValue, Logger, EditingScene, AnimationOwner);
    }

    protected virtual TValue OffsetValue(TValue value, TValue from, TValue to) =>
        ComponentAnimations.OffsetValue(value, from, to);

    // What typed input writes below an expression, and another element takes of an edit: the whole value, as a picked
    // color or a reset does. An editor with a field per component overrides it to keep the components not changed.
    protected virtual TValue ReplaceUnderExpression(TValue underlying, TValue shown, TValue input) => input;

    protected virtual TValue ReplaceUnderExpression(
        TValue underlying,
        TValue shown,
        TValue input,
        int editedComponents
    ) => ReplaceUnderExpression(underlying, shown, input);

    protected TValue? GetIncrementValue(TValue? shown) =>
        _previewingExpression && _relativePreview ? _previewInput : shown;

    // A host with its own history session also ends previews on cancellation or capture loss.
    protected void EndValuePreview() => EndPreview(confirmed: false);

    public TValue? SetCurrentValueAndGetCoerced(TValue? value) => SetCurrentValueAndGetCoerced(value, relative: true);

    internal TValue? SetCurrentValueAndGetCoerced(
        TValue? value,
        bool relative,
        bool directUnderlying = false,
        int? editedComponents = null
    )
    {
        if (IsDisposed)
            return default;
        if (!IsElementEditable || BlocksValueEdit)
            return ShownValue.Value;

        BeginValuePreview();
        TValue? underlying = HasExpression.Value
            ? ComputeUnderlyingPreview(value, relative, directUnderlying, editedComponents)
            : value;
        if (Mirror != null)
        {
            TValue? coerced = default;
            TValue? shownValue = GetEditingValue();
            if (
                MirrorsValue(
                    (editor, own) =>
                    {
                        if (own)
                        {
                            coerced = ApplyUnderlyingPreview(underlying);
                        }
                        else
                        {
                            editor.SetCurrentValue(
                                ValueForOtherElement(editor, shownValue, underlying, editedComponents)
                            );
                        }
                    },
                    commit: false
                )
            )
            {
                return coerced;
            }
        }

        return ApplyUnderlyingPreview(underlying);
    }

    private TValue? ComputeUnderlyingPreview(TValue? value, bool relative, bool directUnderlying, int? editedComponents)
    {
        if (!_previewingExpression)
        {
            StartPreviewBaseline(relative);
            _previewingExpression = true;
        }
        else if (relative != _relativePreview)
        {
            // Typing after a wheel step (or the reverse) keeps each input's meaning; undo still goes back to the start.
            StartPreviewBaseline(relative);
        }

        if (_relativePreview)
            return OffsetValue(_previewStart!, _shownStart!, value!);
        if (directUnderlying)
            return value;

        // Earlier keystrokes can change the displayed and underlying values used to apply this input.
        TValue underlying = GetEditingValue()!;
        return editedComponents is { } mask
            ? ReplaceUnderExpression(underlying, ShownValue.Value, value!, mask)
            : ReplaceUnderExpression(underlying, ShownValue.Value, value!);
    }

    private TValue? ApplyUnderlyingPreview(TValue? underlying)
    {
        if (HasExpression.Value)
        {
            TValue? accepted = SetCurrentValue(underlying);
            // Incremental controls continue from accepted input, not from the expression's result.
            _previewInput = _relativePreview ? OffsetValue(_shownStart!, _previewStart!, accepted!) : accepted;
            return ShownValue.Value;
        }

        _previewingExpression = false;
        return SetCurrentValue(underlying);
    }

    private void StartPreviewBaseline(bool relative)
    {
        _previewStart = GetEditingValue();
        _shownStart = ShownValue.Value;
        _relativePreview = relative;
    }

    // Also used by a combined editor, which owns the preview and commit for all its properties.
    internal TValue? SetCurrentValue(TValue? value)
    {
        if (!IsElementEditable)
            return GetEditingValue();
        BeginValuePreview();
        WriteValue(value);
        InvalidateFrameCache();
        return GetEditingValue();
    }

    public override void InsertKeyFrame(MediaTime keyTime)
    {
        if (Mirrors((editor, shift) => editor.InsertKeyFrame(keyTime + shift)))
            return;
        if (!IsElementEditable)
            return;
        if (GetAnimation() is not KeyFrameAnimation<TValue> kfAnimation)
            return;

        var keyframe = AnimationOperations.InsertKeyFrame(
            animation: kfAnimation,
            easing: null,
            keyTime: keyTime,
            logger: Logger,
            fallbackOwner: AnimationOwner,
            fallbackScene: EditingScene
        );
        Commit();

        if (keyframe == null)
            return;

        int index = kfAnimation.KeyFrames.IndexOf(keyframe);
        if (index >= 0)
        {
            KeyFrameIndex.Value = index;
        }
    }

    public override void RemoveKeyFrame(MediaTime keyTime)
    {
        if (Mirrors((editor, shift) => editor.RemoveKeyFrame(keyTime + shift)))
            return;
        if (IsDisposed || GetAnimation() is not KeyFrameAnimation<TValue> kfAnimation)
            return;
        // Check the keyframe itself: removing another one while it holds an easing that could not be
        // read leaves the element protected, so that removal would not be saved.
        if (
            AnimationOperations.FindKeyFrame(kfAnimation, keyTime, Logger, AnimationOwner, EditingScene)
                is not { } keyframe
            || !CanReplace(keyframe)
        )
            return;

        if (
            kfAnimation.KeyFrames.Count == 1
            && PropertyAdapter is IAnimatablePropertyAdapter<TValue> animatableProperty
        )
        {
            // Without a keyframe nothing is animated, so the property holds the value that the last one had.
            var value = (TValue?)ObjectRegeneration.CopyOwnedValue(keyframe.Value);
            if (!EqualityComparer<TValue>.Default.Equals(animatableProperty.GetValue(), value))
                animatableProperty.SetValue(value);
            animatableProperty.Animation = null;
        }
        else
        {
            AnimationOperations.RemoveKeyFrame(animation: kfAnimation, keyframe: keyframe, logger: Logger);
        }

        CompleteElementRepair();
        Commit();
    }

    public override void PrepareToEditAnimation()
    {
        if (Mirrors((editor, _) => editor.PrepareToEditAnimation()))
            return;
        if (SeparatedComponents.Value != null)
            return;
        if (!IsElementEditable)
            return;
        if (
            PropertyAdapter is IAnimatablePropertyAdapter<TValue> animatableProperty
            && animatableProperty.Animation is not KeyFrameAnimation<TValue>
        )
        {
            var newAnimation = new KeyFrameAnimation<TValue>();
            newAnimation.KeyFrames.Add(
                new KeyFrame<TValue>
                {
                    Value = { Value = animatableProperty.GetValue()! },
                    Easing = { Value = new SplineEasing() },
                    KeyTime = { Value = MediaTime.Zero },
                }
            );

            animatableProperty.Animation = newAnimation;
            Commit();
        }
    }

    internal override void StartAnimation(MediaTime keyTime)
    {
        if (Mirrors((editor, shift) => editor.StartAnimation(keyTime + shift)))
            return;
        if (SeparatedComponents.Value != null || !IsElementEditable)
            return;
        if (
            PropertyAdapter
            is not IAnimatablePropertyAdapter<TValue> { Animation: not KeyFrameAnimation<TValue> } property
        )
            return;

        TValue value = property.GetValue()!;
        var animation = new KeyFrameAnimation<TValue>();
        // The property holds the animation before its key is placed, as the key's time counts from the object's start.
        property.Animation = animation;
        if (
            AnimationOperations.InsertKeyFrame(animation, null, keyTime, Logger, AnimationOwner, EditingScene) is
            { } key
        )
            key.Value.Value = value;
        Commit();
    }

    internal override void EndAnimation()
    {
        if (Mirrors((editor, _) => editor.EndAnimation()))
            return;
        if (!IsElementEditable || !CanReplace(GetAnimation()))
            return;
        if (
            PropertyAdapter
            is not IAnimatablePropertyAdapter<TValue> { Animation: KeyFrameAnimation<TValue> animation } property
        )
            return;

        if (animation.KeyFrames is [.., KeyFrame<TValue> last])
            property.SetValue((TValue?)ObjectRegeneration.CopyOwnedValue(last.Value.Value));
        property.Animation = null;
        CompleteElementRepair();
        Commit();
    }

    public override void RemoveAnimation()
    {
        if (Mirrors((editor, _) => editor.RemoveAnimation()))
            return;
        if (!CanReplace(GetAnimation()))
            return;
        if (PropertyAdapter is IAnimatablePropertyAdapter<TValue> animatableProperty)
        {
            animatableProperty.Animation = null;
            CompleteElementRepair();
            Commit();
        }
    }

    public override bool SetExpression(string expressionString, [NotNullWhen(false)] out string? error)
    {
        if (MirrorsSetExpression(expressionString, out bool set, out error))
            return set;
        if (!CanSetExpression(out error))
        {
            return false;
        }
        if (PropertyAdapter is IExpressionPropertyAdapter<TValue> expressionProperty)
        {
            if (
                !TryParseExpression(
                    expressionProperty.Expression,
                    expressionString,
                    out IExpression<TValue>? newExpression,
                    out error
                )
            )
            {
                return false;
            }

            WriteExpression(newExpression);
        }

        error = null;
        return true;
    }

    internal override PropertyLinkExpressionWriter? CreateLinkExpressionWriter() =>
        PropertyAdapter is IExpressionPropertyAdapter<TValue> adapter
            ? new PropertyLinkExpressionWriter<TValue>(
                adapter,
                GetService(typeof(Element)) as Element,
                GetService(typeof(Scene)) as Scene,
                GetService(typeof(HistoryManager)) as HistoryManager
            )
            : null;

    // PropertyLinkExpressionWriter parses with this too, so a link parses as the editor would.
    internal static bool TryParseExpression(
        IExpression<TValue>? current,
        string expressionString,
        [NotNullWhen(true)] out IExpression<TValue>? expression,
        [NotNullWhen(false)] out string? error
    )
    {
        for (IExpression? expr = current; expr != null; expr = expr.Replaced)
        {
            if (expr is ICombinedValueExpression<TValue> combined)
            {
                return combined.TryParseSameContext(expressionString, out expression, out error);
            }
        }

        if (Expression.TryParse<TValue>(expressionString, out StringExpression<TValue>? plain, out error))
        {
            expression = plain;
            return true;
        }

        expression = null;
        return false;
    }

    // Sets an expression that another editor has parsed, keeping any animation below it.
    internal bool SetExpression(IExpression<TValue> expression, [NotNullWhen(false)] out string? error)
    {
        if (!CanSetExpression(out error))
        {
            return false;
        }

        WriteExpression(expression);
        return true;
    }

    // Setting an expression keeps the property's value and animation below it, so it only repairs a dropped value
    // when neither the kept value nor the kept animation still holds a recovery blocker.
    private bool CanSetExpression([NotNullWhen(false)] out string? error)
    {
        error = CanReplace(null, new object?[] { PropertyAdapter.GetValue(), GetAnimation() })
            ? null
            : MessageStrings.OperationFailed;
        return error == null;
    }

    private void WriteExpression(IExpression<TValue> expression)
    {
        if (PropertyAdapter is not IExpressionPropertyAdapter<TValue> expressionProperty)
            return;

        expressionProperty.Expression = expression;

        // An expression can replace a value that loading dropped.
        CompleteElementRepair();
        Commit();
    }

    public override void RemoveExpression()
    {
        if (Mirrors((editor, _) => editor.RemoveExpression()))
            return;
        if (!IsElementEditable)
            return;
        if (PropertyAdapter is IExpressionPropertyAdapter<TValue> expressionProperty)
        {
            expressionProperty.Expression = null;
            Commit();
        }
    }

    public override string? GetExpressionString()
    {
        if (PropertyAdapter is IExpressionPropertyAdapter<TValue> expressionProperty)
        {
            return expressionProperty.Expression?.ExpressionString;
        }

        return null;
    }
}
