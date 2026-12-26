using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Xaml.Interactivity;
using Beutl.Controls;
using Beutl.Controls.Behaviors;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Components.SceneSettingsTab.ViewModels;
using FluentIcons.Avalonia.Fluent;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Editor.Components.SceneSettingsTab.Views;

internal sealed partial class SceneInputItemView : UserControl
{
    private SceneInputItemViewModel? _viewModel;

    public SceneInputItemView()
    {
        InitializeComponent();
        dragBorder.Width = FieldLayout.GripWidth;
        FieldLayout.FitGrip(editorHost);
        fallbackContent.Margin = new Thickness(FieldLayout.SecondInset - 1, 5, 5, 5);
        Interaction.SetBehaviors(this,
        [
            new DragBehavior { DragControl = dragBorder },
        ]);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_viewModel is not null)
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;

        _viewModel = DataContext as SceneInputItemViewModel;
        if (_viewModel is not null)
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;

        RebuildEditor();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // A null name stands for every property.
        if (e.PropertyName is null or nameof(SceneInputItemViewModel.Editor))
            RebuildEditor();
    }

    private void RebuildEditor()
    {
        editorHost.Children.Clear();
        dragBorder.Margin = default;
        // A field shows a brush as a swatch alone, so an input that is a whole brush keeps the row that opens to its color, its
        // stops and the like.
        bool isBrush = _viewModel?.Editor is BrushEditorViewModel;
        editorHost.Margin = isBrush ? new Thickness(FieldLayout.SecondInset - FieldLayout.TextInset, 0, 0, 0) : default;
        if (_viewModel?.Editor is { } editor
            && PropertyEditorHost.TryCreateControl(
                editor, isBrush ? PropertyEditorSurface.Panel : PropertyEditorSurface.Field, out Control? control))
        {
            control.DataContext = editor;
            FitField(control);
            // An input that follows another shows the field of that one.
            foreach (PropertyLinkRow row in control.GetSelfAndLogicalDescendants().OfType<PropertyLinkRow>())
                row.PresentedControlChanged += (_, _) => FitField(row.PresentedControl);
            editorHost.Children.Add(control);
            editorHost.IsVisible = true;
            fallbackHost.IsVisible = false;
        }
        else
        {
            editorHost.IsVisible = false;
            fallbackHost.IsVisible = true;
        }
    }

    private void FitField(Control field)
    {
        if (field.GetSelfAndLogicalDescendants().OfType<PropertyEditor>().FirstOrDefault()
            is not { ContextFlyout: { } menu, MenuContent: PropertyEditorMenu keyframes } editor)
        {
            return;
        }

        AddMenuButton(editor, menu, keyframes);
        dragBorder.Margin = default;
        if (editor is VectorEditorBase numbers)
            numbers.LayoutUpdated += (_, _) => PlaceGrip(numbers);
    }

    // The grip is beside the name. That of three or four numbers is below their letters, or in the line of those in a narrow row.
    private void PlaceGrip(VectorEditorBase numbers)
    {
        double top = numbers.FieldRow switch
        {
            null => 0,
            { IsNarrow: true } => VectorLetters.CenterInLine(dragBorder.Height),
            _ => VectorLetters.LineHeight,
        };
        if (dragBorder.Margin.Top != top)
            dragBorder.Margin = new Thickness(0, top, 0, 0);
    }

    // The menu of the field renames and deletes the input and lists what is connected to it. The button shows that there is one,
    // which opens with a right click anywhere on the field as well.
    private static void AddMenuButton(PropertyEditor editor, FlyoutBase menu, PropertyEditorMenu keyframes)
    {
        var more = new Button
        {
            Padding = default,
            Margin = new Thickness(0, 0, 5, 0),
            Content = new FluentIcon { Icon = Icon.MoreVertical },
            [!ThemeProperty] = new DynamicResourceExtension("TransparentButton"),
        };
        more.Classes.Add("size-24x24");
        ToolTip.SetTip(more, Strings.MoreActions);
        AutomationProperties.SetName(more, Strings.MoreActions);
        more.Click += (_, _) => menu.ShowAt(more);
        editor.MenuContent = null;
        editor.MenuContent = new StackPanel { Orientation = Orientation.Horizontal, Children = { keyframes, more } };
    }

    private void FallbackRename_Click(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not { } viewModel) return;

        var flyout = new RenameFlyout { Text = viewModel.Name };
        flyout.Confirmed += (_, text) => viewModel.Rename(text);
        flyout.ShowAt(fallbackMenuButton);
    }

    private void FallbackDelete_Click(object? sender, RoutedEventArgs e)
        => _viewModel?.Delete();

    private sealed class DragBehavior : GenericDragBehavior
    {
        protected override void OnMoveDraggedItem(ItemsControl? itemsControl, int oldIndex, int newIndex)
        {
            if (itemsControl?.DataContext is SceneSettingsTabViewModel { Inputs: { } inputs })
                inputs.Move(oldIndex, newIndex);
        }
    }
}
