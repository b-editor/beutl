using System.Collections.Specialized;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.PropertyEditors;
using FluentIcons.Avalonia.Fluent;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// The row of a plain value in a list of the element panel, such as the length of a dash: the field its editor has there, named
// by its place in the list, with a grip before the name and the button that deletes the value at the end.
internal sealed class FieldListItem : Panel, IListItemEditor
{
    private readonly PropertyEditor _editor;
    private readonly IListItemAccessor? _item;

    private FieldListItem(IPropertyEditorContext context, Control field, PropertyEditor editor)
    {
        _editor = editor;
        _item = (context as PropertyEditorViewModel)?.PropertyAdapter as IListItemAccessor;
        var delete = new Button
        {
            Padding = default,
            Margin = new Thickness(-7, 0, 5, 0),
            Content = new FluentIcon { Icon = Icon.Delete, FontSize = 16 },
            [!StyledElement.ThemeProperty] = new DynamicResourceExtension("TransparentButton"),
        };
        delete.Classes.Add("size-24x24");
        ToolTip.SetTip(delete, Strings.Delete);
        AutomationProperties.SetName(delete, Strings.Delete);
        delete.Click += (_, _) => DeleteRequested?.Invoke(this, EventArgs.Empty);
        editor.MenuContent = delete;

        ReorderHandle = new Border
        {
            Width = FieldLayout.GripWidth,
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = Avalonia.Media.Brushes.Transparent,
            Cursor = new Cursor(StandardCursorType.SizeNorthSouth),
            Child = new FluentIcon
            {
                Icon = Icon.ReOrderDotsVertical,
                FontSize = 14,
                [!FluentIcon.ForegroundProperty] = new DynamicResourceExtension("TextFillColorSecondaryBrush"),
            },
        };
        FieldLayout.FitGrip(this);
        Children.Add(field);
        Children.Add(ReorderHandle);
    }

    public Control ReorderHandle { get; }

    public event EventHandler? DeleteRequested;

    // The row of context's value, or null for one whose editor in the panel is no field.
    public static FieldListItem? TryCreate(IPropertyEditorContext context) =>
        PropertyEditorHost.TryCreateControl(context, PropertyEditorSurface.Field, out Control? field)
        && (field as PropertyEditor ?? (field as PropertyLinkRow)?.Editor as PropertyEditor) is { } editor
            ? new FieldListItem(context, field, editor)
            : null;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_item?.List is INotifyCollectionChanged list)
            list.CollectionChanged += OnListChanged;
        UpdateName();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_item?.List is INotifyCollectionChanged list)
            list.CollectionChanged -= OnListChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnListChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateName();

    private void UpdateName() =>
        _editor.Header = _item is { Index: >= 0 and var index }
            ? (index + 1).ToString(CultureInfo.CurrentCulture)
            : null;
}
