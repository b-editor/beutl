using System.Text.Json.Nodes;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.PropertyEditors;
using Beutl.Graphics3D.Textures;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

public sealed class TextureSourceEditorViewModel : PropertyEditorViewModel
{
    public TextureSourceEditorViewModel(IPropertyAdapter<TextureSource?> property)
        : base(property)
    {
        Value = property.GetObservable().ToReadOnlyReactiveProperty().DisposeWith(Disposables);

        IsImageTextureSource = Value
            .Select(v => v is ImageTextureSource)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);

        IsDrawableTextureSource = Value
            .Select(v => v is DrawableTextureSource)
            .ToReadOnlyReactivePropertySlim()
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

        DrawableName = Value
            .Select(v => v as DrawableTextureSource)
            .Select(x => x?.Drawable.Value?.GetType())
            .CombineLatest(ObserveExtensionProvider(), (type, _) => GetDrawableDisplayName(type))
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);
    }

    public ReadOnlyReactiveProperty<TextureSource?> Value { get; }

    public ReadOnlyReactivePropertySlim<bool> IsImageTextureSource { get; }

    public ReadOnlyReactivePropertySlim<bool> IsDrawableTextureSource { get; }

    public ReadOnlyReactivePropertySlim<PropertiesEditorViewModel?> ChildContext { get; }

    public ReadOnlyReactivePropertySlim<string?> DrawableName { get; }

    public ReactivePropertySlim<bool> IsExpanded { get; } = new();

    private string GetDrawableDisplayName(Type? type)
    {
        if (type == null)
        {
            return Strings.CreateNew;
        }

        return this.GetService<LibraryService>()?.FindItem(type)?.DisplayName ?? type.Name;
    }

    private JsonObject? _pendingChildJson;

    private void AcceptChildren(PropertiesEditorViewModel? obj)
    {
        NestedEditorContextHelper.AcceptChildren(new ChildVisitor(this), null, obj);
        if (obj is not null && _pendingChildJson is { } pending)
        {
            _pendingChildJson = null;
            obj.ReadFromJson(pending);
        }
    }

    public override void Reset()
    {
        if (HasExpression.Value)
            return;
        if (GetDefaultValue() is { } defaultValue)
        {
            SetValue(Value.Value, (TextureSource?)defaultValue);
        }
    }

    public void SetValue(TextureSource? oldValue, TextureSource? newValue)
    {
        if (!CanReplace(oldValue, newValue))
            return;
        if (!EqualityComparer<TextureSource?>.Default.Equals(oldValue, newValue))
        {
            PropertyAdapter.SetValue(newValue);
            CompleteElementRepair();
            Commit();
        }
    }

    public void ChangeToImageTextureSource()
    {
        var oldValue = Value.Value;
        var newValue = new ImageTextureSource();
        SetValue(oldValue, newValue);
    }

    public void ChangeToDrawableTextureSource()
    {
        var oldValue = Value.Value;
        var newValue = new DrawableTextureSource();
        SetValue(oldValue, newValue);
    }

    public void ChangeToNull()
    {
        var oldValue = Value.Value;
        SetValue(oldValue, null);
    }

    public override void Accept(IPropertyEditorContextVisitor visitor)
    {
        base.Accept(visitor);
        if (visitor is IServiceProvider)
        {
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
    }
}
