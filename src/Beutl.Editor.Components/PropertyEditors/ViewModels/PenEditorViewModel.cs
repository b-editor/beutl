using System.Text.Json.Nodes;
using Avalonia.Input;
using Beutl.Collections.Pooled;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Media;
using Beutl.PropertyAdapters;
using Beutl.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

public sealed class PenEditorViewModel : PropertyEditorViewModel, IObjectEditorCommands
{
    public PenEditorViewModel(IPropertyAdapter<Pen?> property)
        : base(property)
    {
        Value = property.GetObservable()
            .ToReadOnlyReactiveProperty()
            .DisposeWith(Disposables);

        CanCopy = Value.Select(v => v is Pen)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);

        // Build MajorProperties on first expansion and MinorProperties when minor section expands.
        IsExpanded
            .Where(expanded => expanded)
            .Take(1)
            .SelectMany(_ => Value.CombineLatest(ObserveExtensionProvider()))
            .Subscribe(t => UpdateMajor(t.First, t.Second))
            .DisposeWith(Disposables);

        IsMinorExpanded
            .Where(expanded => expanded)
            .Take(1)
            .SelectMany(_ => Value.CombineLatest(ObserveExtensionProvider()))
            .Subscribe(t => UpdateMinor(t.First, t.Second))
            .DisposeWith(Disposables);
    }

    private void UpdateMajor(Pen? pen, Beutl.Api.Services.ExtensionProvider extensionProvider)
    {
        DisposeMajorContexts();
        MajorProperties.Clear();
        if (pen != null)
        {
            using var props = new PooledList<IPropertyAdapter>();
            Span<IPropertyAdapter> span = props.AddSpan(5);
            span[0] = new AnimatablePropertyAdapter<float>((AnimatableProperty<float>)pen.Thickness, pen);
            span[1] = new SimplePropertyAdapter<StrokeJoin>((SimpleProperty<StrokeJoin>)pen.StrokeJoin, pen);
            span[2] = new SimplePropertyAdapter<StrokeAlignment>((SimpleProperty<StrokeAlignment>)pen.StrokeAlignment, pen);
            span[3] = new SimplePropertyAdapter<StrokeOrder>((SimpleProperty<StrokeOrder>)pen.StrokeOrder, pen);
            span[4] = new SimplePropertyAdapter<Brush?>((SimpleProperty<Brush?>)pen.Brush, pen);

            CoreObjectPropertyEditorBuilder.CreateContexts(props, extensionProvider, MajorProperties.Add);
        }

        AcceptMajorChildren();
    }

    private void UpdateMinor(Pen? pen, Beutl.Api.Services.ExtensionProvider extensionProvider)
    {
        DisposeMinorContexts();
        MinorProperties.Clear();
        if (pen != null)
        {
            using var props = new PooledList<IPropertyAdapter>();
            Span<IPropertyAdapter> span = props.AddSpan(8);
            span[0] = new AnimatablePropertyAdapter<float>((AnimatableProperty<float>)pen.MiterLimit, pen);
            span[1] = new SimplePropertyAdapter<StrokeCap>((SimpleProperty<StrokeCap>)pen.StrokeCap, pen);
            span[2] = new SimplePropertyAdapter<CoreList<float>?>((SimpleProperty<CoreList<float>?>)pen.DashArray, pen);
            span[3] = new AnimatablePropertyAdapter<float>((AnimatableProperty<float>)pen.DashOffset, pen);
            span[4] = new AnimatablePropertyAdapter<float>((AnimatableProperty<float>)pen.TrimStart, pen);
            span[5] = new AnimatablePropertyAdapter<float>((AnimatableProperty<float>)pen.TrimEnd, pen);
            span[6] = new AnimatablePropertyAdapter<float>((AnimatableProperty<float>)pen.TrimOffset, pen);
            span[7] = new AnimatablePropertyAdapter<float>((AnimatableProperty<float>)pen.Offset, pen);

            CoreObjectPropertyEditorBuilder.CreateContexts(props, extensionProvider, MinorProperties.Add);
        }

        AcceptMinorChildren();
    }

    private void AcceptChildren()
    {
        AcceptMajorChildren();
        AcceptMinorChildren();
    }

    private void AcceptMajorChildren()
    {
        if (MajorProperties.Count == 0) return;
        var visitor = new ChildVisitor(this);
        foreach (IPropertyEditorContext item in MajorProperties)
        {
            item.Accept(visitor);
        }
    }

    private void AcceptMinorChildren()
    {
        if (MinorProperties.Count == 0) return;
        var visitor = new ChildVisitor(this);
        foreach (IPropertyEditorContext item in MinorProperties)
        {
            item.Accept(visitor);
        }
    }

    public ReactivePropertySlim<bool> IsExpanded { get; } = new(false);

    public ReactivePropertySlim<bool> IsMinorExpanded { get; } = new(false);

    public ReadOnlyReactiveProperty<Pen?> Value { get; }

    public IReadOnlyReactiveProperty<bool> CanCopy { get; }

    public ReactivePropertySlim<bool> CanPaste { get; } = new();

    public IReadOnlyReactiveProperty<bool> CanSaveAsTemplate => CanCopy;

    Type? IObjectEditorCommands.TemplateBaseType => typeof(Pen);

    DataFormat<string>? IObjectEditorCommands.PasteFormat => BeutlDataFormats.Pen;

    public CoreList<IPropertyEditorContext> MajorProperties { get; } = [];

    public CoreList<IPropertyEditorContext> MinorProperties { get; } = [];

    public override void Reset()
    {
        if (HasExpression.Value) return;
        if (GetDefaultValue() is { } defaultValue)
        {
            SetValue(Value.Value, (Pen?)defaultValue);
        }
    }

    public void SetValue(Pen? oldValue, Pen? newValue)
    {
        SetValue(oldValue, newValue, null);
    }

    private void SetValue(Pen? oldValue, Pen? newValue, string? commandName)
    {
        if (!CanReplace(oldValue, newValue)) return;
        if (!EqualityComparer<Pen>.Default.Equals(oldValue, newValue))
        {
            PropertyAdapter.SetValue(newValue);
            CompleteElementRepair();
            Commit(commandName);
        }
    }

    public ICoreSerializable? GetCopyTarget() => Value.Value;

    public ICoreSerializable? GetTemplateTarget() => GetCopyTarget();

    public bool ApplyTemplate(ObjectTemplateItem template)
    {
        if (!CanReplace(Value.Value)) return false;
        if (template.CreateInstance() is not Pen instance || !CanReplace(Value.Value, instance)) return false;
        IsExpanded.Value = true;

        SetValue(Value.Value, instance, CommandNames.ApplyTemplate);
        return true;
    }

    public bool TryPasteJson(string json)
    {
        if (!CanReplace(Value.Value)) return false;
        if (!CoreObjectClipboard.TryDeserializeJson<Pen>(json, out var pasted)
            || !CanReplace(Value.Value, pasted)) return false;

        IsExpanded.Value = true;

        SetValue(Value.Value, pasted, CommandNames.PasteObject);
        return true;
    }

    public override void Accept(IPropertyEditorContextVisitor visitor)
    {
        base.Accept(visitor);

        if (visitor is IServiceProvider)
        {
            AcceptChildren();
        }
    }

    public override void ReadFromJson(JsonObject json)
    {
        base.ReadFromJson(json);
        if (json.TryGetPropertyValue(nameof(IsExpanded), out JsonNode? isExpandedNode)
            && isExpandedNode is JsonValue isExpanded)
        {
            IsExpanded.Value = (bool)isExpanded;
        }
        if (json.TryGetPropertyValue(nameof(IsMinorExpanded), out JsonNode? isMinorExpandedNode)
            && isMinorExpandedNode is JsonValue isMinorExpanded)
        {
            IsMinorExpanded.Value = (bool)isMinorExpanded;
        }
    }

    public override void WriteToJson(JsonObject json)
    {
        base.WriteToJson(json);
        NestedEditorContextHelper.WriteNestedJson(json, IsExpanded.Value, null);
        json[nameof(IsMinorExpanded)] = IsMinorExpanded.Value;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        DisposeContexts();
    }

    private void DisposeContexts()
    {
        DisposeMajorContexts();
        DisposeMinorContexts();
    }

    private void DisposeMajorContexts()
    {
        foreach (IPropertyEditorContext item in MajorProperties)
        {
            item.Dispose();
        }
    }

    private void DisposeMinorContexts()
    {
        foreach (IPropertyEditorContext item in MinorProperties)
        {
            item.Dispose();
        }
    }
}
