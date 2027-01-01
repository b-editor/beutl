using System.Text.Json.Nodes;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.SceneInputs.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Graphics;
using Beutl.Graphics3D.Textures;
using Beutl.Media.Source;
using Beutl.Serialization;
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
        Value = property.GetObservable()
            .ToReadOnlyReactiveProperty()
            .DisposeWith(Disposables);

        IsImageTextureSource = Value.Select(v => v is ImageTextureSource)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);

        IsDrawableTextureSource = Value.Select(v => v is DrawableTextureSource)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);

        ChildContext = IsExpanded
            .Where(expanded => expanded)
            .Take(1)
            .SelectMany(_ => Value.CombineLatest(ObserveExtensionProvider()))
            .Select(t => t.First != null ? new PropertiesEditorViewModel(t.First, t.Second, PropertiesEditorViewModel.SurfaceOf(this)) : null)
            .DisposePreviousValue()
            .Do(AcceptChildren)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);

        DrawableName = Value.Select(v => (v as DrawableTextureSource)?.Drawable.GetObservable() ?? Observable.ReturnThenNever<Drawable?>(null))
            .Switch()
            .Select(drawable => drawable?.GetType())
            .CombineLatest(ObserveExtensionProvider(), (type, _) => GetDrawableDisplayName(type))
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);

        ImageFile = Value.Select(v => (v as ImageTextureSource)?.Source.GetObservable() ?? Observable.ReturnThenNever<ImageSource?>(null))
            .Switch()
            .ObserveLocalPath()
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);

        ContentName = ImageFile.CombineLatest(Value, DrawableName, ValueDifference, (file, value, drawable, difference) =>
                difference is not null ? Strings.PropertyPanel_Mixed
                : file is not null ? Path.GetFileName(file)
                : value is DrawableTextureSource ? drawable
                : value is null ? null : TypeDisplayHelpers.GetLocalizedName(value.GetType()))
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);
    }

    public ReadOnlyReactiveProperty<TextureSource?> Value { get; }

    public ReadOnlyReactivePropertySlim<bool> IsImageTextureSource { get; }

    public ReadOnlyReactivePropertySlim<bool> IsDrawableTextureSource { get; }

    public ReadOnlyReactivePropertySlim<PropertiesEditorViewModel?> ChildContext { get; }

    public ReadOnlyReactivePropertySlim<string?> DrawableName { get; }

    // The file of the picture, or null while there is none.
    public ReadOnlyReactivePropertySlim<string?> ImageFile { get; }

    // What the texture is called: its file, or what it draws. Null while there is none, and mixed while the elements have others.
    public ReadOnlyReactivePropertySlim<string?> ContentName { get; }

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
        if (HasExpression.Value) return;
        // There is no texture by default.
        SetValue(Value.Value, GetDefaultValue() as TextureSource);
    }

    public void SetValue(TextureSource? oldValue, TextureSource? newValue)
    {
        if (!CanReplace(oldValue, newValue)) return;
        if (!EqualityComparer<TextureSource?>.Default.Equals(oldValue, newValue))
        {
            PlacedSceneInputEdits.Prepare(this);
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

    public void ChooseImage(string path)
    {
        var source = new ImageSource();
        source.ReadFrom(UriHelper.CreateFromPath(path));
        SetValue(Value.Value, new ImageTextureSource { Source = { Value = source } });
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
