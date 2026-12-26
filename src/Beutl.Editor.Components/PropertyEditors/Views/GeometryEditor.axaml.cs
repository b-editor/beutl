using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Beutl.Controls;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Services;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.PropertyEditors.Views;

public partial class GeometryEditor : UserControl, IFieldView
{
    private INotificationService Notifications => ControlNotifications.FromDataContextOrDefault(this);

    private readonly ILogger _logger = Log.CreateLogger<GeometryEditor>();

    public GeometryEditor()
    {
        InitializeComponent();
        ExpandTransitionHelper.Attach(expandToggle, content);
        FallbackObjectViewHelper.Attach(this, view => ownProperties.Children.Add(view));

        EditorMenuHelper.AttachCopyPasteAndTemplateMenus(this, (FAMenuFlyout)expandToggle.ContextFlyout!);

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, DragOver);
        AddHandler(DragDrop.DropEvent, Drop);
    }

    void IFieldView.ShowAsField()
    {
        expandToggle.Margin = default;
        content.MinHeight = 0;
        FieldLayout.FitRows(figures);
        FieldLayout.Indent(figures);
    }

    private void Drop(object? sender, DragEventArgs e)
    {
        if (DataContext is not GeometryEditorViewModel { IsDisposed: false } viewModel)
            return;

        if (EditorDragDropHelper.TryApplyDroppedTemplate(e, viewModel))
        {
            e.Handled = true;
        }
    }

    private void DragOver(object? sender, DragEventArgs e)
    {
        EditorDragDropHelper.HandleTemplateFileDragOver(e);
    }

    private void Tag_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not GeometryEditorViewModel { IsDisposed: false } viewModel)
            return;

        if (viewModel.IsGroup.Value)
        {
            try
            {
                viewModel.AddItem();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error occurred while adding item to group.");
                Notifications.ShowError(Strings.Error, ex.Message);
            }
        }
        else
        {
            expandToggle.ContextFlyout?.ShowAt(expandToggle);
        }
    }

    private async void ImportFromSvgPathClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not GeometryEditorViewModel { IsDisposed: false } viewModel)
            return;

        var dialog = new FAContentDialog()
        {
            Title = Strings.ImportSvgPath,
            PrimaryButtonText = Strings.Import,
            CloseButtonText = Strings.Cancel,
        };
        var stack = new StackPanel() { Spacing = 8 };
        var description = new TextBlock() { Text = Strings.ImportSvgPath_Description };
        var textBox = new TextBox();

        dialog[!FAContentDialog.IsPrimaryButtonEnabledProperty] = textBox
            .GetObservable(TextBox.TextProperty)
            .Select(s => !string.IsNullOrWhiteSpace(s))
            .ToBinding();

        stack.Children.Add(description);
        stack.Children.Add(textBox);
        dialog.Content = stack;

        if (await dialog.ShowForViewAsync(this) == FAContentDialogResult.Primary)
        {
            // Import is enabled only while the text is not blank.
            string path = textBox.Text!;

            try
            {
                var obj = PathGeometry.Parse(path);
                viewModel.SetValue(viewModel.Value.Value, obj);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "An exception occurred while parsing the SVG path.");
                Notifications.ShowError(MessageStrings.SvgPathParsingException, ex.Message);
            }
        }
    }

    private void SetNullClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not GeometryEditorViewModel { IsDisposed: false } viewModel)
            return;

        viewModel.SetNull();
    }

    private void InitializeClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not GeometryEditorViewModel { IsDisposed: false } viewModel)
            return;

        viewModel.ChangeGeometryType(typeof(PathGeometry));
    }
}
