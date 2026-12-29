using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Threading;
using Beutl.Controls.Converters;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Media;
using Beutl.Services;
using FluentAvalonia.UI.Controls;

namespace Beutl.Editor.Components.PropertyEditors.Views;

public sealed partial class PenEditor : UserControl
{
    public PenEditor() : this(isHeading: false)
    {
    }

    // isHeading shows the stroke as a heading between fields, as in a node: its swatch opens the window of the brush, and a right
    // click the menu.
    internal PenEditor(bool isHeading)
    {
        InitializeComponent();
        ExpandTransitionHelper.Attach(expandToggle, content);
        ExpandTransitionHelper.Attach(expandMinorProps, minorProps);

        var menu = (FAMenuFlyout)ExpandMenuButton.ContextFlyout!;
        EditorMenuHelper.AttachCopyPasteAndTemplateMenus(this, menu);
        if (isHeading) ShowAsHeading(menu);

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, DragOver);
        AddHandler(DragDrop.DropEvent, Drop);
    }

    private void ShowAsHeading(FAMenuFlyout menu)
    {
        ExpandMenuButton.ContextFlyout = null;
        expandToggle.ContextFlyout = menu;
        expandToggle.Tag = ((IDataTemplate)Resources["HeadingValueTemplate"]!).Build(null);
        // As the field does, but not when a saved state opens the row.
        expandToggle.Click += (_, _) =>
        {
            if (expandToggle.IsChecked == true) (DataContext as PenEditorViewModel)?.EnsureStroke();
        };

        FieldLayout.Space(properties);
        foreach (ItemsControl items in new[] { majorProps, minorProps })
        {
            items.ItemTemplate = PropertyEditorContextToViewConverter.NodeObject;
            items.ItemsPanel = PropertyFieldsPanel.Template;
        }

        expandMinorProps.Content = Strings.Details;
        expandMinorProps.ClearValue(HeightProperty);
        expandMinorProps.ClearValue(BackgroundProperty);
        expandMinorProps[!ThemeProperty] = new DynamicResourceExtension("PropertyEditorMiniExpanderToggleButton");
        FieldLayout.Indent(minorProps);
    }

    // The brush is one of the rows that the heading opens.
    private void OpenBrushClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not PenEditorViewModel { IsDisposed: false } viewModel) return;

        viewModel.EnsureStroke();
        viewModel.IsExpanded.Value = true;
        if (viewModel.MajorProperties.OfType<BrushEditorViewModel>().FirstOrDefault() is not { } brush) return;

        brush.RequestedWindow.Value = true;
        // A brush that comes from a wire has no editor that could take it.
        Dispatcher.UIThread.Post(() => brush.RequestedWindow.Value = null, DispatcherPriority.ContextIdle);
    }

    private void Drop(object? sender, DragEventArgs e)
    {
        if (DataContext is not PenEditorViewModel { IsDisposed: false } viewModel) return;

        if (EditorDragDropHelper.TryApplyDroppedTemplate(e, viewModel))
        {
            e.Handled = true;
        }
    }

    private void DragOver(object? sender, DragEventArgs e)
    {
        EditorDragDropHelper.HandleTemplateFileDragOver(e);
    }

    private void InitializeClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is PenEditorViewModel { IsDisposed: false } viewModel)
        {
            viewModel.SetValue(viewModel.Value.Value, new Pen());
            expandToggle.IsChecked = true;
        }
    }

    private void DeleteClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is PenEditorViewModel { IsDisposed: false } viewModel)
        {
            viewModel.SetValue(viewModel.Value.Value, null);
        }
    }

    private void Menu_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button button)
        {
            button.ContextFlyout?.ShowAt(button);
        }
    }
}
