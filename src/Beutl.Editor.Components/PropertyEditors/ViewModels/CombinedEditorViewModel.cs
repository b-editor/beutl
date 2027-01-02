using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using Beutl.Animation;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

// The row of the two or three properties that CombinedEditorAttribute joins, shown as the one TValue they make and edited
// as TEdit. Each property keeps its own value and keyframes: an editor of each reads and writes the values, and the row's
// keyframe commands run on all of them. While PropertyPair says they stand apart the row cannot stand for them, so each
// takes a row of its own.
public sealed class CombinedEditorViewModel<T, TValue, TEdit> : VectorEditorViewModel<TValue, T, TEdit>, ICombinedEditor
    where T : struct, INumber<T>
    where TValue : struct
    where TEdit : struct
{
    private const string KeepsSeparatedKey = "KeepsSeparated";
    // Apart from KeepsSeparated, which earlier versions saved as false for every row, chosen or not.
    private const string ChosenSeparationKey = "ChosenSeparation";

    private readonly CombinedPropertyAdapter<T, TValue> _adapter;
    private readonly ReactivePropertySlim<IReadOnlyList<IPropertyAdapter>?> _separatedProperties = new();
    private readonly ReactivePropertySlim<bool> _hasUnusedComponent = new();
    private IServiceProvider? _services;

    internal CombinedEditorViewModel(IReadOnlyList<IAnimatablePropertyAdapter<T>> properties,
        Func<TValue, TEdit> toEdit, Func<TEdit, TValue> fromEdit)
        : this(new CombinedPropertyAdapter<T, TValue>(properties), toEdit, fromEdit)
    {
    }

    private CombinedEditorViewModel(
        CombinedPropertyAdapter<T, TValue> adapter, Func<TValue, TEdit> toEdit, Func<TEdit, TValue> fromEdit)
        : base(adapter, toEdit, fromEdit, [.. adapter.Properties.Select(ValueHeader)])
    {
        _adapter = adapter;
        IsSize = typeof(TValue) == typeof(Graphics.Size) || typeof(TValue) == typeof(Media.PixelSize);
        Disposables.Add(adapter);
        CanUnseparateComponents = CanEditProperty
            .CombineLatest(adapter.Pair.CanStandAsOne, _hasUnusedComponent,
                (canEdit, canShareRow, hasUnused) => canEdit && canShareRow && !hasUnused)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(Disposables);
        _hasUnusedComponent.AddTo(Disposables);
        _separatedProperties.AddTo(Disposables);
        // One row cannot leave out a property that other settings leave without an effect.
        IObservable<bool>[] usages = [.. adapter.Components.Select(component => ((IOptionalEditor)component).HasContent).OfType<IObservable<bool>>()];
        if (usages.Length > 0)
        {
            usages.CombineLatest(used => used.Contains(false))
                .DistinctUntilChanged()
                .Subscribe(hasUnused =>
                {
                    _hasUnusedComponent.Value = hasUnused;
                    ShowSeparation();
                })
                .AddTo(Disposables);
        }
        ShowSeparation();
        // After the edit that changed this, which can be running in the editor of a row that showing this replaces.
        adapter.IsSeparated.Skip(1)
            .Subscribe(_ => Dispatcher.UIThread.Post(ShowSeparation))
            .AddTo(Disposables);
    }

    // An editor of each property, in their order.
    internal IReadOnlyList<NumberEditorViewModel<T>> Components => _adapter.Components;

    internal override IReadOnlyList<IPropertyAdapter> EditedProperties => _adapter.Properties;

    internal override IObservable<IReadOnlyList<IPropertyAdapter>?> SeparatedProperties => _separatedProperties;

    internal override bool IsSeparated => _separatedProperties.Value is not null;

    void ICombinedEditor.JoinForCommand(bool joins) => _adapter.JoinForCommand(joins);

    internal override bool CanLinkToSceneInput() => !_adapter.IsSeparated.Value && base.CanLinkToSceneInput();

    // Each property has a name of its own, so its row needs none above it, unless the host named the two together, and its
    // menu joins the two again. In a node each has an input port of its own and stays apart.
    internal override bool ShowsSeparatedHeader => RowName is not null;

    internal override bool UnseparatesFromNestedEditors => !ShowsSeparatedHeader && !_adapter.IsInNode.Value;

    internal override string? ExpressionError
        => _adapter.Components.Select(component => component.ExpressionError).FirstOrDefault(error => error != null);

    internal override string ExpressionExample => _adapter.Pair.ExpressionExample;

    internal override IAnimatablePropertyAdapter InlineProperty => _adapter.Pair;

    public override bool CanSeparateComponents => true;

    public override IReadOnlyReactiveProperty<bool> CanUnseparateComponents { get; }

    public override string UnseparateComponentsDescription => Strings.UnseparateComponents_SameTiming;

    // Only the view changes: the properties were separate all along, so this takes no history entry.
    public override void SeparateComponents()
    {
        _adapter.Pair.SetKeepsSeparated(true);
        ShowSeparation();
    }

    public override void UnseparateComponents()
    {
        if (!CanUnseparateComponents.Value) return;

        _adapter.Pair.SetKeepsSeparated(false);
        ShowSeparation();
    }

    // The row's commands run on the row of each other element too, so that its two properties change together there.
    public override void InsertKeyFrame(MediaTime keyTime)
    {
        if (Mirrors((editor, shift) => editor.InsertKeyFrame(keyTime + shift))) return;
        EditAll(editor => editor.InsertKeyFrame(keyTime));
    }

    // Through the joined keyframes: an editor of each property would fit that property's next easing to what remains, and
    // the properties would then differ.
    public override void RemoveKeyFrame(MediaTime keyTime)
    {
        if (Mirrors((editor, shift) => editor.RemoveKeyFrame(keyTime + shift))) return;
        if (!IsElementEditable || GetAnimation() is not { } animation
            || AnimationOperations.FindKeyFrame(animation, keyTime, Logger, AnimationOwner, EditingScene) is not { } keyFrame)
        {
            return;
        }

        if (animation.KeyFrames.Count == 1)
        {
            // Each property ends its own animation and keeps the value its keyframe had.
            EditAll(editor => editor.RemoveKeyFrame(keyTime));
            return;
        }

        AnimationOperations.RemoveKeyFrame(animation, keyFrame, Logger);
        Commit();
    }

    public override void PrepareToEditAnimation()
    {
        if (Mirrors((editor, _) => editor.PrepareToEditAnimation())) return;
        EditAll(editor => editor.PrepareToEditAnimation());
    }

    public override void RemoveAnimation()
    {
        if (Mirrors((editor, _) => editor.RemoveAnimation())) return;
        EditAll(editor => editor.RemoveAnimation());
    }

    internal override void StartAnimation(MediaTime keyTime)
    {
        if (Mirrors((editor, shift) => editor.StartAnimation(keyTime + shift))) return;
        EditAll(editor => editor.StartAnimation(keyTime));
    }

    internal override void EndAnimation()
    {
        if (Mirrors((editor, _) => editor.EndAnimation())) return;
        EditAll(editor => editor.EndAnimation());
    }

    public override string? GetExpressionString() => (_adapter.Expression as IComponentExpression)?.Source;

    // One expression, which returns a value with a component for each property.
    public override bool SetExpression(string expressionString, [NotNullWhen(false)] out string? error)
    {
        if (MirrorsSetExpression(expressionString, out bool set, out error))
            return set;
        if (!_adapter.Pair.TryParseExpression(expressionString, out IExpression<T>[]? expressions, out error))
            return false;

        string? failure = null;
        _adapter.EditAll(() =>
        {
            foreach ((NumberEditorViewModel<T> component, IExpression<T> expression) in _adapter.Components.Zip(expressions))
            {
                if (!component.SetExpression(expression, out failure)) break;
            }
        });
        // The row stays one after the expression goes, as the user set it here.
        if (failure == null && _adapter.Pair.FollowsDefaultSeparation) _adapter.Pair.SetKeepsSeparated(false);
        Commit();
        error = failure;
        return failure == null;
    }

    // The row's expression is over the keyframes of all of its properties already.
    internal override bool SetOwnExpression(string expressionString, [NotNullWhen(false)] out string? error)
        => SetExpression(expressionString, out error);

    public override void RemoveExpression()
    {
        if (Mirrors((editor, _) => editor.RemoveExpression())) return;
        EditAll(editor => editor.RemoveExpression());
    }

    // One set of keyframes, at the same times and with the same easings, so that the properties keep sharing the row.
    private protected override ExpressionConversion? PrepareConversion()
        => PrepareConversion<T>([.. EngineProperties.OfType<AnimatableProperty<T>>()], animations =>
        {
            _adapter.EditAll(() =>
            {
                foreach ((NumberEditorViewModel<T> component, KeyFrameAnimation<T> animation) in Components.Zip(animations))
                    component.ReplaceExpression(animation);
            });
            Commit();
        });

    public override void Accept(IPropertyEditorContextVisitor visitor)
    {
        base.Accept(visitor);
        if (IsDisposed || visitor is not IServiceProvider services) return;

        _services = services;
        var child = new ChildVisitor(this);
        foreach (NumberEditorViewModel<T> component in _adapter.Components)
            component.Accept(child);
        // Each property of an object in a node has an input port of its own, which needs a row of its own.
        _adapter.IsInNode.Value = services.GetService<IPropertyEditorControlHost>() != null;
        ShowSeparation();
    }

    public override object? GetService(Type serviceType)
    {
        // The properties belong to the object that holds this row, so a host follows them from there.
        return serviceType == typeof(IPropertyEditorControlHost)
            ? _services?.GetService(serviceType)
            : base.GetService(serviceType);
    }

    public override void ReadFromJson(JsonObject json)
    {
        if (json.TryGetPropertyValueAsJsonValue(SeparationKey, out bool keepsSeparated))
        {
            _adapter.Pair.RestoreSeparation(keepsSeparated);
            ShowSeparation();
        }
        // Earlier versions saved true only for a row that the user separated.
        else if (json.TryGetPropertyValueAsJsonValue(KeepsSeparatedKey, out bool wasSeparated) && wasSeparated)
        {
            _adapter.Pair.RestoreSeparation(true);
            ShowSeparation();
        }
    }

    public override void WriteToJson(JsonObject json)
    {
        if (_adapter.Pair.FollowsDefaultSeparation) return;
        json[SeparationKey] = _adapter.Pair.KeepsSeparated.Value;
    }

    private string SeparationKey => _adapter.Pair.IsSeparatedByDefault ? ChosenSeparationKey : KeepsSeparatedKey;

    // The properties take the edit at the time it began, also those that its first values leave alone.
    internal override void BeginPreview()
    {
        base.BeginPreview();
        foreach (NumberEditorViewModel<T> component in _adapter.Components)
            component.BeginValuePreview();
    }

    private protected override void EndOwnPreview(bool confirmed)
    {
        _adapter.EndPreview(confirmed);
        base.EndOwnPreview(confirmed);
    }

    private void ShowSeparation()
    {
        if (!IsDisposed)
            _separatedProperties.Value = _adapter.IsSeparated.Value || _hasUnusedComponent.Value ? EditedProperties : null;
    }

    private void EditAll(Action<PropertyEditorViewModel> edit)
    {
        if (IsDisposed) return;

        _adapter.EditAll(() =>
        {
            foreach (NumberEditorViewModel<T> component in _adapter.Components)
                edit(component);
        });
        Commit();
    }

    // The axis or dimension the property's name ends with, as the row already names what it is: "Scale X" shows as "X".
    private static string ValueHeader(IPropertyAdapter property)
    {
        string name = property.GetEngineProperty()!.Name;
        if (name.EndsWith("Width", StringComparison.Ordinal)) return Strings.Width;
        if (name.EndsWith("Height", StringComparison.Ordinal)) return Strings.Height;
        if (name.EndsWith('X')) return "X";
        if (name.EndsWith('Y')) return "Y";
        if (name.EndsWith('Z')) return "Z";
        return property.DisplayName;
    }
}

