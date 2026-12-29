using System.ComponentModel.DataAnnotations;
using Beutl.Api.Services;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.PropertyEditors;
using Beutl.Engine;
using Beutl.Media;
using Beutl.PropertyAdapters;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

// The color and the position of one stop of a gradient, as fields. In a node each has a port of its own.
internal sealed class GradientStopFieldsViewModel : IServiceProvider, IPropertyEditorContextVisitor, IDisposable
{
    private readonly GradientStopsEditorViewModel _owner;
    private readonly IPropertyEditorControlHost? _host;
    private readonly List<IPropertyEditorContext> _fields = [];

    public GradientStopFieldsViewModel(GradientStopsEditorViewModel owner, ICoreList<GradientStop> stops, GradientStop stop)
    {
        _owner = owner;
        Stop = stop;
        // The stop is an item of the list, which is how its ports are found.
        _host = owner.GetService<IPropertyEditorControlHost>()
            ?.CreateChildHost(new ListItemAccessorImpl<GradientStop?>(stops.IndexOf(stop), stop, (IList<GradientStop?>)stops));
        CoreObjectPropertyEditorBuilder.CreateContexts(
            [PropertyAdapterFactory.CreateAdapter(stop.Color, stop), new GradientStopPositionAdapter(stops, stop)],
            this.GetRequiredService<ExtensionProvider>(),
            context =>
            {
                _fields.Add(context);
                context.Accept(this);
            },
            PropertiesEditorViewModel.SurfaceOf(owner));
    }

    public GradientStop Stop { get; }

    public IReadOnlyList<IPropertyEditorContext> Fields => _fields;

    public object? GetService(Type serviceType)
        => serviceType == typeof(IPropertyEditorControlHost) ? _host : _owner.GetService(serviceType);

    public void Visit(IPropertyEditorContext context)
    {
    }

    public void Dispose()
    {
        foreach (IPropertyEditorContext field in _fields)
            field.Dispose();
    }
}

// Where a stop is, in percent of the gradient. One that passes another changes places with it, as on the slider.
internal sealed class GradientStopPositionAdapter(ICoreList<GradientStop> stops, GradientStop stop) : IPropertyAdapter<float>
{
    private static readonly Attribute[] s_attributes =
    [
        new UnitAttribute(PropertyUnit.Percent), new RangeAttribute(0, 100), new DisplayFormatAttribute { DataFormatString = "0.##" },
    ];

    public Type ImplementedType => typeof(GradientStop);

    public Type PropertyType => typeof(float);

    public string DisplayName => Strings.GradientStop_Position;

    public string? Description => null;

    public bool IsReadOnly => false;

    public IProperty? GetEngineProperty() => stop.Offset;

    public object? GetDefaultValue() => null;

    public Attribute[] GetAttributes() => s_attributes;

    public float GetValue() => stop.Offset.Value * 100;

    public void SetValue(float value)
    {
        stop.Offset.Value = Math.Clamp(value, 0, 100) / 100;
        int index = stops.IndexOf(stop);
        if (index < 0) return;

        int place = stops.Index().Count(other => other.Item != stop
            && (other.Item.Offset.Value < stop.Offset.Value || (other.Item.Offset.Value == stop.Offset.Value && other.Index < index)));
        if (place != index) stops.Move(index, place);
    }

    public IObservable<float> GetObservable() => stop.Offset.GetObservable().Select(offset => offset * 100);
}
