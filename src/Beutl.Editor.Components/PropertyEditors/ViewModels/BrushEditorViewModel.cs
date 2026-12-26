using System.Text.Json.Nodes;
using Avalonia.Input;
using Beutl.Animation;
using Beutl.Controls;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;
using ExtensionGuard = Beutl.Api.Services.ExtensionGuard;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

public sealed class BrushEditorViewModel
    : PropertyEditorViewModel,
        IFallbackObjectViewModel,
        IObjectEditorCommands,
        ITargetPickerViewModel
{
    private IDisposable? _revoker;
    private IDisposable? _displayStopsRevoker;
    private Action? _update;
    private readonly ReactivePropertySlim<FontManager?> _fonts = new();
    private JsonObject? _pendingChildJson;

    public BrushEditorViewModel(IPropertyAdapter<Brush?> property)
        : base(property)
    {
        Value = property.GetObservable().ToReadOnlyReactiveProperty().DisposeWith(Disposables);

        AvaloniaBrush = new ReactiveProperty<Avalonia.Media.Brush?>();
        Brush? lastBrush = null;
        bool hasLastBrush = false;
        Value
            .CombineLatest(_fonts)
            .Subscribe(pair =>
            {
                var (v, fonts) = pair;
                // Only DrawableBrush uses fonts/decoders; skip redundant re-evaluation when Accept supplies FontManager.
                if (hasLastBrush && ReferenceEquals(v, lastBrush) && v is not DrawableBrush)
                    return;

                lastBrush = v;
                hasLastBrush = true;
                _revoker?.Dispose();
                _revoker = null;
                (AvaloniaBrush.Value, _revoker, _update) = v.ToAvaBrushSync(
                    ObservePreviewTime(v),
                    fonts,
                    ExtensionGuard.FindService<DecoderRegistry>(this)
                );
                ShowInSwatch(v);
            })
            .DisposeWith(Disposables);

        ChildContext = IsExpanded
            .Where(expanded => expanded)
            .Take(1)
            .SelectMany(_ => Value.CombineLatest(ObserveExtensionProvider()))
            .Select(t =>
                t.First != null
                    ? new PropertiesEditorViewModel(t.First, t.Second, PropertiesEditorViewModel.SurfaceOf(this))
                    : null
            )
            .DisposePreviousValue()
            .Do(AcceptChildren)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);

        CanCopy = Value
            .Select(v => v is Brush and not FallbackBrush)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);

        IsSolid = Value.Select(v => v is SolidColorBrush).ToReadOnlyReactivePropertySlim().DisposeWith(Disposables);

        IsLinearGradient = Value
            .Select(v => v is LinearGradientBrush)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);

        IsConicGradient = Value
            .Select(v => v is ConicGradientBrush)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);

        IsRadialGradient = Value
            .Select(v => v is RadialGradientBrush)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);

        IsPerlinNoise = Value
            .Select(v => v is PerlinNoiseBrush)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);

        IsDrawable = Value.Select(v => v is DrawableBrush).ToReadOnlyReactivePropertySlim().DisposeWith(Disposables);

        (IsFallback, ActualTypeName, FallbackMessage) = FallbackEditorHelper.ObserveFallbackInfo(Value, Disposables);

        (IsPresenter, CurrentTargetName) = PresenterEditorHelper.ObservePresenter<Brush>(Value, Disposables);
    }

    // The playhead, again at each edit of the color that a solid brush's color follows, as the brush raises none then.
    private IObservable<MediaTime> ObservePreviewTime(Brush? brush)
    {
        if (brush is not SolidColorBrush solid)
            return CurrentTime;

        IObservable<int> followedEdits = PropertyLinks
            .ObserveEdited(solid.Color)
            .Select(edited =>
                edited is null || ReferenceEquals(edited, solid.Color)
                    ? Observable.ReturnThenNever(0)
                    : Observable
                        .FromEventPattern(h => edited.Edited += h, h => edited.Edited -= h)
                        .Select(_ => 0)
                        .StartWith(0)
            )
            .Switch();
        return CurrentTime.CombineLatest(followedEdits, (time, _) => time);
    }

    // The swatch previews what the brush shows at the playhead. The picker shows the color an edit changes, which is
    // another keyframe's while the playhead is outside the time of its object.
    public ReactivePropertySlim<Avalonia.Media.Brush?> PickerBrush { get; } = new();

    private IDisposable FollowPickerColor(SolidColorBrush solid)
    {
        var picker = new Avalonia.Media.SolidColorBrush();
        return PropertyLinks
            .ObserveEdited(solid.Color)
            .Select(edited =>
                edited is IProperty<Color> color
                    ? AnimationOperations
                        .ObserveChanges(color)
                        .CombineLatest(
                            color.GetOwnerObject() is EngineObject owner
                                ? owner.TimeRange.GetObservable()
                                : Observable.ReturnThenNever(default(TimeRange)),
                            (_, _) => (IProperty<Color>?)color
                        )
                    : Observable.ReturnThenNever<IProperty<Color>?>(null)
            )
            .Switch()
            .CombineLatest(CurrentTime, (color, time) => (color, time))
            .ObserveOnUIDispatcher()
            .Subscribe(pair =>
            {
                Color? value =
                    pair.color is { } color && FindColorAnimation(color) is { } animation
                        ? AnimationOperations.GetEditingValue<Color>(animation, pair.time, FindScene(color))
                        : null;
                if (value is { } edited)
                    picker.Color = edited.ToAvaColor();
                PickerBrush.Value = value.HasValue ? picker : AvaloniaBrush.Value;
            });
    }

    // What animates color, or null while it has no keyframes.
    private static IPropertyAnimation? FindColorAnimation(IProperty<Color> color) =>
        color.GetPropertyAnimation() switch
        {
            IComponentAnimation<Color> components => components,
            KeyFrameAnimation<Color> { KeyFrames.Count: > 0 } keyFrames => keyFrames,
            _ => null,
        };

    // The scene whose frames the keyframes of color go on.
    private Scene? FindScene(IProperty<Color> color) =>
        (color.GetOwnerObject() as IHierarchical)?.FindHierarchicalParent<Scene>() ?? EditingScene;

    private void ShowInSwatch(Brush? brush)
    {
        _displayStopsRevoker?.Dispose();
        _displayStopsRevoker = null;
        DisplayStops.Value = null;
        PickerBrush.Value = AvaloniaBrush.Value;
        if (brush is SolidColorBrush solid)
            _displayStopsRevoker = FollowPickerColor(solid);
        if (brush is not GradientBrush gradient)
        {
            SwatchBrush.Value = AvaloniaBrush.Value;
            return;
        }

        Avalonia.Media.GradientBrush swatch = gradient switch
        {
            ConicGradientBrush => new Avalonia.Media.ConicGradientBrush(),
            RadialGradientBrush => new Avalonia.Media.RadialGradientBrush(),
            _ => new Avalonia.Media.LinearGradientBrush(),
        };
        SwatchBrush.Value = swatch;
        _displayStopsRevoker = gradient.ObserveDisplayStops(CurrentTime, stops =>
        {
            swatch.GradientStops = stops;
            DisplayStops.Value = stops;
        });
    }

    private void AcceptChildren(PropertiesEditorViewModel? obj)
    {
        NestedEditorContextHelper.AcceptChildren(new ChildVisitor(this), null, obj);
        if (obj is not null && _pendingChildJson is { } pending)
        {
            _pendingChildJson = null;
            obj.ReadFromJson(pending);
        }
    }

    public ReadOnlyReactiveProperty<Brush?> Value { get; }

    public ReactiveProperty<Avalonia.Media.Brush?> AvaloniaBrush { get; }

    public ReactiveProperty<Avalonia.Media.Brush?> SwatchBrush { get; } = new();

    public ReactiveProperty<Avalonia.Media.GradientStops?> DisplayStops { get; } = new();

    public ReadOnlyReactivePropertySlim<PropertiesEditorViewModel?> ChildContext { get; }

    public IReadOnlyReactiveProperty<bool> CanCopy { get; }

    public ReactivePropertySlim<bool> CanPaste { get; } = new();

    public IReadOnlyReactiveProperty<bool> CanSaveAsTemplate => CanCopy;

    Type? IObjectEditorCommands.TemplateBaseType => typeof(Brush);

    DataFormat<string>? IObjectEditorCommands.PasteFormat => BeutlDataFormats.Brush;

    public ReadOnlyReactivePropertySlim<bool> IsSolid { get; }

    public ReadOnlyReactivePropertySlim<bool> IsLinearGradient { get; }

    public ReadOnlyReactivePropertySlim<bool> IsConicGradient { get; }

    public ReadOnlyReactivePropertySlim<bool> IsRadialGradient { get; }

    public ReadOnlyReactivePropertySlim<bool> IsPerlinNoise { get; }

    public ReadOnlyReactivePropertySlim<bool> IsDrawable { get; }

    public ReadOnlyReactivePropertySlim<bool> IsPresenter { get; }

    public ReadOnlyReactivePropertySlim<string?> CurrentTargetName { get; }

    public ReactivePropertySlim<bool> IsExpanded { get; } = new();

    public IReadOnlyReactiveProperty<bool> IsFallback { get; }

    public IReadOnlyReactiveProperty<string> ActualTypeName { get; }

    public IReadOnlyReactiveProperty<string> FallbackMessage { get; }

    public IObservable<string?> GetJsonString() => FallbackHelper.GetFallbackJson(Value);

    public void SetJsonString(string? str)
    {
        Brush? previous = GetEditingValue();
        SetValue(previous, FallbackHelper.DeserializeInstance<Brush>(str));
    }

    public void UpdateBrushPreview()
    {
        _update?.Invoke();
    }

    public override void Reset()
    {
        if (HasExpression.Value)
            return;
        if (GetDefaultValue() is { } defaultValue)
        {
            SetValue(GetEditingValue(), (Brush?)defaultValue);
        }
    }

    public void SetValue(Brush? oldValue, Brush? newValue)
    {
        SetValue(oldValue, newValue, null);
    }

    private void SetValue(Brush? oldValue, Brush? newValue, string? commandName)
    {
        if (!CanReplace(oldValue, newValue))
            return;
        if (!EqualityComparer<Brush>.Default.Equals(oldValue, newValue))
        {
            WriteEditingValue((IPropertyAdapter<Brush?>)PropertyAdapter, newValue);
            CompleteElementRepair();
            Commit(commandName);
        }
    }

    private Brush? GetEditingValue() => ReadEditingValue((IPropertyAdapter<Brush?>)PropertyAdapter);

    public ICoreSerializable? GetCopyTarget() => Value.Value is Brush brush and not FallbackBrush ? brush : null;

    public ICoreSerializable? GetTemplateTarget() => GetCopyTarget();

    public bool ApplyTemplate(ObjectTemplateItem template)
    {
        // SetValue checks the value it replaces.
        if (!CanReplaceContent)
            return false;
        if (template.CreateInstance() is not Brush instance)
            return false;
        IsExpanded.Value = true;
        SetValue(GetEditingValue(), instance, CommandNames.ApplyTemplate);
        return true;
    }

    public bool TryPasteJson(string json)
    {
        // SetValue checks the value it replaces.
        if (!CanReplaceContent)
            return false;
        if (!CoreObjectClipboard.TryDeserializeJson<Brush>(json, out var pasted))
            return false;

        IsExpanded.Value = true;
        SetValue(GetEditingValue(), pasted, CommandNames.PasteObject);
        return true;
    }

    public void SetColor(Color oldValue, Color newValue)
    {
        if (FindEditedColor() is null)
            return;

        WriteColor(newValue);
        Commit();
    }

    // Previews value until Commit or EndPreview, and all of it goes to the keyframe that the first value went to. Each of
    // several elements takes it through its own editor, but not in a color outside the element that its brush follows.
    internal void WriteColor(Color value)
    {
        if (
            Mirrors(
                (editor, _) =>
                {
                    var brush = (BrushEditorViewModel)editor;
                    if (
                        brush.FindEditedColor() is { } edited
                        && (brush == this || FindElement(edited) == brush.GetService<Element>())
                    )
                        brush.WriteOwnColor(edited, value);
                },
                commit: false
            )
        )
        {
            return;
        }

        if (FindEditedColor() is { } color)
            WriteOwnColor(color, value);
    }

    private void WriteOwnColor(IProperty<Color> color, Color value)
    {
        BeginPreview();
        if (FindColorAnimation(color) is { } animation)
            AnimationOperations.SetEditingValue(
                animation,
                value,
                CurrentTimeValue,
                AddedKeyFrames,
                Logger,
                FindScene(color)
            );
        else
            color.Value = value;
    }

    // The color the swatch edits: the brush's own, or the one at the end of its links, as the color's own row edits. Null
    // while the links end nowhere or what they lead to is locked.
    internal IProperty<Color>? FindEditedColor() =>
        IsElementEditable
        && Value.Value is SolidColorBrush solid
        && PropertyLinks.FindEdited(solid.Color) is IProperty<Color> color
        && ElementEditability.IsEditable(FindElement(color))
            ? color
            : null;

    private static Element? FindElement(IProperty<Color> color) =>
        (color.GetOwnerObject() as IHierarchical)?.FindHierarchicalParent<Element>(includeSelf: true);

    public void InsertGradientStop(int index, GradientStop item) =>
        GradientStopEdits.Insert(this, (Value.Value as GradientBrush)?.GradientStops, index, item);

    public void RemoveGradientStop(int index) =>
        GradientStopEdits.Remove(this, (Value.Value as GradientBrush)?.GradientStops, index);

    public void ConfirmeGradientStop(int oldIndex, int newIndex) =>
        GradientStopEdits.Confirm(this, (Value.Value as GradientBrush)?.GradientStops, oldIndex, newIndex);

    // These check the part they replace, not the whole brush: replacing the drawable while the brush's
    // transform could not be loaded leaves the element protected, so that change would not be saved.
    public void ChangeDrawableType(Type type) => ChangeDrawableType(type, null);

    public void ChangeDrawableType(Type type, string? libraryItemId)
    {
        if (IsDisposed || Value.Value is not Media.DrawableBrush drawable)
            return;
        if (!CanReplace(drawable.Drawable.Value))
            return;
        if (
            LibraryItemFactory.CreateInstance(this.GetService<LibraryService>(), libraryItemId, type)
            is Drawable instance
        )
        {
            drawable.Drawable.Value = instance;
            CompleteElementRepair();
            Commit();
        }
    }

    public void SetTarget(Brush? target)
    {
        if (IsDisposed || Value.Value is not IPresenter<Brush> presenter)
            return;
        if (!CanReplace(presenter.Target.Value))
            return;
        PresenterEditorHelper.AssignTarget(presenter, target);
        CompleteElementRepair();
        Commit();
    }

    void ITargetPickerViewModel.SetTarget(CoreObject? target) => SetTarget(target as Brush);

    public void SetDrawableTarget(Drawable? target)
    {
        if (IsDisposed)
            return;
        // A kept brush has only its drawable, or the target of its drawable presenter, replaced.
        object? replaced = Value.Value switch
        {
            DrawableBrush { Drawable.Value: DrawablePresenter current } => current.Target.Value,
            DrawableBrush kept => kept.Drawable.Value,
            var brush => brush,
        };
        if (!CanReplace(replaced))
            return;

        if (Value.Value is not DrawableBrush drawableBrush)
        {
            drawableBrush = new DrawableBrush();
            PropertyAdapter.SetValue(drawableBrush);
        }

        if (drawableBrush.Drawable.Value is not DrawablePresenter presenter)
        {
            presenter = new DrawablePresenter();
            drawableBrush.Drawable.Value = presenter;
        }

        PresenterEditorHelper.AssignTarget(presenter, target);

        CompleteElementRepair();
        Commit();
    }

    public IReadOnlyList<TargetObjectInfo> GetAvailableTargets() =>
        TargetObjectSearchHelper.GetAvailableTargets<Brush>(this);

    public IReadOnlyList<TargetObjectInfo> GetAvailableDrawableTargets() =>
        TargetObjectSearchHelper.GetAvailableTargets<Drawable>(this);

    public override void Accept(IPropertyEditorContextVisitor visitor)
    {
        base.Accept(visitor);
        if (visitor is IServiceProvider)
        {
            _fonts.Value = this.GetService<FontManager>();
            AcceptChildren(ChildContext.Value);
        }
    }

    public override void ReadFromJson(JsonObject json)
    {
        base.ReadFromJson(json);
        _pendingChildJson = NestedEditorContextHelper.ReadLazyNestedJson(json, IsExpanded, () => ChildContext.Value);
    }

    public override void WriteToJson(JsonObject json)
    {
        base.WriteToJson(json);
        NestedEditorContextHelper.WriteLazyNestedJson(json, IsExpanded.Value, ChildContext.Value, _pendingChildJson);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        ChildContext.Value?.Dispose();
        _revoker?.Dispose();
        _displayStopsRevoker?.Dispose();
    }
}