internal interface ICombinedEditor
{
    // For an editor that no control shows: its commands treat the properties as one whenever they can stand as one, while
    // whatever shows them keeps them as they are.
    void JoinForCommand(bool joins);
}

// The properties as the one value of the row, which is PropertyPair unless the row is in a node.
internal sealed class CombinedPropertyAdapter<T, TValue>
    : IPropertyAdapter<TValue>, IAnimatablePropertyAdapter, IExpressionPropertyAdapter, IJoinedPropertyAdapter, IDisposable
    where T : struct, INumber<T>
    where TValue : struct
{
    private readonly IAnimatablePropertyAdapter<T> _first;
    private readonly CompositeDisposable _subscriptions = [];
    private readonly ReactivePropertySlim<bool> _isSeparated = new();
    private readonly ReactivePropertySlim<bool> _joinsForCommand = new();

    public CombinedPropertyAdapter(IReadOnlyList<IAnimatablePropertyAdapter<T>> properties)
    {
        _first = properties[0];
        Properties = properties;
        Pair = (PropertyPair<T, TValue>)PropertyPair.Find(_first)!;
        Components = [.. properties.Select(property => new NumberEditorViewModel<T>(property))];
        Pair.IsSeparated.Subscribe(_ => Update()).AddTo(_subscriptions);
        IsInNode.Subscribe(_ => Update()).AddTo(_subscriptions);
        Pair.CanStandAsOne.Subscribe(_ => Update()).AddTo(_subscriptions);
    }

    public void JoinForCommand(bool joins)
    {
        if (_subscriptions.IsDisposed || _joinsForCommand.Value == joins) return;

        Pair.JoinForCommand(joins);
        _joinsForCommand.Value = joins;
        Update();
    }

    public PropertyPair<T, TValue> Pair { get; }

    public IReadOnlyList<IPropertyAdapter> Properties { get; }

    // These read and write the values, so that a value goes where its property's own editor would put it.
    public IReadOnlyList<NumberEditorViewModel<T>> Components { get; }

    public ReactivePropertySlim<bool> IsInNode { get; } = new();

    public IReadOnlyReactiveProperty<bool> IsSeparated => _isSeparated;

    public Type ImplementedType => _first.ImplementedType;

    // What the row's hover text names; the value of each editor is one of these.
    public Type PropertyType => typeof(T);

    public string DisplayName => Pair.DisplayName;

    public string? Description => _first.Description;

    public bool IsReadOnly => Properties.Any(property => property.IsReadOnly);

    // The row's commands replace each property's keyframes through its editor.
    public IKeyFrameAnimation? Animation
    {
        get => _isSeparated.Value ? null : _joinsForCommand.Value ? Pair.CommandAnimation.Value : Pair.Animation;
        set => throw new NotSupportedException();
    }

    public IObservable<IKeyFrameAnimation?> ObserveAnimation => PropertyPair.NullWhile(_isSeparated, _joinsForCommand
        .Select(joins => joins ? Pair.CommandAnimation : Pair.ObserveAnimation).Switch());

    // The row's commands replace each property's expression through its editor.
    public IExpression? Expression
    {
        get => _isSeparated.Value ? null : _joinsForCommand.Value ? Pair.CommandExpression : Pair.Expression;
        set => throw new NotSupportedException();
    }

    public bool HasExpression => Expression != null;

    public IObservable<IExpression?> ObserveExpression => PropertyPair.NullWhile(_isSeparated, _joinsForCommand
        .Select(joins => joins ? Pair.ObserveCommandExpression : Pair.ObserveExpression).Switch());

    public IObservable<bool> ObserveIsLinked
        => _isSeparated
            .Select(separated => separated
                ? Observable.Return(false)
                : Properties
                    .Select(property => ((IExpressionPropertyAdapter)property).ObserveExpression
                        .Select(_ => PropertyLinks.IsLinked(property.GetEngineProperty())))
                    .CombineLatest(links => links.All(linked => linked)))
            .Switch();

    Attribute[] IPropertyAdapter.GetAttributes() => _first.GetAttributes();

    public object? GetDefaultValue()
        => PropertyPair.DefaultValues<T>(Properties) is { } values ? PropertyPair<T, TValue>.Compose(values) : null;

    public TValue GetValue()
        => PropertyPair<T, TValue>.Compose([.. Components.Select(component => component.GetEditingValue())]);

    // Writes the properties that value changes. Where that adds a keyframe to one of them, the others get one at the same
    // time, as they share the row only while their keyframes lie at the same times.
    public void SetValue(TValue value)
    {
        T[] values = [.. Components.Select((_, i) => PropertyPair<T, TValue>.Component(value, i))];
        bool[] changes = [.. Components.Select((component, i) => component.GetEditingValue() != values[i])];
        if (!changes.Contains(true)) return;

        Pair.BeginEdit();
        try
        {
            for (int i = 0; i < Components.Count; i++)
            {
                if (changes[i]) Components[i].SetCurrentValue(values[i]);
                else if (!_isSeparated.Value) Components[i].AddEditedKeyFrame();
            }

            // In one row they share the easing of each keyframe, so each editor's own fit is not theirs.
            if (!_isSeparated.Value) AddedKeyFrames.FitEasingsTogether([.. Components.Select(component => component.AddedKeyFrames)]);
        }
        finally
        {
            Pair.EndEdit();
        }
    }

    // Ends the edit that the properties' editors preview for the row. The keyframes it added go together, when none of them
    // changed anything.
    public void EndPreview(bool confirmed)
    {
        bool keepsAll = !_isSeparated.Value && Components.Any(component => !component.AddedKeyFrames.AreUnchanged);
        Pair.BeginEdit();
        try
        {
            foreach (NumberEditorViewModel<T> component in Components)
                component.EndPreview(confirmed && !keepsAll);
        }
        finally
        {
            Pair.EndEdit();
        }
    }

    public IObservable<TValue> GetObservable()
        => Components.Select(component => component.EditValue)
            .CombineLatest(values => PropertyPair<T, TValue>.Compose([.. values]));

    public void EditAll(Action edit)
    {
        Pair.BeginEdit();
        foreach (NumberEditorViewModel<T> component in Components)
            component.DefersCommit = true;
        try
        {
            edit();
        }
        finally
        {
            foreach (NumberEditorViewModel<T> component in Components)
                component.DefersCommit = false;
            Pair.EndEdit();
        }
    }

    public void Dispose()
    {
        JoinForCommand(false);
        _subscriptions.Dispose();
        foreach (NumberEditorViewModel<T> component in Components)
            component.Dispose();
        IsInNode.Dispose();
        _joinsForCommand.Dispose();
        _isSeparated.Dispose();
    }

    private void Update()
    {
        if (!_subscriptions.IsDisposed)
            _isSeparated.Value = (_joinsForCommand.Value ? !Pair.CanStandAsOne.Value : Pair.IsSeparated.Value) || IsInNode.Value;
    }
}
