using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Beutl.Api.Services;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.NodeGraph;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// The row of a property that a link can start from or lead to. It shows the property's own editor; while the property is
// linked it shows, in that place, the editor of the property its links end at, so that an edit changes the value both
// show. The overlay that picks the row as a link target lies over either.
internal sealed class PropertyLinkRow : Panel
{
    private const double FadedOpacity = 0.4;
    private static readonly TimeSpan s_fadeDuration = TimeSpan.FromSeconds(0.15);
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
        PrepareEditor(editor);
        Children.Add(editor);
        if (selection is not null && selection.IsSelectingLinkTarget.Value)
        {
            EnsureOverlay();
            UpdateFade();
        }
    }

    // The editor of the row's own property, hidden while another takes its place.
    public Control Editor { get; }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_selection is not null)
        {
            _overlaySubscription ??= _selection.IsSelectingLinkTarget.Subscribe(selecting =>
            {
                if (selecting)
                    EnsureOverlay();
                UpdateFade();
            });
        }

        if (!_viewModel.IsDisposed && _viewModel.EngineProperties is { Count: > 0 } ownProperties
            && ownProperties.All(property => property is IExpressionProperty { IsReference: false }))
        {
            _linkSubscription ??= _viewModel.HasLink
                .Select(linked => linked
                    ? ownProperties.Select(PropertyLinks.ObserveEdited)
                        .CombineLatest(IReadOnlyList<IProperty?> (edited) => [.. edited])
                    : Observable.Return<IReadOnlyList<IProperty?>>(ownProperties))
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
        if (_shownProperties?.SequenceEqual(edited) == true) return;
        _shownProperties = edited;
        CloseLinkedEditor();
        // Links that end nowhere leave the row's own editor, which shows what they give and takes no edits.
        if (edited.Contains(null) || edited.SequenceEqual(own)) return;

        // The links of joined properties are set one after the other, so for a moment not all of them name one object.
        IProperty[] properties = [.. edited!];
        if (properties[0].GetOwnerObject() is not { } owner
            || properties.Any(property => !ReferenceEquals(property.GetOwnerObject(), owner)))
        {
            return;
        }

        if (CoreObjectPropertyEditorBuilder.CreateRow(properties, owner, _viewModel.GetService<ExtensionProvider>()) is { } linked)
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
        PrepareEditor(control);
        UpdateFade();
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
        UpdateFade();
    }

    private void EnsureOverlay()
    {
        if (_overlay is not null || _selection is null) return;
        _overlay = new PropertyLinkSelectionOverlay(_viewModel, _selection);
        Children.Add(_overlay);
    }

    // Rows a click cannot take fade out of the way; the row the property being linked started from stays visible.
    private void UpdateFade()
    {
        if (_selection is null) return;

        double opacity = 1;
        if (_selection.IsSelectingLinkTarget.Value)
        {
            bool canTake = _selection.Picker is not null
                ? _selection.CanLinkTo(_viewModel)
                : _selection.CanLinkTo(_viewModel) || _selection.IsSource(_viewModel);
            if (!canTake)
                opacity = FadedOpacity;
        }

        SetOpacity(Editor, opacity);
        if (_linkedControl is not null)
            SetOpacity(_linkedControl, opacity);
    }

    private static void SetOpacity(Control control, double opacity)
    {
        if (control.Opacity != opacity)
            control.Opacity = opacity;
    }

    private static void PrepareEditor(Control control)
    {
        control.Transitions ??= [];
        if (!control.Transitions.OfType<DoubleTransition>().Any(transition => transition.Property == OpacityProperty))
            control.Transitions.Add(new DoubleTransition { Property = OpacityProperty, Duration = s_fadeDuration });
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
