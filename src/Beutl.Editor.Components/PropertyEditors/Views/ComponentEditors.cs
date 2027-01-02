using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.SceneInputs.ViewModels;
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
    private readonly PropertyEditorSurface _surface;
    private readonly List<IPropertyEditorContext> _contexts = [];
    private readonly IDisposable _subscription;
    // Built when the components are first separated, which most properties never are.
    private SeparatedChrome? _chrome;

    public ComponentEditors(PropertyEditorViewModel owner, Control? combined)
        : this(owner, combined, PropertyEditorSurface.Panel)
    {
    }

    public ComponentEditors(PropertyEditorViewModel owner, Control? combined, PropertyEditorSurface surface)
    {
        _owner = owner;
        _surface = surface.ShowsFields() ? surface : PropertyEditorSurface.Panel;
        _combined = combined;
        _hasMenu = combined switch
        {
            PropertyEditor { MenuContent: not null } => true,
            PropertyLinkRow { Editor: PropertyEditor { MenuContent: not null } } => true,
            _ => false
        };
        if (combined is not null)
            Children.Add(combined);
        if (IsField && combined is not null)
            combined.GetObservable(PropertyFieldsPanel.SharedRowProperty).Subscribe(_ => UpdateSharedRow());
        _subscription = owner.SeparatedProperties.Subscribe(Rebuild);
    }

    // The control shown while the components are together.
    public Control? Combined => (_combined as PropertyLinkRow)?.Editor ?? _combined;

    private bool IsField => _surface.ShowsFields();

    // The components take a row of their own, whatever the combined picker takes.
    private void UpdateSharedRow()
    {
        Control? shown = _combined is { IsVisible: true } ? _combined : null;
        PropertyFieldsPanel.SetSharedRow(this, shown is null ? null : PropertyFieldsPanel.GetSharedRow(shown));
        PropertyFieldsPanel.SetNumbersRow(this, shown is null ? null : PropertyFieldsPanel.GetNumbersRow(shown));
    }

    private void Rebuild(IReadOnlyList<IPropertyAdapter>? properties)
    {
        if (_combined is not null)
            _combined.IsVisible = properties == null;
        if (IsField) UpdateSharedRow();
        if (properties == null && _chrome == null) return;

        SeparatedChrome chrome = EnsureSeparatedChrome();
        chrome.Header.IsVisible = properties != null && _owner.ShowsSeparatedHeader;
        chrome.Tree.IsVisible = properties != null;
        chrome.Tree.IndentLevel = _owner.ShowsSeparatedHeader && !IsField ? 1 : 0;
        chrome.Components.Children.Clear();
        foreach (var context in _contexts) context.Dispose();
        _contexts.Clear();
        if (properties == null) return;
        if (chrome.UnitEditor != null) chrome.Components.Children.Add(chrome.UnitEditor);
        foreach (IPropertyAdapter adapter in properties)
        {
            var context = PropertyEditorResolver.CreateContext(adapter, [PropertyEditorExtension.Instance],
                _surface, _owner.GetService<INotificationService>());
            if (context == null) continue;
            _contexts.Add(context);
            context.Accept(new ChildVisitor(_owner));
            if (context is PropertyEditorViewModel nested)
            {
                // Set before the control reads the default: a row resets to its component of the default the owner
                // has in place of the property's own, as a pin's rest position.
                nested.DefaultValueOverride = _owner.ComponentDefaultValueOverride;
                nested.PartOf = _owner;
                if (_owner.UnseparatesFromNestedEditors)
                    nested.SeparatedFrom = _owner;
            }
            if (PropertyEditorHost.TryCreateControl(context, _surface, out Control? control))
            {
                control.DataContext = context;
                if (IsField && context is PropertyEditorViewModel part && part is IOptionalEditor { HasContent: { } hasContent })
                    part.Own(hasContent.Subscribe(visible => control.IsVisible = visible));
                // The numbers share their rows with each other and not with the unit above them.
                if (chrome.UnitEditor != null && _contexts.Count == 1 && PropertyFieldsPanel.GetSharedRow(control) is { } first)
                    PropertyFieldsPanel.SetSharedRow(control, first with { StartsPair = true });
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
            var menu = new PropertyEditorMenu { DataContext = _owner, UsesFieldMenuLayout = IsField };
            DockPanel.SetDock(menu, Dock.Right);
            header.Children.Add(menu);
        }
        var name = new TextBlock
        {
            Text = _owner.Header,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (IsField) name[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("TextFieldNameBrush");
        var subscriptions = new CompositeDisposable();
        header.Children.Add(PropertyEditorMenu.PlacedSceneInputCommandsOf(_owner.LinkedFrom ?? _owner) is { } input
            ? MarkChanged(name, input, subscriptions)
            : name);
        Panel components = IsField ? new PropertyFieldsPanel() : new StackPanel();
        if (_surface == PropertyEditorSurface.Field && _hasMenu && components is PropertyFieldsPanel fields
            && ComponentsButton.Create(_owner, fields, isApart: true) is { } button)
        {
            fields.AddBetween(button);
        }

        var tree = new TreeLineDecorator
        {
            [!TreeLineDecorator.LineBrushProperty] = new DynamicResourceExtension("LineDividerBrush"),
            Child = components
        };
        Children.Add(header);
        Children.Add(tree);
        if (IsField)
        {
            tree.Margin = default;
            // In a list the name is behind the grip of the row, as it is in a field, and the components have none.
            PropertyFieldPanel.SetGripWidth(tree, _surface.IsInNode() ? FieldLayout.NodeTextInset - FieldLayout.TextInset : 0);
            subscriptions.Add(this.GetObservable(PropertyFieldPanel.GripWidthProperty).Subscribe(grip =>
                header.Margin = grip > 0 ? new Thickness(FieldLayout.TextInset + grip, 4, 2, 4) : new Thickness(0, 0, 2, 4)));
        }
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

    // The name with the dot that a field in one piece has behind its own while the placement has a value of its own.
    private static Control MarkChanged(TextBlock name, IPlacedSceneInputCommands input, CompositeDisposable subscriptions)
    {
        var dot = new Ellipse
        {
            Width = PropertyFieldPanel.MarkSize,
            Height = PropertyFieldPanel.MarkSize,
            Margin = new Thickness(PropertyFieldPanel.NameMargin / 2 - PropertyFieldPanel.MarkOverlap, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            [!Shape.FillProperty] = new DynamicResourceExtension("AccentBrush"),
        };
        DockPanel.SetDock(dot, Dock.Right);
        var marked = new DockPanel { HorizontalAlignment = HorizontalAlignment.Left, Background = Brushes.Transparent, Children = { dot, name } };
        subscriptions.Add(input.IsChanged.Subscribe(isChanged =>
        {
            dot.IsVisible = isChanged;
            ToolTip.SetTip(marked, isChanged ? MessageStrings.SceneInput_ChangedInPlacement : null);
        }));
        return marked;
    }

    private EnumEditor CreateUnitEditor(IRelativeUnitEditor unit, CompositeDisposable subscriptions)
    {
        var editor = new EnumEditor
        {
            Header = NodeGraphStrings.Port_Unit,
            EditorStyle = IsField ? PropertyEditorStyle.Field : PropertyEditorStyle.Compact,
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
        DockPanel Header, TreeLineDecorator Tree, Panel Components, EnumEditor? UnitEditor, CompositeDisposable Subscriptions);
}
