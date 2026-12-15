using Avalonia;
using Avalonia.Controls;
using Beutl.Api.Services;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.NodeGraph;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// The row of a property that a link can start from or lead to. It shows the property's own editor; while the property is
// linked it shows, in that place, the editor of the property its links end at, so that an edit changes the value both
// show. The overlay that picks the row as a link target lies over either.
internal sealed class PropertyLinkRow : Panel
{
    private readonly PropertyEditorViewModel _viewModel;
    private readonly IPropertyLinkSelection? _selection;
    private PropertyLinkSelectionOverlay? _overlay;
    private IDisposable? _overlaySubscription;
    private IDisposable? _linkSubscription;
    private PropertyEditorViewModel? _linkedEditor;
    private Control? _linkedControl;
    private IReadOnlyList<IProperty?>? _shownProperties;

    public PropertyLinkRow(Control editor, PropertyEditorViewModel viewModel, IPropertyLinkSelection? selection)
    {
        Editor = editor;
        _viewModel = viewModel;
        _selection = selection;
        Children.Add(editor);
        if (selection is not null && selection.IsSelectingLinkTarget.Value)
            EnsureOverlay();
    }

    // The editor of the row's own property, hidden while another takes its place.
    public Control Editor { get; }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_overlay is null && _selection is not null)
        {
            _overlaySubscription ??= _selection.IsSelectingLinkTarget.Subscribe(selecting =>
            {
                if (selecting)
                {
                    EnsureOverlay();
                    _overlaySubscription?.Dispose();
                    _overlaySubscription = null;
                }
            });
        }

        if (!_viewModel.IsDisposed && _viewModel.EngineProperties is { Count: > 0 } ownProperties
            && ownProperties.All(property => property is IExpressionProperty { IsReference: false }))
        {
            IReadOnlyList<IProperty?> ownAsEdited = [.. ownProperties.Select(property => (IProperty?)property)];
            _linkSubscription ??= _viewModel.HasLink
                .Select(linked => linked
                    ? Observable.CombineLatest(
                        ownProperties.Select(PropertyLinks.ObserveEdited),
                        edited => (IReadOnlyList<IProperty?>)edited.ToArray())
                    : Observable.Return(ownAsEdited))
                .Switch()
                .Subscribe(edited => ShowEditorOf(ownProperties, edited));
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _overlaySubscription?.Dispose();
        _overlaySubscription = null;
        _linkSubscription?.Dispose();
        _linkSubscription = null;
        CloseLinkedEditor();
        _shownProperties = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void ShowEditorOf(IReadOnlyList<IProperty> own, IReadOnlyList<IProperty?> edited)
    {
        if (_shownProperties is not null && SameProperties(_shownProperties, edited)) return;
        _shownProperties = edited;
        CloseLinkedEditor();
        // Links that end nowhere leave the row's own editor, which shows what they give and takes no edits.
        if (edited.Count == 0 || edited.Any(property => property is null)) return;
        if (SameOwnProperties(own, edited)) return;

        IProperty[] properties = [.. edited!];
        if (properties[0].GetOwnerObject() is not { } owner
            || properties.Any(property => !ReferenceEquals(property.GetOwnerObject(), owner)))
        {
            return;
        }

        if (properties.Length == 1)
        {
            ShowSingleEditor(properties[0], owner);
            return;
        }

        List<IPropertyAdapter> adapters = [.. properties.Select(property => PropertyAdapterFactory.CreateAdapter(property, owner))];
        var contexts = new List<IPropertyEditorContext>();
        if (_viewModel.GetService<ExtensionProvider>() is { } extensionProvider)
            CoreObjectPropertyEditorBuilder.CreateContexts(adapters, extensionProvider, contexts.Add);
        else
            PropertyEditorResolver.CreateContexts(adapters, [PropertyEditorExtension.Instance], PropertyEditorSurface.Panel, contexts.Add);

        if (contexts is [PropertyEditorViewModel linked])
        {
            contexts.Clear();
            ShowLinkedEditor(linked, owner);
        }
        else
        {
            foreach (IPropertyEditorContext context in contexts)
                context.Dispose();
        }
    }

    private void ShowSingleEditor(IProperty property, CoreObject owner)
    {
        IPropertyAdapter adapter = PropertyAdapterFactory.CreateAdapter(property, owner);
        IPropertyEditorContext? context;
        if (_viewModel.GetService<IPropertyEditorFactory>() is { } factory)
        {
            context = factory.CreateEditor(adapter);
        }
        else if (PropertyEditorHost.Current is { } host && host.TryCreateDefault(adapter, out IPropertyEditorContext? created))
        {
            context = created;
        }
        else
        {
            context = null;
        }
        if (context is not PropertyEditorViewModel linked)
        {
            context?.Dispose();
            return;
        }

        ShowLinkedEditor(linked, owner);
    }

    private void ShowLinkedEditor(PropertyEditorViewModel linked, CoreObject owner)
    {
        linked.LinkedFrom = _viewModel;
        linked.Accept(new LinkedEditorServices(_viewModel, owner));
        if (!PropertyEditorHost.TryCreateControl(linked, PropertyEditorSurface.Panel, out Control? control))
        {
            linked.Dispose();
            return;
        }

        control.DataContext = linked;
        _linkedEditor = linked;
        _linkedControl = control;
        Children.Insert(1, control);
        Editor.IsVisible = false;
    }

    private static bool SameProperties(IReadOnlyList<IProperty?> first, IReadOnlyList<IProperty?> second)
    {
        if (first.Count != second.Count) return false;
        for (int i = 0; i < first.Count; i++)
        {
            if (!ReferenceEquals(first[i], second[i])) return false;
        }

        return true;
    }

    private static bool SameOwnProperties(IReadOnlyList<IProperty> first, IReadOnlyList<IProperty?> second)
    {
        if (first.Count != second.Count) return false;
        for (int i = 0; i < first.Count; i++)
        {
            if (!ReferenceEquals(first[i], second[i])) return false;
        }

        return true;
    }

    private void CloseLinkedEditor()
    {
        PropertyEditorViewModel? linked = _linkedEditor;
        Control? control = _linkedControl;
        _linkedEditor = null;
        _linkedControl = null;
        if (control is not null)
            Children.Remove(control);
        linked?.Dispose();
        Editor.IsVisible = true;
    }

    private void EnsureOverlay()
    {
        if (_overlay is not null || _selection is null) return;
        _overlay = new PropertyLinkSelectionOverlay(_viewModel, _selection);
        Children.Add(_overlay);
    }

    // The services of the editor that takes the row's place: those of the row's own editor, with the element that holds
    // the property it edits. The row itself sits in the host's wrapper, so this editor gets none.
    private sealed class LinkedEditorServices(PropertyEditorViewModel viewModel, CoreObject owner)
        : IServiceProvider, IPropertyEditorContextVisitor
    {
        public object? GetService(Type serviceType)
        {
            if (serviceType == typeof(Element))
                return (owner as IHierarchical)?.FindHierarchicalParent<Element>(includeSelf: true);
            if (serviceType == typeof(GraphNode))
                return (owner as IHierarchical)?.FindHierarchicalParent<GraphNode>(includeSelf: true);
            if (serviceType == typeof(IPropertyEditorMirror) || serviceType == typeof(IPropertyEditorControlHost))
                return null;

            return viewModel.GetService(serviceType);
        }

        public void Visit(IPropertyEditorContext context)
        {
        }
    }
}
