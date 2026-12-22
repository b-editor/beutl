using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Beutl.Api.Services;
using Beutl.Controls.PropertyEditors;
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
    private readonly PropertyEditorSurface _surface;
    private PropertyLinkSelectionOverlay? _overlay;
    private IDisposable? _overlaySubscription;
    private IDisposable? _linkSubscription;
    private PropertyEditorViewModel? _linkedEditor;
    private Control? _linkedControl;
    private IReadOnlyList<IProperty?>? _shownProperties;

    public PropertyLinkRow(
        Control editor,
        PropertyEditorViewModel viewModel,
        IPropertyLinkSelection? selection,
        PropertyEditorSurface surface = PropertyEditorSurface.Panel)
    {
        Editor = editor;
        _viewModel = viewModel;
        _selection = selection;
        _surface = surface;
        Children.Add(editor);
        if (selection is not null && selection.IsSelectingLinkTarget.Value)
        {
            EnsureOverlay();
            UpdateFade();
        }
    }

    // The editor of the row's own property, hidden while another takes its place.
    public Control Editor { get; }

    // The editor currently shown: the own one, or the one of the property the links end at.
    public Control PresentedControl => _linkedControl ?? Editor;

    public event EventHandler? PresentedControlChanged;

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

        if (CoreObjectPropertyEditorBuilder.CreateRow(
                properties,
                owner,
                _viewModel.GetService<ExtensionProvider>(),
                _surface) is { } linked)
            ShowLinkedEditor(linked, owner);
    }

    private void ShowLinkedEditor(PropertyEditorViewModel linked, CoreObject owner)
    {
        linked.LinkedFrom = _viewModel;
        linked.Accept(new LinkedEditorServices(_viewModel, owner));
        if (!PropertyEditorHost.TryCreateControl(linked, _surface, out Control? control))
        {
            linked.Dispose();
            return;
        }

        control.DataContext = linked;
        if (_surface == PropertyEditorSurface.ListItem)
        {
            if (control is PropertyEditor editor && editor.MenuContent is null)
                editor.MenuContent = new PropertyEditorMenu { DataContext = linked, EditComponentsInFlyout = true };
            else if (control is ListItemEditorHost host && host.MenuContent is null)
                host.MenuContent = new PropertyEditorMenu { DataContext = linked, EditComponentsInFlyout = true };
        }
        _linkedEditor = linked;
        _linkedControl = control;
        Children.Insert(1, control);
        Editor.IsVisible = false;
        UpdateFade();
        PresentedControlChanged?.Invoke(this, EventArgs.Empty);
    }

    private void CloseLinkedEditor()
    {
        PropertyEditorViewModel? linked = _linkedEditor;
        Control? control = _linkedControl;
        _linkedEditor = null;
        _linkedControl = null;
        if (control is not null)
        {
            Children.Remove(control);
            Editor.IsVisible = true;
            UpdateFade();
            PresentedControlChanged?.Invoke(this, EventArgs.Empty);
        }
        else
        {
            Editor.IsVisible = true;
            UpdateFade();
        }
        linked?.Dispose();
    }

    private void EnsureOverlay()
    {
        if (_overlay is not null || _selection is null) return;
        _overlay = new PropertyLinkSelectionOverlay(_viewModel, _selection);
        Children.Add(_overlay);
    }

    // While a property is picked, the rows a click cannot take step back, except the one the link starts from.
    private void UpdateFade()
    {
        bool fades = _selection is { IsSelectingLinkTarget.Value: true } selection
            && !selection.CanLinkTo(_viewModel) && !selection.IsSource(_viewModel);
        Fade(Editor, fades);
        if (_linkedControl is not null)
            Fade(_linkedControl, fades);
    }

    private static void Fade(Control control, bool fades)
    {
        if (!fades)
        {
            control.ClearValue(OpacityProperty);
            return;
        }

        // Most rows never fade, so only those that do get the transition.
        control.Transitions ??= [new DoubleTransition { Property = OpacityProperty, Duration = s_fadeDuration }];
        control.Opacity = FadedOpacity;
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
