using System.Collections;
using System.ComponentModel;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.SceneSettingsTab.ViewModels;

internal sealed class SceneInputConnectionViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly SceneInputConnectionsViewModel _connections;
    private readonly IEditorContext _editorContext;
    private readonly Scene _scene;
    private readonly IReadOnlyList<IProperty> _properties;
    private readonly IProperty _property;
    private readonly CoreObject? _owner;
    private readonly Element? _element;
    private readonly IDisposable? _editabilitySubscription;
    private bool _canUnlink;

    public SceneInputConnectionViewModel(
        SceneInputConnectionsViewModel connections,
        IEditorContext editorContext,
        Scene scene,
        IReadOnlyList<IProperty> properties)
    {
        _connections = connections;
        _editorContext = editorContext;
        _scene = scene;
        _properties = properties;
        _property = properties[0];
        _owner = _property.GetOwnerObject();
        _element = (_owner as IHierarchical)?.FindHierarchicalParent<Element>(includeSelf: true);

        PropertyName = FormatRowName(properties);
        string label = _element is null
            ? string.Empty
            : ToolTabHeaderHelper.ElementLabel(_element.Name.Value, _element);
        ElementLabel = string.IsNullOrWhiteSpace(label) ? Strings.Element : label;
        Path = BuildPath(_property, _element);
        Detail = string.IsNullOrEmpty(Path) ? ElementLabel : $"{ElementLabel} · {Path}";
        _canUnlink = _element is null || ElementEditability.IsEditable(_element, _scene);
        if (_element is not null)
            _editabilitySubscription = ElementEditability.Observe(_element, _scene).Subscribe(OnEditabilityChanged);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string PropertyName { get; }

    public string ElementLabel { get; }

    public string Path { get; }

    public string Detail { get; }

    public bool CanUnlink => _canUnlink;

    private void OnEditabilityChanged(bool editable)
    {
        if (_canUnlink == editable) return;
        _canUnlink = editable;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanUnlink)));
    }

    public void Dispose() => _editabilitySubscription?.Dispose();

    public void Reveal()
    {
        _editorContext.GetService<ISceneLocator>()?.Locate(
            new SceneLocation
            {
                Scene = _scene,
                Element = _element,
                PropertyOwner = _owner,
                PropertyName = _property.Name,
            },
            SceneLocateOptions.RevealProperties);
    }

    public void Unlink()
    {
        if (!CanUnlink) return;

        MediaTime time = _editorContext.GetService<IEditorClock>()?.CurrentTime.Value ?? MediaTime.Zero;
        SceneInputOperations.Unlink(_properties, time);
        _editorContext.GetService<HistoryManager>()?.Commit(CommandNames.UnlinkSceneInput);
        _connections.Reload();
    }

    private static string FormatRowName(IReadOnlyList<IProperty> properties)
    {
        IProperty first = properties[0];
        string? combinedName = properties.Count > 1
            ? first.GetAttributes()?.OfType<CombinedEditorAttribute>().FirstOrDefault()?.GetName()
            : null;
        string name = string.IsNullOrEmpty(combinedName) ? Property.GetLocalizedName(first) : combinedName;
        string? unitSymbol = first.GetAttributes()?.OfType<UnitAttribute>().FirstOrDefault()?.Unit switch
        {
            PropertyUnit.Percent => "%",
            PropertyUnit.Degrees => "°",
            PropertyUnit.Ratio => "×",
            _ => null,
        };
        return unitSymbol is null ? name : $"{name} ({unitSymbol})";
    }

    private static string BuildPath(IProperty property, Element? element)
    {
        if (property.GetOwnerObject() is not CoreObject owner || element is null)
            return string.Empty;

        var parts = new List<string>();
        CoreObject current = owner;
        while (current is not null && !ReferenceEquals(current, element))
        {
            if (current is not IHierarchical hierarchical
                || hierarchical.HierarchicalParent is not CoreObject parent)
            {
                break;
            }

            if (ReferenceEquals(parent, element))
                break;

            parts.Add(DescribeChild(parent, current));
            current = parent;
        }

        parts.Reverse();
        return string.Join(" › ", parts);
    }

    private static string DescribeChild(CoreObject parent, CoreObject child)
    {
        foreach (IProperty property in parent.Properties)
        {
            if (property is IExpressionProperty { IsReference: true }) continue;
            object? value = property.Value;
            if (property is IListProperty)
            {
                if (value is IEnumerable items)
                {
                    foreach (object? item in items)
                    {
                        if (ReferenceEquals(item, child))
                            return ObjectLabel(child);
                    }
                }
            }
            else if (ReferenceEquals(value, child))
            {
                return Property.GetLocalizedName(property);
            }
        }

        return ObjectLabel(child);
    }

    private static string ObjectLabel(CoreObject obj)
    {
        string? name = obj.Name.Value;
        return string.IsNullOrWhiteSpace(name) ? TypeDisplayHelpers.GetLocalizedName(obj.GetType()) : name;
    }
}
