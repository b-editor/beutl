using System.Text.Json.Nodes;
using Avalonia.Input;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.SceneInputs.ViewModels;
using Beutl.Graphics.Effects;
using Beutl.Serialization;
using Reactive.Bindings;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

public enum DispMapTransformType
{
    Null,
    Translate,
    Rotation,
    Scale
}

public sealed class DisplacementMapTransformEditorViewModel : ValueEditorViewModel<DisplacementMapTransform?>, IObjectEditorCommands
{
    private static DispMapTransformType GetTransformType(DisplacementMapTransform? obj)
    {
        return obj switch
        {
            DisplacementMapTranslateTransform => DispMapTransformType.Translate,
            DisplacementMapRotationTransform => DispMapTransformType.Rotation,
            DisplacementMapScaleTransform => DispMapTransformType.Scale,
            _ => DispMapTransformType.Null
        };
    }

    private static DisplacementMapTransform? CreateTransform(DispMapTransformType type)
    {
        return type switch
        {
            DispMapTransformType.Translate => new DisplacementMapTranslateTransform(),
            DispMapTransformType.Rotation => new DisplacementMapRotationTransform(),
            DispMapTransformType.Scale => new DisplacementMapScaleTransform(),
            _ => null
        };
    }

    public DisplacementMapTransformEditorViewModel(IPropertyAdapter<DisplacementMapTransform?> property)
        : base(property)
    {
        CanCopy = Value.Select(v => v is DisplacementMapTransform)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);

        TransformType = Value.Select(GetTransformType)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);

        IsTranslate = TransformType.Select(v => v == DispMapTransformType.Translate)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);

        IsRotation = TransformType.Select(v => v == DispMapTransformType.Rotation)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);

        IsScale = TransformType.Select(v => v == DispMapTransformType.Scale)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);

        IsExpanded.SkipWhile(v => !v)
            .Take(1)
            .Subscribe(_ =>
                Value.Subscribe(v =>
                    {
                        Properties.Value?.Dispose();
                        Properties.Value = null;

                        if (v is not null)
                        {
                            Properties.Value = new PropertiesEditorViewModel(
                                v, GetExtensionProvider(), PropertiesEditorViewModel.SurfaceOf(this));
                        }

                        AcceptChild();
                    })
                    .DisposeWith(Disposables))
            .DisposeWith(Disposables);

    }

    public IReadOnlyReactiveProperty<bool> CanCopy { get; }

    public ReactivePropertySlim<bool> CanPaste { get; } = new();

    DataFormat<string>? IObjectEditorCommands.PasteFormat => BeutlDataFormats.EngineObject;

    public ReadOnlyReactivePropertySlim<DispMapTransformType> TransformType { get; }

    public ReadOnlyReactivePropertySlim<bool> IsTranslate { get; }

    public ReadOnlyReactivePropertySlim<bool> IsRotation { get; }

    public ReadOnlyReactivePropertySlim<bool> IsScale { get; }

    public ReactivePropertySlim<bool> IsExpanded { get; } = new(false);

    public ReactivePropertySlim<PropertiesEditorViewModel?> Properties { get; } = new();

    public override void Accept(IPropertyEditorContextVisitor visitor)
    {
        base.Accept(visitor);
        AcceptChild();
    }

    private void AcceptChild()
    {
        NestedEditorContextHelper.AcceptChildren(new ChildVisitor(this), null, Properties.Value);
    }

    public void ChangeType(DispMapTransformType type)
    {
        DisplacementMapTransform? obj = CreateTransform(type);
        SetValue(Value.Value, obj);
    }

    // Makes it one of type, and leaves what is one already as it is, in each of the elements that are edited together.
    public void ChooseType(DispMapTransformType type)
    {
        if (Mirrors((editor, _) => ((DisplacementMapTransformEditorViewModel)editor).ChooseType(type))) return;

        if (TransformType.Value != type) ChangeType(type);
    }

    public ICoreSerializable? GetCopyTarget() => Value.Value;

    public bool TryPasteJson(string json)
    {
        if (!IsElementEditable) return false;
        if (!CoreObjectClipboard.TryDeserializeJson<DisplacementMapTransform>(json, out var pasted)) return false;

        IsExpanded.Value = true;
        PlacedSceneInputEdits.Prepare(this);
        WriteValue(pasted);
        Commit(CommandNames.PasteObject);
        return true;
    }

    public override void ReadFromJson(JsonObject json)
    {
        base.ReadFromJson(json);
        try
        {
            if (json.TryGetPropertyValue(nameof(IsExpanded), out var isExpandedNode)
                && isExpandedNode is JsonValue isExpanded)
            {
                IsExpanded.Value = (bool)isExpanded;
            }

            Properties.Value?.ReadFromJson(json);
        }
        catch
        {
        }
    }

    public override void WriteToJson(JsonObject json)
    {
        base.WriteToJson(json);
        NestedEditorContextHelper.WriteNestedJson(json, IsExpanded.Value, Properties.Value);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        Properties.Value?.Dispose();
    }
}
