using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using RelativeUnit = Beutl.Graphics.RelativeUnit;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// Replaces the combined picker with scalar editors while the property's components are separated.
internal sealed class ComponentEditors : StackPanel, IDisposable
{
    private readonly PropertyEditorViewModel _owner;
    private readonly Control? _combined;
    private readonly bool _hasMenu;
    private readonly List<IPropertyEditorContext> _contexts = [];
    private readonly IDisposable _subscription;
    // Built when the components are first separated, which most properties never are.
    private SeparatedChrome? _chrome;

    public ComponentEditors(PropertyEditorViewModel owner, Control? combined)
    {
        _owner = owner;
        _combined = combined;
        _hasMenu = combined switch
        {
            PropertyEditor { MenuContent: not null } => true,
            PropertyLinkRow { Editor: PropertyEditor { MenuContent: not null } } => true,
            _ => false
        };
        if (combined is not null)
            Children.Add(combined);
        _subscription = owner.SeparatedProperties.Subscribe(Rebuild);
    }

    private void Rebuild(IReadOnlyList<IPropertyAdapter>? properties)
    {
        if (_combined is not null)
            _combined.IsVisible = properties == null;
        if (properties == null && _chrome == null) return;

        SeparatedChrome chrome = EnsureSeparatedChrome();
        chrome.Header.IsVisible = properties != null && _owner.ShowsSeparatedHeader;
        chrome.Tree.IsVisible = properties != null;
        chrome.Tree.IndentLevel = _owner.ShowsSeparatedHeader ? 1 : 0;
        chrome.Components.Children.Clear();
        foreach (var context in _contexts) context.Dispose();
        _contexts.Clear();
        if (properties == null) return;
        if (chrome.UnitEditor != null) chrome.Components.Children.Add(chrome.UnitEditor);
        foreach (IPropertyAdapter adapter in properties)
        {
            var context = PropertyEditorResolver.CreateContext(adapter, [PropertyEditorExtension.Instance],
                PropertyEditorSurface.Panel, _owner.GetService<INotificationService>());
            if (context == null) continue;
            _contexts.Add(context);
            context.Accept(new ChildVisitor(_owner));
            if (context is PropertyEditorViewModel nested)
            {
                // Set before the control reads the default: a row resets to its component of the default the owner
                // has in place of the property's own, as a pin's rest position.
                nested.DefaultValueOverride = _owner.ComponentDefaultValueOverride;
                if (_owner.UnseparatesFromNestedEditors)
                    nested.SeparatedFrom = _owner;
            }
            if (PropertyEditorHost.TryCreateControl(context, PropertyEditorSurface.Panel, out Control? control))
            {
                control.DataContext = context;
                chrome.Components.Children.Add(
                    (context as IServiceProvider)?.GetService(typeof(IPropertyEditorControlHost)) is IPropertyEditorControlHost host
                        ? host.WrapEditor(context, control)
                        : control);
            }
        }
    }

    // The header, with the property's menu and name, and the components' tree below it, after the combined picker.
    private SeparatedChrome EnsureSeparatedChrome()
    {
        if (_chrome != null) return _chrome;

        var header = new DockPanel { Margin = new Thickness(8, 0, 4, 0) };
        if (_hasMenu)
        {
            var menu = new PropertyEditorMenu { DataContext = _owner };
            DockPanel.SetDock(menu, Dock.Right);
            header.Children.Add(menu);
        }
        header.Children.Add(new TextBlock
        {
            Text = _owner.Header,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        });
        var components = new StackPanel();
        var tree = new TreeLineDecorator
        {
            [!TreeLineDecorator.LineBrushProperty] = new DynamicResourceExtension("DividerStrokeColorDefaultBrush"),
            Child = components
        };
        Children.Add(header);
        Children.Add(tree);
        var subscriptions = new CompositeDisposable();
        EnumEditor? unitEditor = _owner is IRelativeUnitEditor unit ? CreateUnitEditor(unit, subscriptions) : null;
        // Each component row binds its own IsReadOnly so its menu stays clickable for copy/repair when read-only;
        // only an expression on the composite owner, or a lock on the row whose place it takes, disables the whole
        // component list.
        IObservable<bool> rowCanEdit = (IObservable<bool>?)_owner.LinkedFrom?.CanEditProperty ?? Observable.ReturnThenNever(true);
        subscriptions.Add(_owner.HasExpression
            .CombineLatest(rowCanEdit, (hasExpression, canEdit) => !hasExpression && canEdit)
            .Subscribe(enabled => components.IsEnabled = enabled));
        return _chrome = new SeparatedChrome(header, tree, components, unitEditor, subscriptions);
    }

    private EnumEditor CreateUnitEditor(IRelativeUnitEditor unit, CompositeDisposable subscriptions)
    {
        var editor = new EnumEditor
        {
            Header = NodeGraphStrings.Port_Unit,
            EditorStyle = PropertyEditorStyle.Compact,
            Items =
            [
                new EnumItem(Strings.RelativeUnit_Relative, null, RelativeUnit.Relative),
                new EnumItem(Strings.RelativeUnit_Absolute, null, RelativeUnit.Absolute)
            ]
        };
        bool updating = false;
        subscriptions.Add(unit.Unit.DistinctUntilChanged().Subscribe(value =>
        {
            updating = true;
            try { editor.SelectedIndex = (int)value; }
            finally { updating = false; }
        }));
        subscriptions.Add(editor.Bind(PropertyEditor.IsReadOnlyProperty, _owner.CanEdit.Select(editable => !editable)));
        editor.ValueConfirmed += (_, e) =>
        {
            if (updating || !_owner.CanEdit.Value || _owner.SeparatedComponents.Value == null
                || e is not PropertyEditorValueChangedEventArgs<int> args) return;
            unit.SetUnit((RelativeUnit)args.NewValue);
        };
        return editor;
    }

    // The parent may receive its clock/history after its control is created.
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        foreach (var context in _contexts) context.Accept(new ChildVisitor(_owner));
    }

    public void Dispose()
    {
        _subscription.Dispose();
        _chrome?.Subscriptions.Dispose();
        foreach (var context in _contexts) context.Dispose();
        _contexts.Clear();
    }

    private sealed record SeparatedChrome(
        DockPanel Header, TreeLineDecorator Tree, StackPanel Components, EnumEditor? UnitEditor, CompositeDisposable Subscriptions);
}
