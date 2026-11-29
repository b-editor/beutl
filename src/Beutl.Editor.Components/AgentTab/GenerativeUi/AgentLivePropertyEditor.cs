using Beutl.Api.Services;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Engine;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.AgentTab.GenerativeUi;

// The editors a propertyEditor card shows for one target: the ones the Object Property tab builds for that property, with
// the services of the editor whose history records the edits. Disposing releases them and their subscriptions.
internal sealed class AgentLivePropertyEditor : IDisposable
{
    private readonly List<IPropertyEditorContext> _editors;

    private AgentLivePropertyEditor(AgentLiveObject live, IProperty property, List<IPropertyEditorContext> editors)
    {
        Object = live.Object;
        Element = live.Element;
        Property = property;
        _editors = editors;
    }

    public CoreObject Object { get; }

    public Element? Element { get; }

    public IProperty Property { get; }

    public IReadOnlyList<IPropertyEditorContext> Editors => _editors;

    public static AgentLivePropertyEditor? TryCreate(IEditorContext editor, AgentLiveObject live, string propertyName)
    {
        if (FindProperty(live.Object, propertyName) is not { } property
            || editor.GetService<ExtensionProvider>() is not { } extensions)
        {
            return null;
        }

        List<IPropertyAdapter> adapters = [PropertyAdapterFactory.CreateAdapter(property, live.Object)];
        var editors = new List<IPropertyEditorContext>();
        CoreObjectPropertyEditorBuilder.CreateContexts(adapters, extensions, editors.Add);
        if (editors.Count == 0)
            return null;

        var visitor = new ChildVisitor(new Services(editor, live.Element));
        foreach (IPropertyEditorContext context in editors)
            context.Accept(visitor);
        return new AgentLivePropertyEditor(live, property, editors);
    }

    // The properties the Object Property tab lists, matched by name; an exact match wins over one that differs in case.
    internal static IProperty? FindProperty(CoreObject obj, string propertyName)
    {
        IReadOnlyList<IProperty> properties = obj is EngineObject engine ? engine.GetDisplayProperties() : obj.Properties;
        IProperty? match = null;
        foreach (IProperty property in properties)
        {
            if (property.Name == nameof(CoreObject.Id))
                continue;
            if (string.Equals(property.Name, propertyName, StringComparison.Ordinal))
                return property;
            if (match is null && string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                match = property;
        }

        return match;
    }

    public void Dispose()
    {
        foreach (IPropertyEditorContext context in _editors)
            context.Dispose();
        _editors.Clear();
    }

    // Edits resolve their history, clock and scene through the editor, and their element as the Object Property tab does.
    private sealed class Services(IEditorContext editor, Element? element) : IServiceProvider
    {
        public object? GetService(Type serviceType)
            => serviceType == typeof(Element) ? element : editor.GetService(serviceType);
    }
}
