using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Controls.Converters;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Graphics;
using FluentAvalonia.UI.Controls;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// The parameters of a script: a title with the button that adds one, and a field for each.
internal sealed partial class ScriptParametersEditor : UserControl, IFieldView
{
    public ScriptParametersEditor() : this(PropertyEditorSurface.Panel)
    {
    }

    internal ScriptParametersEditor(PropertyEditorSurface surface)
    {
        InitializeComponent();
        fields.ItemTemplate = PropertyEditorContextToViewConverter.For(surface);
        fields.AddHandler(DoubleTappedEvent, NamedValueRename.OnDoubleTapped);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        var menu = (FAMenuFlyout)addButton.Flyout!;
        menu.Items.Clear();
        foreach (Type type in (DataContext as ScriptParametersEditorViewModel)?.Types ?? [])
        {
            var item = new FAMenuFlyoutItem { Text = TypeDisplayHelpers.GetLocalizedName(type), Tag = type };
            item.Click += AddClick;
            menu.Items.Add(item);
        }
    }

    void IFieldView.ShowAsField()
    {
        header.Margin = default;
        FieldLayout.PlaceText(title, default);
        fields.ItemsPanel = PropertyFieldsPanel.Template;
    }

    private void AddClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not FAMenuFlyoutItem { Tag: Type type } || DataContext is not ScriptParametersEditorViewModel { IsDisposed: false } viewModel
            || viewModel.Add(type) is not { } parameter)
        {
            return;
        }

        // A script finds it by its name, so that is what one sets first. The menu closes on the click, and the field has its
        // place after the next layout.
        Dispatcher.UIThread.Post(() =>
        {
            if (viewModel.Find(parameter, null) is PropertyEditorViewModel field
                && fields.ContainerFromItem(field) is { } container && container.IsAttachedToVisualTree()
                && PropertyEditorMenu.NamedValueCommandsOf(field) is { } commands)
            {
                NamedValueRename.Show(commands, container, selectsName: true);
            }
        }, DispatcherPriority.Loaded);
    }
}
